using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Features.Analysis;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.People;
using ProfileEntity = SocialTelemetry.Domain.Users.UserProfile;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class AnalysisContextQuery(AppDbContext database) : IAnalysisContextQuery
{
    public async IAsyncEnumerable<AnalysisChatMessage> NewestChatAsync(Guid owner, Guid interactionId, int take,
        int characterLimit, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Keep the boundary row in order, but don't fetch an oversized body or skip over it.
        var rows = FollowUpPersistence.NewestOwned(database, owner, ChatTarget.Situation(interactionId)).Take(take)
            .Select(row => new
            {
                row.Role,
                Content = row.Content.Length <= characterLimit ? row.Content : null
            });
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (row.Content is null || row.Role is not ("user" or "assistant")) yield break;
            yield return new AnalysisChatMessage(row.Role, row.Content);
        }
    }

    public async Task<BoundedContextRead<Interaction>> InteractionAsync(Guid owner, Guid interactionId, AnalysisOptions limits, CancellationToken cancellationToken)
    {
        var query = database.Interactions.AsNoTracking().Where(stored => stored.Id == interactionId && stored.UserProfileId == owner);
        if (await query.AnyAsync(stored => stored.Title.Length > limits.InteractionTitleCharacters || stored.Description.Length > limits.InteractionDescriptionCharacters ||
            (stored.UserThoughts != null && stored.UserThoughts.Length > limits.UserThoughtsCharacters), cancellationToken))
            return new(true, null);
        return new(false, await query.SingleOrDefaultAsync(cancellationToken));
    }

    public async Task<BoundedContextRead<ProfileEntity>> UserAsync(Guid owner, AnalysisOptions limits, CancellationToken cancellationToken)
    {
        var query = database.UserProfiles.AsNoTracking().Where(profile => profile.Id == owner);
        if (await query.AnyAsync(profile => profile.DisplayName.Length > limits.ProfileFieldCharacters ||
            (profile.AboutMe != null && profile.AboutMe.Length > limits.ProfileFieldCharacters) ||
            (profile.CommunicationStyle != null && profile.CommunicationStyle.Length > limits.ProfileFieldCharacters) ||
            (profile.Goals != null && profile.Goals.Length > limits.ProfileFieldCharacters) ||
            (profile.Preferences != null && profile.Preferences.Length > limits.ProfileFieldCharacters) ||
            (profile.Boundaries != null && profile.Boundaries.Length > limits.ProfileFieldCharacters) ||
            (profile.AiInstructions != null && profile.AiInstructions.Length > limits.ProfileFieldCharacters), cancellationToken))
            return new(true, null);
        return new(false, await query.SingleAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<Guid>> ParticipantIdsAsync(Guid owner, Guid interactionId, int maximumCount, CancellationToken cancellationToken) =>
        await database.InteractionParticipants.AsNoTracking()
            .Where(participant => participant.InteractionId == interactionId && participant.Interaction!.UserProfileId == owner)
            .OrderBy(participant => participant.PersonId).Select(participant => participant.PersonId)
            .Take(maximumCount).ToListAsync(cancellationToken);

    public async Task<BoundedContextRead<IReadOnlyList<Person>>> PeopleAsync(Guid owner, IReadOnlyList<Guid> participantIds, AnalysisOptions limits, CancellationToken cancellationToken)
    {
        var query = database.People.AsNoTracking().Where(person => participantIds.Contains(person.Id) && person.UserProfileId == owner);
        if (await query.AnyAsync(person => person.DisplayName.Length > limits.ProfileFieldCharacters ||
            (person.Gender != null && person.Gender.Length > limits.ProfileFieldCharacters) ||
            (person.Description != null && person.Description.Length > limits.ProfileFieldCharacters) ||
            (person.HowWeMet != null && person.HowWeMet.Length > limits.ProfileFieldCharacters) ||
            (person.Notes != null && person.Notes.Length > limits.ProfileFieldCharacters), cancellationToken))
            return new(true, null);
        return new(false, await query.OrderBy(person => person.Id).ToListAsync(cancellationToken));
    }

    public async Task<BoundedContextRead<IReadOnlyList<AnalysisInteraction>>> HistoryAsync(Guid owner, Interaction interaction,
        IReadOnlyList<Guid> participantIds, AnalysisOptions limits, CancellationToken cancellationToken)
    {
        var query = database.Interactions.AsNoTracking().Where(previous =>
            previous.UserProfileId == owner && previous.Id != interaction.Id && previous.OccurredAt <= interaction.OccurredAt &&
            previous.Participants.Any(participant => participantIds.Contains(participant.PersonId)) &&
            !previous.Participants.Any(participant => !participantIds.Contains(participant.PersonId) || participant.Person.UserProfileId != owner))
            .OrderByDescending(previous => previous.OccurredAt).ThenBy(previous => previous.Id).Take(limits.PreviousInteractions);
        if (await query.AnyAsync(previous => previous.Title.Length > limits.InteractionTitleCharacters ||
            previous.Description.Length > limits.InteractionDescriptionCharacters ||
            (previous.UserThoughts != null && previous.UserThoughts.Length > limits.UserThoughtsCharacters), cancellationToken))
            return new(true, null);
        return new(false, await query.Select(previous => new AnalysisInteraction(previous.Id, previous.Title, previous.Description,
            previous.UserThoughts, previous.OccurredAt,
            previous.Participants.OrderBy(participant => participant.PersonId).Select(participant => participant.PersonId).ToList()))
            .ToListAsync(cancellationToken));
    }

    public async Task<GeneralPreviewSelection> GeneralPreviewsAsync(Guid owner, Guid[] requested, string[] keywords,
        AnalysisOptions limits, CancellationToken token)
    {
        var count = limits.PreviousInteractions;
        var title = limits.InteractionTitleCharacters;
        var excerpt = limits.OutcomeSummaryCharacters;
        // Match whole words, not substrings of another name. Keep original case variants for SQLite.
        var names = keywords.Select(word => $" {word} ").ToArray();
        // Short names (e.g. Li) are valid contacts. Avoid matching ordinary articles in multi-word titles.
        var words = keywords.Where(word => word.Length >= 3).Select(word => $" {word} ").ToArray();
        var eligiblePeople = database.People.AsNoTracking()
            .Where(person => person.UserProfileId == owner && person.DisplayName.Length <= title);
        var eligibleSituations = database.Interactions.AsNoTracking()
            .Where(row => row.UserProfileId == owner && row.Title.Length <= title &&
                row.Participants.Count <= limits.Participants &&
                !row.Participants.Any(member => member.Person.UserProfileId != owner || member.Person.DisplayName.Length > title));
        var eligibleEntries = database.JournalEntries.AsNoTracking()
            .Where(row => row.UserProfileId == owner && row.Title.Length <= title &&
                (row.PersonId == null || row.Person!.UserProfileId == owner));

        // Each primary key occurs at most once per kind. Keep duplicates across kinds before paging.
        var uniqueRequestedIds = new HashSet<Guid>();
        if (requested.Length > 0)
        {
            var ids = await eligiblePeople.Where(row => requested.Contains(row.Id)).Select(row => row.Id)
                .Concat(eligibleSituations.Where(row => requested.Contains(row.Id)).Select(row => row.Id))
                .Concat(eligibleEntries.Where(row => requested.Contains(row.Id)).Select(row => row.Id))
                .ToListAsync(token);
            uniqueRequestedIds = ids.GroupBy(id => id).Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet();
        }

        var people = await eligiblePeople
            .Where(person => requested.Contains(person.Id) || names.Any(word =>
                (" " + person.DisplayName.ToLower() + " ").Contains(word) ||
                (" " + person.DisplayName + " ").Contains(word)))
            .OrderByDescending(person => requested.Contains(person.Id))
            .ThenByDescending(person => person.UpdatedAt).ThenBy(person => person.Id).Take(count)
            .Select(person => new GeneralPreview("person", person.Id, person.DisplayName,
                (person.Notes ?? person.Description ?? "").Substring(0, excerpt), person.UpdatedAt, null, null, null))
            .ToListAsync(token);

        var contacts = people.Select(person => person.Id).ToArray();
        var situations = await eligibleSituations
            .Where(row => requested.Contains(row.Id) || row.Participants.Any(member => contacts.Contains(member.PersonId)) ||
                words.Any(word => (" " + row.Title.ToLower() + " ").Contains(word) || (" " + row.Title + " ").Contains(word)))
            .OrderByDescending(row => requested.Contains(row.Id))
            .ThenByDescending(row => row.OccurredAt).ThenBy(row => row.Id).Take(count)
            .Select(row => new GeneralPreview("situation", row.Id, row.Title, row.Description.Substring(0, excerpt),
                row.OccurredAt, row.OutcomeSavedAt != null && row.OutcomeSummary != null
                    ? row.OutcomeSummary.Substring(0, excerpt) : null,
                row.Participants.OrderBy(member => member.PersonId)
                    .Select(member => new AdvisorParticipant(member.PersonId, member.Person.DisplayName)).ToList(), null))
            .ToListAsync(token);

        var entries = await eligibleEntries
            .Where(row => requested.Contains(row.Id) || (row.PersonId != null && contacts.Contains(row.PersonId.Value)) ||
                words.Any(word => (" " + row.Title.ToLower() + " ").Contains(word) || (" " + row.Title + " ").Contains(word)))
            .OrderByDescending(row => requested.Contains(row.Id))
            .ThenByDescending(row => row.UpdatedAt).ThenBy(row => row.Id).Take(count)
            .Select(row => new GeneralPreview("journalEntry", row.Id, row.Title, row.Content.Substring(0, excerpt),
                row.UpdatedAt, null, null, row.PersonId))
            .ToListAsync(token);
        return new GeneralPreviewSelection([.. people, .. situations, .. entries], uniqueRequestedIds);
    }

    public Task<GeneralSituationDetail?> GeneralSituationAsync(Guid owner, Guid id, AnalysisOptions limits, CancellationToken token) =>
        database.Interactions.AsNoTracking()
            .Where(row => row.Id == id && row.UserProfileId == owner &&
                row.Participants.Count <= limits.Participants &&
                !row.Participants.Any(member => member.Person.UserProfileId != owner) &&
                row.Description.Length <= limits.InteractionDescriptionCharacters &&
                (row.UserThoughts == null || row.UserThoughts.Length <= limits.UserThoughtsCharacters) &&
                (row.OutcomeConclusions == null || row.OutcomeConclusions.Length <= limits.OutcomeConclusionsCharacters))
            .Select(row => new GeneralSituationDetail(row.Description, row.UserThoughts,
                row.OutcomeSavedAt != null ? row.OutcomeConclusions : null))
            .SingleOrDefaultAsync(token);

    public Task<string?> GeneralJournalContentAsync(Guid owner, Guid id, AnalysisOptions limits, CancellationToken token) =>
        database.JournalEntries.AsNoTracking()
            .Where(row => row.Id == id && row.UserProfileId == owner &&
                (row.PersonId == null || row.Person!.UserProfileId == owner) &&
                row.Content.Length <= limits.TextEvidenceCharacters)
            .Select(row => row.Content)
            .SingleOrDefaultAsync(token);

    public async Task<BoundedContextRead<IReadOnlyList<AdvisorSituation>>> AdvisorSituationsAsync(Guid owner,
        Guid personId, Guid[] requested, AnalysisOptions limits, CancellationToken token)
    {
        var candidates = database.Interactions.AsNoTracking().Where(row => row.UserProfileId == owner &&
            row.Participants.Any(member => member.PersonId == personId) &&
            !row.Participants.Any(member => member.Person.UserProfileId != owner));
        var page = candidates.Where(row => row.Participants.Count <= limits.Participants &&
                row.Title.Length <= limits.InteractionTitleCharacters && row.Description.Length <= limits.InteractionDescriptionCharacters &&
                (row.OutcomeSummary == null || row.OutcomeSummary.Length <= limits.OutcomeSummaryCharacters) &&
                (row.OutcomeConclusions == null || row.OutcomeConclusions.Length <= limits.OutcomeConclusionsCharacters) &&
                !row.Participants.Any(member => member.Person.DisplayName.Length > limits.ProfileFieldCharacters))
            .OrderByDescending(row => requested.Contains(row.Id))
            .ThenByDescending(row => row.OccurredAt).ThenBy(row => row.Id).Take(limits.PreviousInteractions);
        var results = await page.Select(row => new AdvisorSituation(row.Id, row.Title, row.OccurredAt, row.Description,
            row.OutcomeSummary, row.OutcomeConclusions, row.OutcomeSavedAt, row.Participants.OrderBy(member => member.PersonId)
                .Select(member => new AdvisorParticipant(member.PersonId, member.Person.DisplayName)).ToList()))
            .ToListAsync(token);
        if (requested.Except(results.Select(row => row.Id)).Any())
        {
            var accessible = await candidates.CountAsync(row => requested.Contains(row.Id), token);
            return new(accessible == requested.Length, null);
        }
        return new(false, results);
    }

    public async Task<BoundedContextRead<IReadOnlyList<AnalysisFact>>> FactsAsync(Guid owner, Guid personId, AnalysisOptions limits, CancellationToken cancellationToken)
    {
        var query = database.PersonFacts.AsNoTracking().Where(fact => fact.PersonId == personId && fact.Person.UserProfileId == owner)
            .OrderByDescending(fact => fact.CreatedAt).ThenBy(fact => fact.Id).Take(limits.FactsPerPerson);
        if (await query.AnyAsync(fact => fact.Value.Length > limits.FactValueCharacters ||
            (fact.Source != null && fact.Source.Length > limits.FactSourceCharacters), cancellationToken))
            return new(true, null);
        return new(false, await query.Select(fact => new AnalysisFact(fact.Id, fact.Value, fact.Source)).ToListAsync(cancellationToken));
    }

    public async Task<BoundedContextRead<IReadOnlyList<AnalysisInference>>> InferencesAsync(Guid owner, Guid personId, Guid[] sourceIds,
        AnalysisOptions limits, CancellationToken cancellationToken)
    {
        var query = database.PersonInferences.AsNoTracking().Where(inference => inference.PersonId == personId &&
            inference.Person.UserProfileId == owner &&
            (inference.SourceInteractionId == null || (sourceIds.Contains(inference.SourceInteractionId.Value) &&
                inference.SourceInteraction != null && inference.SourceInteraction.UserProfileId == owner)))
            .OrderByDescending(inference => inference.CreatedAt).ThenBy(inference => inference.Id).Take(limits.InferencesPerPerson);
        if (await query.AnyAsync(inference => inference.Value.Length > limits.InferenceValueCharacters ||
            inference.Confidence < 0 || inference.Confidence > 1, cancellationToken))
            return new(true, null);
        return new(false, await query.Select(inference => new AnalysisInference(inference.Id, inference.Value,
            inference.Confidence, inference.SourceInteractionId)).ToListAsync(cancellationToken));
    }

    public async Task<BoundedContextRead<IReadOnlyList<InteractionAttachment>>> AttachmentsAsync(Guid owner, Guid parentId,
        IReadOnlyList<Guid>? selectedIds, AnalysisOptions limits, CancellationToken cancellationToken, Guid? personId = null)
    {
        var query = database.InteractionAttachments.AsNoTracking();
        query = personId.HasValue
            ? query.Where(attachment => attachment.ChatId == parentId && attachment.Chat!.PersonId == personId &&
                attachment.Chat.Person!.UserProfileId == owner)
            : query.Where(attachment => attachment.InteractionId == parentId && attachment.Interaction!.UserProfileId == owner);
        query = selectedIds is null ? query.Where(attachment => attachment.Status == AttachmentStatus.Ready)
            : query.Where(attachment => selectedIds.Contains(attachment.Id));
        if (await query.AnyAsync(attachment => attachment.TextContent != null &&
            attachment.TextContent.Length > limits.TextEvidenceCharacters, cancellationToken))
            return new(true, null);
        return new(false, await query.OrderBy(attachment => attachment.Id).Take(limits.EvidenceCount + 1).ToListAsync(cancellationToken));
    }

    public async Task<BoundedContextRead<TranscriptEvidence>> TranscriptAsync(Guid owner, Guid attachmentId, Guid parentId,
        int textLimit, CancellationToken cancellationToken, Guid? personId = null)
    {
        var query = database.AttachmentTranscripts.AsNoTracking().Where(row => row.AttachmentId == attachmentId);
        query = personId.HasValue
            ? query.Where(row => row.Attachment.ChatId == parentId && row.Attachment.Chat!.PersonId == personId &&
                row.Attachment.Chat.Person!.UserProfileId == owner)
            : query.Where(row => row.Attachment.InteractionId == parentId && row.Attachment.Interaction!.UserProfileId == owner);
        if (await query.AnyAsync(transcript => (transcript.CorrectedText ?? transcript.GeneratedText ?? string.Empty).Length > textLimit, cancellationToken))
            return new(true, null);
        // Project only effective text; never materialize unused generated content.
        return new(false, await query.Select(stored => new TranscriptEvidence(stored.CorrectedText ?? stored.GeneratedText,
            stored.Version, stored.ReviewStatus, stored.ReviewedAt, stored.SourceStorageKey, stored.SourceSha256,
            stored.Provider, stored.Model, stored.TranscriptionVersion)).SingleOrDefaultAsync(cancellationToken));
    }
}
