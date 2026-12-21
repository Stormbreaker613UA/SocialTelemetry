using System.Text.Json.Serialization;
using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using SocialTelemetry.Application.Features.ProfileSuggestions;
using SocialTelemetry.Application.Features.ProfileSuggestions.Review;

namespace SocialTelemetry.Api.Features.ProfileSuggestions.Accept;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class Request
{
    [RouteParam] public Guid AnalysisId { get; init; }
    [RouteParam] public Guid SuggestionId { get; init; }
    // Omission accepts the original. An explicit null must not silently accept it.
    public string? EditedValue
    {
        get;
        init => field = value ?? throw new System.Text.Json.JsonException();
    }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, ReviewedSuggestion>
{
    public override void Configure()
    {
        Post("/analyses/{analysisId}/suggestions/{suggestionId}/accept");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.Query.Count != 0) throw new SocialTelemetry.Application.Exceptions.InvalidInputException();
        var result = await scenario.AcceptAsync(request.AnalysisId, request.SuggestionId, request.EditedValue, cancellationToken);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.OkAsync(result, transport);
    }
}
