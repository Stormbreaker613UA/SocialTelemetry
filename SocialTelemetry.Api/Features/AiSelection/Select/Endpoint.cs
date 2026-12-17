using FastEndpoints;
using SocialTelemetry.Application.Features.AiSelection;
using SocialTelemetry.Api.Common.Profiles;
using Scenario = SocialTelemetry.Application.Features.AiSelection.Select.Scenario;

namespace SocialTelemetry.Api.Features.AiSelection.Select;

public sealed record Request(string ProviderId, string ModelId, Guid? ConnectionId = null);

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, SelectionState>
{
    public override void Configure() { Put("/ai-connection/selection"); AllowAnonymous(); }
    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(new SelectionInput(request.ProviderId, request.ModelId, request.ConnectionId), cancellationToken);
        await Send.OkAsync(result, HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken);
    }
}
