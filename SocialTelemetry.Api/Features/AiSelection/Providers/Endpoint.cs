using FastEndpoints;
using SocialTelemetry.Application.Features.AiSelection;
using SocialTelemetry.Api.Common.Profiles;
using Scenario = SocialTelemetry.Application.Features.AiSelection.Providers.Scenario;

namespace SocialTelemetry.Api.Features.AiSelection.Providers;


public sealed class Endpoint(Scenario scenario) : EndpointWithoutRequest<IReadOnlyList<ProviderChoice>>
{
    public override void Configure() { Get("/ai-connection/providers"); AllowAnonymous(); }
    public override async Task HandleAsync(CancellationToken cancellationToken)
    {
        await Send.OkAsync(await scenario.ExecuteAsync(cancellationToken), cancellationToken);
    }
}
