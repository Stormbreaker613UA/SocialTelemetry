using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Application.Features.Interactions.Outcome.Save;

public sealed class Scenario(IOutcomePersistence persistence, AnalysisOptions limits, LocalProfileOperation operation)
{
    public async Task<ApprovedOutcome> ExecuteAsync(Guid interactionId, string? summary, string? conclusions,
        Guid? expectedVersion, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken, userMutation: true);
        if (expectedVersion == Guid.Empty || summary is null || conclusions is null ||
            !OutcomeText.IsValid(summary, conclusions, limits)) throw new InvalidInputException();
        return await persistence.SaveAsync(owner, interactionId, Approve, admission.CancellationToken);

        ApprovedOutcome Approve(Interaction interaction)
        {
            if (interaction.OutcomeVersion != expectedVersion) throw new ConflictException();
            var version = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var savedAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
            interaction.OutcomeSummary = summary.Trim();
            interaction.OutcomeConclusions = conclusions.Trim();
            interaction.OutcomeSavedAt = savedAt;
            interaction.OutcomeVersion = version;
            return new ApprovedOutcome(interaction.Id, interaction.OutcomeSummary, interaction.OutcomeConclusions, savedAt, version);
        }
    }
}
