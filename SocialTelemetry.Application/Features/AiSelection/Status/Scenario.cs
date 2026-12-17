using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.Profiles;

namespace SocialTelemetry.Application.Features.AiSelection.Status;

public sealed class Scenario(IProfileAiSelection selection, LocalProfileOperation operation)
{
    public async Task<SelectionState> ExecuteAsync(CancellationToken cancellationToken)
    {
        operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken);
        return await selection.ReadAsync(admission.CancellationToken);
    }
}
