using FastEndpoints;
using SocialTelemetry.Application.Features.ProfileSuggestions.GetPending;

namespace SocialTelemetry.Api.Features.ProfileSuggestions.GetPending;

public sealed class Request
{
    [RouteParam] public Guid AnalysisId { get; init; }
    public int Offset { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Result>
{
    public override void Configure()
    {
        Get("/analyses/{analysisId}/suggestions");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(request.AnalysisId, request.Offset, cancellationToken);
        await Send.OkAsync(result, cancellationToken);
    }
}
