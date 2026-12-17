using FastEndpoints;
using SocialTelemetry.Application.Features.AiSelection;
using SocialTelemetry.Api.Common.Profiles;
using Scenario = SocialTelemetry.Application.Features.AiSelection.Disable.Scenario;

namespace SocialTelemetry.Api.Features.AiSelection.Disable;


public sealed class Endpoint(Scenario scenario) : EndpointWithoutRequest
{
    public override void Configure() { Delete("/ai-connection/selection"); AllowAnonymous(); }
    public override async Task HandleAsync(CancellationToken cancellationToken)
    {
        await scenario.ExecuteAsync(cancellationToken);
        await Send.NoContentAsync(HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken);
    }
}
