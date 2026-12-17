using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.Profiles;

namespace SocialTelemetry.Application.Features.AiSelection.Disable;

public sealed class Scenario(IProfileAiSelection selection, LocalProfileOperation operation)
{
    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken, userMutation: true);
        await selection.DisableAsync(admission.CancellationToken);
    }
}
