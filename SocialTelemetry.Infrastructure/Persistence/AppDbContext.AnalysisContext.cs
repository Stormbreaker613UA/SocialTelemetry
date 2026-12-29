using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.People;
using SocialTelemetry.Domain.Journal;
using SocialTelemetry.Domain.Users;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed partial class AppDbContext
{
    public Task LockAttachmentAnalysisContextAsync(Guid attachmentId, Guid interactionId, CancellationToken cancellationToken) =>
        LockResolvedProfilesAsync(async token => (await Interactions.AsNoTracking()
            .Where(interaction => interaction.Id == interactionId || InteractionAttachments.Any(attachment =>
                attachment.Id == attachmentId && attachment.InteractionId == interaction.Id))
            .Select(interaction => interaction.UserProfileId).ToListAsync(token)).ToHashSet(), cancellationToken);

    private async Task LockJournalChangesAsync(EntityEntry[] changes, CancellationToken cancellationToken)
    {
        await LockResolvedProfilesAsync(token => ResolveJournalProfilesAsync(changes, token), cancellationToken);
        await ValidateChatParentsAsync(changes, cancellationToken);
        // Invalidate derived memory in the same transaction. Normal chronological appends keep it.
        foreach (var change in changes)
        {
            if (change.Entity is not AnalysisConversationMessage message) continue;
            if (change.State == EntityState.Added)
            {
                await ChatSummaries.Where(summary => summary.ChatId == message.ChatId &&
                    (summary.ThroughCreatedAt > message.CreatedAt ||
                     summary.ThroughCreatedAt == message.CreatedAt && summary.ThroughMessageId.CompareTo(message.Id) >= 0))
                    .ExecuteDeleteAsync(cancellationToken);
                continue;
            }

            // A reply being removed or relinked can reopen an earlier covered question.
            var destination = change.Property(nameof(message.ChatId)).IsModified ? message.ChatId : (Guid?)null;
            await ChatSummaries.Where(summary => summary.ChatId == destination ||
                AnalysisConversationMessages.Any(row => row.Id == message.Id && row.ChatId == summary.ChatId))
                .ExecuteDeleteAsync(cancellationToken);
        }
    }

    internal async Task LockInteractionDeletionAsync(Interaction interaction, CancellationToken cancellationToken)
    {
        await ProtectLocalProfileOperationAsync(cancellationToken);
        var changes = JournalChanges()
            .Append(Entry(interaction)).Union(interaction.Attachments.Select(attachment => (EntityEntry)Entry(attachment)))
            .ToArray();
        // Protect the impending cascade before committing Deleting or removing any bytes.
        // Use the same ordered, re-resolved owner set as the final coordinated delete.
        await LockResolvedProfilesAsync(token => ResolveJournalProfilesAsync(changes, token, interaction.Id), cancellationToken);
    }

    private async Task LockResolvedProfilesAsync(Func<CancellationToken, Task<HashSet<Guid>>> resolveProfiles,
        CancellationToken cancellationToken)
    {
        var transaction = Database.CurrentTransaction
            ?? throw new InvalidOperationException("Analysis context protection requires a transaction.");
        var profiles = await resolveProfiles(cancellationToken);
        while (true)
        {
            await transaction.CreateSavepointAsync("AnalysisContextScopes", cancellationToken);
            try
            {
                foreach (var profileId in profiles.Order())
                    await LockAnalysisContextAsync(profileId, cancellationToken);

                // A parent may have moved while we waited. Resolve again under protection.
                // Retry the whole ordered set instead of appending a lower key and risking deadlock.
                var currentProfiles = await resolveProfiles(cancellationToken);
                if (currentProfiles.IsSubsetOf(profiles))
                {
                    await transaction.ReleaseSavepointAsync("AnalysisContextScopes", cancellationToken);
                    return;
                }
                profiles.UnionWith(currentProfiles);
                await transaction.RollbackToSavepointAsync("AnalysisContextScopes", cancellationToken);
                await transaction.ReleaseSavepointAsync("AnalysisContextScopes", cancellationToken);
            }
            catch
            {
                await transaction.RollbackToSavepointAsync("AnalysisContextScopes", CancellationToken.None);
                await transaction.ReleaseSavepointAsync("AnalysisContextScopes", CancellationToken.None);
                throw;
            }
        }
    }

    private async Task<HashSet<Guid>> ResolveJournalProfilesAsync(EntityEntry[] changes, CancellationToken cancellationToken,
        Guid? impendingInteractionDeletion = null)
    {
        var profiles = new HashSet<Guid>();
        var chatIds = new HashSet<Guid>();
        var personIds = new HashSet<Guid>();
        var interactionIds = new HashSet<Guid>();
        var transcriptAttachmentIds = new HashSet<Guid>();
        var analysisIds = new HashSet<Guid>();
        var deletedAnalyses = new HashSet<Guid>();
        var deletedProfiles = new HashSet<Guid>();
        var deletedPeople = new HashSet<Guid>();
        var deletedInteractions = new HashSet<Guid>();
        if (impendingInteractionDeletion is Guid deletingInteractionId) deletedInteractions.Add(deletingInteractionId);
        foreach (var entry in changes)
        {
            switch (entry.Entity)
            {
                case UserProfile profile:
                    profiles.Add(profile.Id);
                    if (entry.State == EntityState.Deleted) deletedProfiles.Add(profile.Id);
                    break;
                case Person person:
                    AddScopeValues(entry, nameof(Person.UserProfileId), profiles);
                    personIds.Add(person.Id);
                    if (entry.State == EntityState.Deleted) deletedPeople.Add(person.Id);
                    break;
                case Interaction interaction:
                    AddScopeValues(entry, nameof(Interaction.UserProfileId), profiles);
                    interactionIds.Add(interaction.Id);
                    if (entry.State == EntityState.Deleted) deletedInteractions.Add(interaction.Id);
                    break;
                case PersonFact:
                    AddScopeValues(entry, nameof(PersonFact.PersonId), personIds);
                    break;
                case PersonExternalConnection:
                    AddScopeValues(entry, nameof(PersonExternalConnection.PersonId), personIds);
                    break;
                case UserProfileExternalConnection:
                    AddScopeValues(entry, nameof(UserProfileExternalConnection.UserProfileId), profiles);
                    break;
                case PersonInference:
                    AddScopeValues(entry, nameof(PersonInference.PersonId), personIds);
                    AddScopeValues(entry, nameof(PersonInference.SourceInteractionId), interactionIds);
                    break;
                case InteractionParticipant:
                    AddScopeValues(entry, nameof(InteractionParticipant.PersonId), personIds);
                    AddScopeValues(entry, nameof(InteractionParticipant.InteractionId), interactionIds);
                    break;
                case InteractionAttachment:
                    AddScopeValues(entry, nameof(InteractionAttachment.ChatId), chatIds);
                    AddScopeValues(entry, nameof(InteractionAttachment.InteractionId), interactionIds);
                    break;
                case AttachmentTranscript:
                    AddScopeValues(entry, nameof(AttachmentTranscript.AttachmentId), transcriptAttachmentIds);
                    break;
                case InteractionAnalysis analysis:
                    analysisIds.Add(analysis.Id);
                    AddScopeValues(entry, nameof(InteractionAnalysis.InteractionId), interactionIds);
                    if (entry.State == EntityState.Deleted) deletedAnalyses.Add(analysis.Id);
                    break;
                case Chat chat:
                    chatIds.Add(chat.Id);
                    AddScopeValues(entry, nameof(Chat.InteractionId), interactionIds);
                    AddScopeValues(entry, nameof(Chat.PersonId), personIds);
                    AddScopeValues(entry, nameof(Chat.UserProfileId), profiles);
                    break;
                case JournalEntry:
                    AddScopeValues(entry, nameof(JournalEntry.PersonId), personIds);
                    AddScopeValues(entry, nameof(JournalEntry.UserProfileId), profiles);
                    break;
                case JournalSource:
                    // Durable owner is resolved through the entry below.
                    break;
                case ChatSummary summary:
                    chatIds.Add(summary.ChatId);
                    break;
                case AnalysisConversationMessage:
                    AddScopeValues(entry, nameof(AnalysisConversationMessage.ChatId), chatIds);
                    AddScopeValues(entry, nameof(AnalysisConversationMessage.InteractionAnalysisId), analysisIds);
                    break;
                case SuggestedProfileUpdate:
                    AddScopeValues(entry, nameof(SuggestedProfileUpdate.PersonId), personIds);
                    AddScopeValues(entry, nameof(SuggestedProfileUpdate.InteractionAnalysisId), analysisIds);
                    break;
            }
        }

        // Detached deletes and stale tracked children may not hold their current database parent.
        var personConnectionIds = changes.Where(entry => entry.State != EntityState.Added).Select(entry => entry.Entity)
            .OfType<PersonExternalConnection>().Select(connection => connection.Id).ToArray();
        if (personConnectionIds.Length > 0)
            personIds.UnionWith(await PersonExternalConnections.AsNoTracking().Where(connection => personConnectionIds.Contains(connection.Id))
                .Select(connection => connection.PersonId).ToListAsync(cancellationToken));
        var profileConnectionIds = changes.Where(entry => entry.State != EntityState.Added).Select(entry => entry.Entity)
            .OfType<UserProfileExternalConnection>().Select(connection => connection.Id).ToArray();
        if (profileConnectionIds.Length > 0)
            profiles.UnionWith(await UserProfileExternalConnections.AsNoTracking().Where(connection => profileConnectionIds.Contains(connection.Id))
                .Select(connection => connection.UserProfileId).ToListAsync(cancellationToken));
        await CheckChatOriginsAsync(changes, chatIds, analysisIds, cancellationToken);
        var suggestionIds = changes.Where(entry => entry.State != EntityState.Added).Select(entry => entry.Entity)
            .OfType<SuggestedProfileUpdate>().Select(suggestion => suggestion.Id).ToArray();
        if (suggestionIds.Length > 0)
        {
            var parents = await SuggestedProfileUpdates.AsNoTracking().Where(suggestion => suggestionIds.Contains(suggestion.Id))
                .Select(suggestion => new { suggestion.PersonId, suggestion.InteractionAnalysisId }).ToListAsync(cancellationToken);
            foreach (var parent in parents)
            {
                personIds.Add(parent.PersonId);
                analysisIds.Add(parent.InteractionAnalysisId);
            }
        }
        var factIds = changes.Where(entry => entry.State != EntityState.Added).Select(entry => entry.Entity)
            .OfType<PersonFact>().Select(fact => fact.Id).ToArray();
        if (factIds.Length > 0)
            personIds.UnionWith(await PersonFacts.AsNoTracking().Where(fact => factIds.Contains(fact.Id))
                .Select(fact => fact.PersonId).ToListAsync(cancellationToken));
        var inferenceIds = changes.Where(entry => entry.State != EntityState.Added).Select(entry => entry.Entity)
            .OfType<PersonInference>().Select(inference => inference.Id).ToArray();
        if (inferenceIds.Length > 0)
        {
            var parents = await PersonInferences.AsNoTracking().Where(inference => inferenceIds.Contains(inference.Id))
                .Select(inference => new { inference.PersonId, inference.SourceInteractionId }).ToListAsync(cancellationToken);
            foreach (var parent in parents)
            {
                personIds.Add(parent.PersonId);
                if (parent.SourceInteractionId is Guid sourceId) interactionIds.Add(sourceId);
            }
        }
        transcriptAttachmentIds.UnionWith(changes.Where(entry => entry.State != EntityState.Added)
            .Select(entry => entry.Entity).OfType<InteractionAttachment>().Select(attachment => attachment.Id));
        if (transcriptAttachmentIds.Count > 0)
        {
            var parents = await InteractionAttachments.AsNoTracking().Where(row => transcriptAttachmentIds.Contains(row.Id))
                .Select(row => new { row.InteractionId, row.ChatId }).ToListAsync(cancellationToken);
            foreach (var parent in parents)
            {
                if (parent.InteractionId is Guid situation) interactionIds.Add(situation);
                if (parent.ChatId is Guid chat) chatIds.Add(chat);
            }
        }
        if (chatIds.Count > 0)
        {
            var parents = await Chats.AsNoTracking().Where(row => chatIds.Contains(row.Id))
                .Select(row => new { row.InteractionId, row.PersonId, row.UserProfileId }).ToListAsync(cancellationToken);
            foreach (var parent in parents)
            {
                if (parent.InteractionId is Guid situation) interactionIds.Add(situation);
                if (parent.PersonId is Guid person) personIds.Add(person);
                if (parent.UserProfileId is Guid profile) profiles.Add(profile);
            }
        }

        // Database cascades can remove untracked children, including legacy cross-profile links.
        if (deletedProfiles.Count > 0)
        {
            deletedPeople.UnionWith(await People.AsNoTracking().Where(person => deletedProfiles.Contains(person.UserProfileId))
                .Select(person => person.Id).ToListAsync(cancellationToken));
            deletedInteractions.UnionWith(await Interactions.AsNoTracking().Where(interaction => deletedProfiles.Contains(interaction.UserProfileId))
                .Select(interaction => interaction.Id).ToListAsync(cancellationToken));
        }
        await CheckJournalLinksAsync(changes, profiles, personIds, deletedPeople, cancellationToken);
        personIds.UnionWith(deletedPeople);
        interactionIds.UnionWith(deletedInteractions);
        var sourcePersonIds = deletedPeople.ToArray();
        var sourceInteractionIds = deletedInteractions.ToArray();
        if (sourcePersonIds.Length > 0)
        {
            interactionIds.UnionWith(await InteractionParticipants.AsNoTracking()
                .Where(participant => sourcePersonIds.Contains(participant.PersonId))
                .Select(participant => participant.InteractionId).ToListAsync(cancellationToken));
            interactionIds.UnionWith(await PersonInferences.AsNoTracking()
                .Where(inference => sourcePersonIds.Contains(inference.PersonId) && inference.SourceInteractionId != null)
                .Select(inference => inference.SourceInteractionId!.Value).ToListAsync(cancellationToken));
            analysisIds.UnionWith(await SuggestedProfileUpdates.AsNoTracking()
                .Where(suggestion => sourcePersonIds.Contains(suggestion.PersonId))
                .Select(suggestion => suggestion.InteractionAnalysisId).ToListAsync(cancellationToken));
        }
        var deletedChats = changes.Where(entry => entry.State == EntityState.Deleted)
            .Select(entry => entry.Entity).OfType<Chat>().Select(chat => chat.Id).ToArray();
        if (deletedAnalyses.Count > 0 || deletedChats.Length > 0 || deletedPeople.Count > 0 ||
            deletedProfiles.Count > 0 || sourceInteractionIds.Length > 0)
        {
            var cascading = Chats.Where(chat => deletedChats.Contains(chat.Id) ||
                chat.InteractionId != null && deletedInteractions.Contains(chat.InteractionId.Value) ||
                chat.PersonId != null && deletedPeople.Contains(chat.PersonId.Value) ||
                chat.UserProfileId != null && deletedProfiles.Contains(chat.UserProfileId.Value)).Select(chat => chat.Id);
            var situations = Interactions.Where(row => deletedInteractions.Contains(row.Id)).Select(row => row.Id);
            await RefuseInvalidChatCascadeAsync(cascading, deletedAnalyses.ToArray(), situations, cancellationToken);
        }
        if (deletedAnalyses.Count > 0)
            personIds.UnionWith(await SuggestedProfileUpdates.AsNoTracking()
                .Where(suggestion => deletedAnalyses.Contains(suggestion.InteractionAnalysisId))
                .Select(suggestion => suggestion.PersonId).ToListAsync(cancellationToken));
        if (sourceInteractionIds.Length > 0)
        {
            personIds.UnionWith(await PersonInferences.AsNoTracking()
                .Where(inference => inference.SourceInteractionId != null && sourceInteractionIds.Contains(inference.SourceInteractionId.Value))
                .Select(inference => inference.PersonId).ToListAsync(cancellationToken));
            personIds.UnionWith(await SuggestedProfileUpdates.AsNoTracking()
                .Where(suggestion => sourceInteractionIds.Contains(suggestion.InteractionAnalysis.InteractionId))
                .Select(suggestion => suggestion.PersonId).ToListAsync(cancellationToken));
        }

        if (analysisIds.Count > 0)
        {
            interactionIds.UnionWith(await InteractionAnalyses.AsNoTracking().Where(analysis => analysisIds.Contains(analysis.Id))
                .Select(analysis => analysis.InteractionId).ToListAsync(cancellationToken));
            foreach (var analysis in ChangeTracker.Entries<InteractionAnalysis>().Where(entry => analysisIds.Contains(entry.Entity.Id)))
                AddScopeValues(analysis, nameof(InteractionAnalysis.InteractionId), interactionIds);
        }
        if (personIds.Count > 0)
        {
            profiles.UnionWith(await People.AsNoTracking().Where(person => personIds.Contains(person.Id))
                .Select(person => person.UserProfileId).ToListAsync(cancellationToken));
            foreach (var person in ChangeTracker.Entries<Person>().Where(entry => personIds.Contains(entry.Entity.Id)))
                AddScopeValues(person, nameof(Person.UserProfileId), profiles);
        }
        if (interactionIds.Count > 0)
        {
            profiles.UnionWith(await Interactions.AsNoTracking().Where(interaction => interactionIds.Contains(interaction.Id))
                .Select(interaction => interaction.UserProfileId).ToListAsync(cancellationToken));
            foreach (var interaction in ChangeTracker.Entries<Interaction>().Where(entry => interactionIds.Contains(entry.Entity.Id)))
                AddScopeValues(interaction, nameof(Interaction.UserProfileId), profiles);
        }
        profiles.UnionWith(await ResolveOrganizationProfilesAsync(changes, deletedProfiles, deletedPeople, cancellationToken));
        return profiles;
    }

    private async Task CheckChatOriginsAsync(EntityEntry[] changes, HashSet<Guid> chatIds,
        HashSet<Guid> analysisIds, CancellationToken cancellationToken)
    {
        var messages = changes.Where(entry => entry.Entity is AnalysisConversationMessage).ToArray();
        var existingIds = messages.Where(entry => entry.State != EntityState.Added)
            .Select(entry => ((AnalysisConversationMessage)entry.Entity).Id).ToArray();
        var destinations = new Dictionary<Guid, Guid>();
        foreach (var entry in changes)
        {
            if (entry.Entity is not InteractionAnalysis analysis) continue;
            if (entry.State == EntityState.Added)
                destinations.Add(analysis.Id, analysis.InteractionId);
            else if (entry.State == EntityState.Modified && entry.Property(nameof(InteractionAnalysis.InteractionId)).IsModified)
            {
                destinations.Add(analysis.Id, analysis.InteractionId);
                // Changed messages are checked below using both sides of this save. All other
                // messages keep their database links, including those never loaded by EF.
                if (await AnalysisConversationMessages.AsNoTracking().AnyAsync(row =>
                    row.InteractionAnalysisId == analysis.Id && row.Chat.InteractionId != analysis.InteractionId &&
                    !existingIds.Contains(row.Id), cancellationToken))
                    throw new NotFoundException();
            }
        }
        if (messages.Length == 0) return;

        var stored = existingIds.Length == 0 ? [] : await AnalysisConversationMessages.AsNoTracking()
            .Where(row => existingIds.Contains(row.Id))
            .Select(row => new { row.Id, row.ChatId, row.InteractionAnalysisId, row.Role, row.ReplyToMessageId })
            .ToDictionaryAsync(row => row.Id, cancellationToken);
        var links = new Dictionary<Guid, (Guid ChatId, string Role, Guid? ReplyTo)>();
        foreach (var entry in messages)
        {
            var message = (AnalysisConversationMessage)entry.Entity;
            var chatId = message.ChatId;
            var origin = message.InteractionAnalysisId;
            var role = message.Role;
            var replyTo = message.ReplyToMessageId;
            if (entry.State != EntityState.Added)
            {
                if (!stored.TryGetValue(message.Id, out var parent)) throw new NotFoundException();
                chatIds.Add(parent.ChatId);
                if (parent.InteractionAnalysisId is Guid source) analysisIds.Add(source);
                if (entry.State == EntityState.Deleted) continue;
                // A partial update does not write the detached stub's unmodified fields.
                if (!entry.Property(nameof(message.ChatId)).IsModified) chatId = parent.ChatId;
                if (!entry.Property(nameof(message.InteractionAnalysisId)).IsModified) origin = parent.InteractionAnalysisId;
                if (!entry.Property(nameof(message.Role)).IsModified) role = parent.Role;
                if (!entry.Property(nameof(message.ReplyToMessageId)).IsModified) replyTo = parent.ReplyToMessageId;
                if ((chatId != parent.ChatId || role != parent.Role) &&
                    await AnalysisConversationMessages.AnyAsync(row => row.ReplyToMessageId == message.Id &&
                        !existingIds.Contains(row.Id), cancellationToken))
                    throw new NotFoundException();
            }
            links.Add(message.Id, (chatId, role, replyTo));
            if (origin is not Guid analysisId) continue;
            if (!destinations.TryGetValue(analysisId, out var destination))
            {
                destination = await InteractionAnalyses.AsNoTracking().Where(row => row.Id == analysisId)
                    .Select(row => (Guid?)row.InteractionId).SingleOrDefaultAsync(cancellationToken) ?? throw new NotFoundException();
                destinations.Add(analysisId, destination);
            }
            var addedChat = changes.FirstOrDefault(change => change.State == EntityState.Added &&
                change.Entity is Chat chat && chat.Id == chatId)?.Entity as Chat;
            var situation = addedChat is null
                ? await Chats.Where(chat => chat.Id == chatId).Select(chat => chat.InteractionId).SingleOrDefaultAsync(cancellationToken)
                : addedChat.InteractionId;
            if (situation != destination) throw new NotFoundException();
        }
        foreach (var link in links.Values)
        {
            if (link.ReplyTo is not Guid id) continue;
            if (link.Role != "assistant") throw new NotFoundException();
            if (links.TryGetValue(id, out var target))
            {
                if (target.ChatId != link.ChatId || target.Role != "user") throw new NotFoundException();
            }
            else if (stored.ContainsKey(id) || !await AnalysisConversationMessages.AnyAsync(row =>
                row.Id == id && row.ChatId == link.ChatId && row.Role == "user", cancellationToken))
                throw new NotFoundException();
        }
    }

    private static void AddScopeValues(EntityEntry entry, string propertyName, HashSet<Guid> identifiers)
    {
        var property = entry.Property(propertyName);
        if (property.CurrentValue is Guid current && current != Guid.Empty) identifiers.Add(current);
        if (entry.State != EntityState.Added && property.OriginalValue is Guid original && original != Guid.Empty)
            identifiers.Add(original);
    }
}
