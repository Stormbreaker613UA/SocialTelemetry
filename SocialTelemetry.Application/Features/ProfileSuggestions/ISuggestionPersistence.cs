using SocialTelemetry.Domain.People;

namespace SocialTelemetry.Application.Features.ProfileSuggestions;

public sealed record PendingSuggestion(Guid Id, Guid PersonId, string DisplayName, string Field, string SuggestedValue,
    SuggestionStatus Status, DateTimeOffset CreatedAt, Guid AnalysisId, Guid InteractionId, string Summary, string? Provider, string? Model,
    string? SchemaVersion, string? PromptVersion, DateTimeOffset AnalysisCreatedAt);

public sealed record ReviewedSuggestion(Guid Id, Guid PersonId, Guid AnalysisId, string Field, string SuggestedValue,
    SuggestionStatus Status, string? AcceptedValue, DateTimeOffset ReviewedAt);

public interface ISuggestionPersistence
{
    Task<IReadOnlyList<PendingSuggestion>> ListPendingAsync(Guid owner, Guid analysisId, int offset, int take,
        CancellationToken cancellationToken);

    Task<ReviewedSuggestion> ReviewAsync(Guid owner, Guid analysisId, Guid suggestionId,
        Func<SuggestedProfileUpdate, Person, ReviewedSuggestion> review, CancellationToken cancellationToken);
}
