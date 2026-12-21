using System.Text.Json.Serialization;
using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Interactions.Outcome;
using SocialTelemetry.Application.Features.Interactions.Outcome.Save;

namespace SocialTelemetry.Api.Features.Interactions.Outcome.Save;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class Request
{
    [RouteParam] public Guid InteractionId { get; init; }
    public string? Summary { get; init; }
    public string? Conclusions { get; init; }
    public Guid? ExpectedVersion { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, ApprovedOutcome>
{
    public override void Configure()
    {
        Put("/interactions/{interactionId}/outcome");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.Query.Count != 0) throw new InvalidInputException();
        var result = await scenario.ExecuteAsync(request.InteractionId, request.Summary, request.Conclusions,
            request.ExpectedVersion, cancellationToken);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.OkAsync(result, transport);
    }
}
