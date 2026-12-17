using FastEndpoints;
using SocialTelemetry.Application.Features.AiSelection;
using SocialTelemetry.Api.Common.Profiles;
using Scenario = SocialTelemetry.Application.Features.AiSelection.Status.Scenario;

namespace SocialTelemetry.Api.Features.AiSelection.Status;


public sealed class Endpoint(Scenario scenario) : EndpointWithoutRequest<SelectionState>
{
    public override void Configure() { Get("/ai-connection/selection"); AllowAnonymous(); }
    public override async Task HandleAsync(CancellationToken cancellationToken)
    {
        await Send.OkAsync(await scenario.ExecuteAsync(cancellationToken), cancellationToken);
    }
}
