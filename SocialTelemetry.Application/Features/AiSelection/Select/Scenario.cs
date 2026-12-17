using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.Profiles;

namespace SocialTelemetry.Application.Features.AiSelection.Select;

public sealed class Scenario(IProfileAiSelection selection, LocalProfileOperation operation)
{
    public async Task<SelectionState> ExecuteAsync(SelectionInput input, CancellationToken cancellationToken)
    {
        operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken, userMutation: true);
        if (string.IsNullOrWhiteSpace(input.ProviderId)) throw new AiProviderException(AiFailure.NotConnected);
        SocialTelemetry.Application.Features.AiConnection.SelectModel.Scenario.ValidateInput(input.ModelId);
        return await selection.SelectAsync(input, admission.CancellationToken);
    }
}
