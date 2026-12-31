using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.People;
using ProfileEntity = SocialTelemetry.Domain.Users.UserProfile;

namespace SocialTelemetry.Application.Features.Analysis;

// A rejected read carries no materialized private fields. SQL performs bounds checks first.
public sealed record BoundedContextRead<T>(bool ExceedsLimit, T? Value) where T : class;
public sealed record TranscriptEvidence(string? Text, Guid Version, TranscriptReviewStatus ReviewStatus,
    DateTimeOffset? ReviewedAt, string SourceStorageKey, string SourceSha256,
    string? Provider, string? Model, string? TranscriptionVersion);

public sealed record AdvisorParticipant(Guid Id, string DisplayName);
public sealed record AdvisorSituation(Guid Id, string Title, DateTimeOffset OccurredAt, string Description,
    string? OutcomeSummary, string? OutcomeConclusions, DateTimeOffset? OutcomeSavedAt,
    IReadOnlyList<AdvisorParticipant> Participants);

public sealed record GeneralPreview(string Kind, Guid Id, string Title, string Excerpt, DateTimeOffset UpdatedOrOccurredAt,
    string? ApprovedOutcome = null, IReadOnlyList<AdvisorParticipant>? Participants = null, Guid? PersonId = null);

public sealed record GeneralPreviewSelection(IReadOnlyList<GeneralPreview> Previews, IReadOnlySet<Guid> UniqueRequestedIds);

public sealed record GeneralSituationDetail(string Description, string? UserThoughts, string? ApprovedConclusions);

public interface IAnalysisContextQuery
{
    Task<GeneralPreviewSelection> GeneralPreviewsAsync(Guid owner, Guid[] requested, string[] keywords,
        AnalysisOptions limits, CancellationToken token);
    Task<GeneralSituationDetail?> GeneralSituationAsync(Guid owner, Guid id, AnalysisOptions limits, CancellationToken token);
    Task<string?> GeneralJournalContentAsync(Guid owner, Guid id, AnalysisOptions limits, CancellationToken token);
    Task<BoundedContextRead<IReadOnlyList<AdvisorSituation>>> AdvisorSituationsAsync(Guid owner, Guid personId,
        Guid[] requested, AnalysisOptions limits, CancellationToken token);
    IAsyncEnumerable<AnalysisChatMessage> NewestChatAsync(Guid owner, Guid interactionId, int take,
        int characterLimit, CancellationToken cancellationToken);
    Task<BoundedContextRead<Interaction>> InteractionAsync(Guid owner, Guid interactionId, AnalysisOptions limits, CancellationToken cancellationToken);
    Task<BoundedContextRead<ProfileEntity>> UserAsync(Guid owner, AnalysisOptions limits, CancellationToken cancellationToken);
    Task<IReadOnlyList<Guid>> ParticipantIdsAsync(Guid owner, Guid interactionId, int maximumCount, CancellationToken cancellationToken);
    Task<BoundedContextRead<IReadOnlyList<Person>>> PeopleAsync(Guid owner, IReadOnlyList<Guid> participantIds, AnalysisOptions limits, CancellationToken cancellationToken);
    Task<BoundedContextRead<IReadOnlyList<AnalysisInteraction>>> HistoryAsync(Guid owner, Interaction interaction, IReadOnlyList<Guid> participantIds, AnalysisOptions limits, CancellationToken cancellationToken);
    Task<BoundedContextRead<IReadOnlyList<AnalysisFact>>> FactsAsync(Guid owner, Guid personId, AnalysisOptions limits, CancellationToken cancellationToken);
    Task<BoundedContextRead<IReadOnlyList<AnalysisInference>>> InferencesAsync(Guid owner, Guid personId, Guid[] sourceIds, AnalysisOptions limits, CancellationToken cancellationToken);
    Task<BoundedContextRead<IReadOnlyList<InteractionAttachment>>> AttachmentsAsync(Guid owner, Guid parentId, IReadOnlyList<Guid>? selectedIds, AnalysisOptions limits, CancellationToken cancellationToken, ChatTarget? advisor = null);
    Task<BoundedContextRead<TranscriptEvidence>> TranscriptAsync(Guid owner, Guid attachmentId, Guid parentId, int textLimit, CancellationToken cancellationToken, ChatTarget? advisor = null);
}
