using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using SocialTelemetry.Application.Features.ProfileSuggestions;
using SocialTelemetry.Application.Features.ProfileSuggestions.Review;

namespace SocialTelemetry.Api.Features.ProfileSuggestions.Reject;

public sealed class Request
{
    [RouteParam] public Guid AnalysisId { get; init; }
    [RouteParam] public Guid SuggestionId { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, ReviewedSuggestion>
{
    public override void Configure()
    {
        Post("/analyses/{analysisId}/suggestions/{suggestionId}/reject");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.RejectAsync(request.AnalysisId, request.SuggestionId, cancellationToken);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.OkAsync(result, transport);
    }
}
