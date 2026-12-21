using System.Text.Json.Serialization;
using FastEndpoints;
using SocialTelemetry.Api.Features.AiConnection;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Interactions.Outcome;
using SocialTelemetry.Application.Features.Interactions.Outcome.Draft;

namespace SocialTelemetry.Api.Features.Interactions.Outcome.Draft;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class Request
{
    [RouteParam] public Guid InteractionId { get; init; }
    public OutcomeText? PreviousDraft { get; init; }
    public string? RevisionInstruction { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Result>
{
    public override void Configure()
    {
        Post("/interactions/{interactionId}/outcome/draft");
        AllowAnonymous();
        Options(route => route.WithMetadata(new RequireLocalAiRequestAttribute()));
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.Query.Count != 0) throw new InvalidInputException();
        var result = await scenario.ExecuteAsync(request.InteractionId, request.PreviousDraft,
            request.RevisionInstruction, cancellationToken);
        await Send.OkAsync(result, cancellationToken);
    }
}
