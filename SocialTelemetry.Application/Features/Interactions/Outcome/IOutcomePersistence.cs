using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Application.Features.Interactions.Outcome;

public sealed record OutcomeText(string Summary, string Conclusions)
{
    internal static bool IsValid(string? summary, string? conclusions, AnalysisOptions limits) =>
        ValidField(summary, limits.OutcomeSummaryCharacters) && ValidField(conclusions, limits.OutcomeConclusionsCharacters);

    private static bool ValidField(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Contains('\0');
}

public sealed record PriorHypothesis(Guid AnalysisId, string Summary);
public sealed record ApprovedOutcome(Guid InteractionId, string Summary, string Conclusions, DateTimeOffset SavedAt, Guid Version);

public interface IOutcomePersistence
{
    Task<PriorHypothesis?> LatestAsync(Guid owner, Guid interactionId, int characterLimit, CancellationToken cancellationToken);
    Task ValidateDraftAsync(Guid owner, Func<CancellationToken, Task> verifyContext,
        Func<CancellationToken, Task<IAiExecutionLease>> acquireLease, CancellationToken cancellationToken);
    Task<ApprovedOutcome> SaveAsync(Guid owner, Guid interactionId, Func<Interaction, ApprovedOutcome> approve,
        CancellationToken cancellationToken);
}
