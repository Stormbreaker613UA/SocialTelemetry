using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.Journal;
using SocialTelemetry.Domain.People;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed partial class AppDbContext
{
    internal IQueryable<Chat> OwnedChats(Guid owner) => Chats.Where(chat =>
        chat.UserProfileId == owner || chat.Person!.UserProfileId == owner || chat.Interaction!.UserProfileId == owner);

    internal async Task DeleteGeneralChatAsync(Guid owner, Guid chatId, CancellationToken token)
    {
        // Recheck admission and the durable cascade before deleting only the parent via SQL.
        await LockAnalysisContextAsync(owner, token);
        var chat = Chats.Where(row => row.Id == chatId && row.UserProfileId == owner);
        await RefuseInvalidChatCascadeAsync(chat.Select(row => row.Id), [],
            chat.Where(row => row.InteractionId != null).Select(row => row.InteractionId!.Value), token);
        if (!ChangeTracker.AutoDetectChangesEnabled) throw new ConflictException();
        RequireCleanLifecycleScope();
        if (await chat.ExecuteDeleteAsync(token) != 1) throw new NotFoundException();
        await RecordCommittedActivityAsync(token);
    }

    private async Task RefuseInvalidChatCascadeAsync(IQueryable<Guid> chats, Guid[] analyses,
        IQueryable<Guid> situations, CancellationToken token)
    {
        var invalidOrigin = await AnalysisConversationMessages.AnyAsync(row =>
            row.InteractionAnalysis != null && row.Chat.InteractionId != row.InteractionAnalysis.InteractionId &&
            (chats.Contains(row.ChatId) || analyses.Contains(row.InteractionAnalysis.Id) ||
                situations.Contains(row.InteractionAnalysis.InteractionId)), token);
        var invalidReply = await AnalysisConversationMessages.AnyAsync(reply => reply.ReplyToMessageId != null &&
            AnalysisConversationMessages.Any(question => question.Id == reply.ReplyToMessageId &&
                question.ChatId != reply.ChatId && (chats.Contains(question.ChatId) || chats.Contains(reply.ChatId))), token);
        if (invalidOrigin || invalidReply) throw new ConflictException();
    }

    // A source snapshot survives deletion. Resolve its target again before offering to open it.
    internal Task<bool> JournalSourceAvailableAsync(Guid owner, JournalSourceKind kind, Guid id, CancellationToken token)
    {
        var chats = OwnedChats(owner);
        return kind switch
        {
            JournalSourceKind.Person => People.AnyAsync(row => row.Id == id && row.UserProfileId == owner, token),
            JournalSourceKind.Interaction => Interactions.AnyAsync(row => row.Id == id && row.UserProfileId == owner, token),
            JournalSourceKind.Analysis => InteractionAnalyses.AnyAsync(row => row.Id == id && row.Interaction.UserProfileId == owner, token),
            JournalSourceKind.Chat => chats.AnyAsync(chat => chat.Id == id, token),
            JournalSourceKind.Message => AnalysisConversationMessages.AnyAsync(row => row.Id == id &&
                chats.Any(chat => chat.Id == row.ChatId) &&
                (row.InteractionAnalysisId == null || row.InteractionAnalysis!.InteractionId == row.Chat.InteractionId), token),
            _ => Task.FromResult(false)
        };
    }

    private async Task ValidateChatParentsAsync(EntityEntry[] changes, CancellationToken token)
    {
        foreach (var change in changes)
        {
            // An unmodified FK on a detached stub is not part of the write.
            var added = change.State == EntityState.Added;
            var emptyChatKey = change.Entity switch
            {
                Chat chat => added && chat.Id == Guid.Empty,
                ChatSummary summaryRow => added && summaryRow.ChatId == Guid.Empty,
                AnalysisConversationMessage row => row.ChatId == Guid.Empty &&
                    (added || change.Property(nameof(row.ChatId)).IsModified),
                InteractionAttachment file => file.ChatId == Guid.Empty &&
                    (added || change.Property(nameof(file.ChatId)).IsModified),
                _ => false
            };
            if (emptyChatKey) throw new NotFoundException();

            if (change.State == EntityState.Modified)
            {
                // Changing the parent would transfer the entire conversation and its evidence.
                var changed = change.Entity switch
                {
                    Chat chat when change.Property(nameof(chat.InteractionId)).IsModified ||
                        change.Property(nameof(chat.PersonId)).IsModified || change.Property(nameof(chat.UserProfileId)).IsModified =>
                        await Chats.AnyAsync(row => row.Id == chat.Id &&
                        (row.InteractionId != chat.InteractionId || row.PersonId != chat.PersonId ||
                         row.UserProfileId != chat.UserProfileId), token),
                    InteractionAttachment file when change.Property(nameof(file.ChatId)).IsModified ||
                        change.Property(nameof(file.InteractionId)).IsModified =>
                        await InteractionAttachments.AnyAsync(row => row.Id == file.Id &&
                            (row.ChatId != file.ChatId || row.InteractionId != file.InteractionId), token),
                    Person person when change.Property(nameof(person.UserProfileId)).IsModified =>
                        await People.AnyAsync(row => row.Id == person.Id && row.UserProfileId != person.UserProfileId &&
                            (Chats.Any(chat => chat.PersonId == row.Id) || JournalEntries.Any(entry => entry.PersonId == row.Id)), token),
                    Interaction interaction when change.Property(nameof(interaction.UserProfileId)).IsModified =>
                        await Interactions.AnyAsync(row => row.Id == interaction.Id && row.UserProfileId != interaction.UserProfileId &&
                            Chats.Any(chat => chat.InteractionId == row.Id), token),
                    _ => false
                };
                if (changed) throw new ConflictException();
            }
            if (change.State != EntityState.Deleted && change.Entity is ChatSummary summary)
                await CheckSummaryBoundaryAsync(summary, change, changes, token);
        }
    }

    private async Task CheckSummaryBoundaryAsync(ChatSummary summary, EntityEntry change, EntityEntry[] changes,
        CancellationToken token)
    {
        var messageId = summary.ThroughMessageId;
        var timestamp = summary.ThroughCreatedAt;
        if (change.State == EntityState.Modified)
        {
            var stored = await ChatSummaries.Where(row => row.ChatId == summary.ChatId)
                .Select(row => new { row.ThroughMessageId, row.ThroughCreatedAt })
                .SingleOrDefaultAsync(token) ?? throw new ConflictException();
            if (!change.Property(nameof(summary.ThroughMessageId)).IsModified) messageId = stored.ThroughMessageId;
            if (!change.Property(nameof(summary.ThroughCreatedAt)).IsModified) timestamp = stored.ThroughCreatedAt;
        }

        var boundary = changes.FirstOrDefault(item => item.Entity is AnalysisConversationMessage row && row.Id == messageId);
        if (boundary?.State == EntityState.Deleted) throw new ConflictException();
        if (boundary?.State == EntityState.Added)
        {
            var added = (AnalysisConversationMessage)boundary.Entity;
            if (added.ChatId != summary.ChatId || added.CreatedAt != timestamp) throw new ConflictException();
            return;
        }

        var message = await AnalysisConversationMessages.Where(row => row.Id == messageId)
            .Select(row => new { row.ChatId, row.CreatedAt }).SingleOrDefaultAsync(token) ?? throw new ConflictException();
        var chatId = message.ChatId;
        var createdAt = message.CreatedAt;
        if (boundary is not null)
        {
            var edited = (AnalysisConversationMessage)boundary.Entity;
            if (boundary.Property(nameof(edited.ChatId)).IsModified) chatId = edited.ChatId;
            if (boundary.Property(nameof(edited.CreatedAt)).IsModified) createdAt = edited.CreatedAt;
        }
        if (chatId != summary.ChatId || createdAt != timestamp) throw new ConflictException();
    }

    private async Task CheckJournalLinksAsync(EntityEntry[] changes, HashSet<Guid> profiles,
        HashSet<Guid> people, HashSet<Guid> deletedPeople, CancellationToken token)
    {
        var entries = changes.Where(change => change.Entity is JournalEntry).ToArray();
        var sources = changes.Where(change => change.Entity is JournalSource).ToArray();
        var ids = entries.Select(change => ((JournalEntry)change.Entity).Id)
            .Concat(sources.Select(change => ((JournalSource)change.Entity).JournalEntryId)).ToArray();
        var stored = ids.Length == 0 ? [] : await JournalEntries.AsNoTracking().Where(row => ids.Contains(row.Id))
            .Select(row => new { row.Id, row.UserProfileId, row.PersonId }).ToDictionaryAsync(row => row.Id, token);
        var owners = new Dictionary<Guid, Guid>();
        foreach (var row in stored.Values)
        {
            profiles.Add(row.UserProfileId);
            owners.Add(row.Id, row.UserProfileId);
            if (row.PersonId is Guid person) people.Add(person);
        }
        foreach (var change in entries)
        {
            var entry = (JournalEntry)change.Entity;
            var person = entry.PersonId;
            if (change.State == EntityState.Added) owners.Add(entry.Id, entry.UserProfileId);
            else
            {
                if (!stored.TryGetValue(entry.Id, out var row)) throw new NotFoundException();
                if (change.State == EntityState.Deleted) continue;
                if (change.Property(nameof(entry.UserProfileId)).IsModified && entry.UserProfileId != row.UserProfileId)
                    throw new ConflictException();
                if (!change.Property(nameof(entry.PersonId)).IsModified) person = row.PersonId;
            }
            if (person is Guid personId)
            {
                var owner = owners[entry.Id];
                var parent = changes.FirstOrDefault(item => item.Entity is Person current && current.Id == personId);
                if (parent is not null && (parent.State == EntityState.Added ||
                    parent.Property(nameof(Person.UserProfileId)).IsModified))
                {
                    if (((Person)parent.Entity).UserProfileId != owner) throw new NotFoundException();
                }
                else if (!await People.AnyAsync(row => row.Id == personId && row.UserProfileId == owner, token))
                    throw new NotFoundException();
            }
        }
        foreach (var change in sources)
        {
            if (change.State == EntityState.Deleted) continue;
            var source = (JournalSource)change.Entity;
            if (!owners.TryGetValue(source.JournalEntryId, out var owner) ||
                !await JournalSourceAvailableAsync(owner, source.Kind, source.SourceId, token))
                throw new NotFoundException();
            await CheckSourceDestinationAsync(owner, source, changes, token);
        }
        if (deletedPeople.Count > 0 && await JournalEntries.AnyAsync(entry => entry.PersonId != null &&
            deletedPeople.Contains(entry.PersonId.Value) && entry.Person!.UserProfileId != entry.UserProfileId, token))
            throw new ConflictException();
    }

    // The durable source is still at its old parent until this batch is saved.
    private async Task CheckSourceDestinationAsync(Guid owner, JournalSource source, EntityEntry[] changes,
        CancellationToken token)
    {
        if (source.Kind == JournalSourceKind.Analysis)
        {
            // Both edges of Analysis -> Interaction -> profile can change in this save.
            var moved = changes.FirstOrDefault(item => item.State == EntityState.Modified &&
                item.Entity is InteractionAnalysis analysis && analysis.Id == source.SourceId &&
                item.Property(nameof(analysis.InteractionId)).IsModified);
            var interactionId = moved is null
                ? await InteractionAnalyses.Where(row => row.Id == source.SourceId)
                    .Select(row => (Guid?)row.InteractionId).SingleOrDefaultAsync(token) ?? throw new NotFoundException()
                : ((InteractionAnalysis)moved.Entity).InteractionId;
            if (moved is not null &&
                !await JournalSourceAvailableAsync(owner, JournalSourceKind.Interaction, interactionId, token))
                throw new NotFoundException();
            if (changes.Any(item => item.State == EntityState.Modified &&
                item.Entity is Interaction interaction && interaction.Id == interactionId &&
                item.Property(nameof(interaction.UserProfileId)).IsModified && interaction.UserProfileId != owner))
                throw new NotFoundException();
            return;
        }

        foreach (var change in changes)
        {
            if (change.State != EntityState.Modified) continue;
            var valid = change.Entity switch
            {
                Person person when source.Kind == JournalSourceKind.Person && person.Id == source.SourceId &&
                    change.Property(nameof(person.UserProfileId)).IsModified => person.UserProfileId == owner,
                Interaction interaction when source.Kind == JournalSourceKind.Interaction && interaction.Id == source.SourceId &&
                    change.Property(nameof(interaction.UserProfileId)).IsModified => interaction.UserProfileId == owner,
                AnalysisConversationMessage message when source.Kind == JournalSourceKind.Message && message.Id == source.SourceId &&
                    change.Property(nameof(message.ChatId)).IsModified =>
                    await JournalSourceAvailableAsync(owner, JournalSourceKind.Chat, message.ChatId, token),
                _ => true
            };
            if (!valid) throw new NotFoundException();
        }
    }
}
