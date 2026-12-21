using System.Text.Json.Serialization;
using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using SocialTelemetry.Api.Features.AiConnection;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Features.Analysis.FollowUp.Send;

namespace SocialTelemetry.Api.Features.Analysis.FollowUp.Retry;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class Request
{
    [RouteParam] public Guid InteractionId { get; init; }
    [RouteParam] public Guid MessageId { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Turn>
{
    public override void Configure()
    {
        Post("/interactions/{interactionId}/messages/{messageId}/retry");
        AllowAnonymous();
        Options(route => route.WithMetadata(new RequireLocalAiRequestAttribute()));
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.Query.Count != 0) throw new InvalidInputException();
        var result = await scenario.RetryAsync(request.InteractionId, request.MessageId, cancellationToken);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.ResponseAsync(result.Turn, result.Replayed ? 200 : 201, transport);
    }
}
