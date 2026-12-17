using FastEndpoints;
using SocialTelemetry.Application.Features.AiSelection;
using SocialTelemetry.Api.Common.Profiles;
using Scenario = SocialTelemetry.Application.Features.AiSelection.Models.Scenario;
using SocialTelemetry.Api.Features.AiConnection;

namespace SocialTelemetry.Api.Features.AiSelection.Models;

public sealed record Response(ModelCatalogResponse Catalog, string Source);

public sealed class Endpoint(Scenario scenario) : EndpointWithoutRequest<Response>
{
    public override void Configure() { Get("/ai-connection/local/models"); AllowAnonymous(); }
    public override async Task HandleAsync(CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(cancellationToken);
        await Send.OkAsync(new Response(ModelCatalogResponse.From(result.Catalog), result.Source), cancellationToken);
    }
}
