using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.Profiles;

namespace SocialTelemetry.Application.Features.AiSelection.Models;

public sealed class Scenario(IProfileAiSelection selection, LocalProfileOperation operation)
{
    public async Task<LocalModelCatalog> ExecuteAsync(CancellationToken cancellationToken)
    {
        operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken);
        return await selection.LocalModelsAsync(admission.CancellationToken);
    }
}
