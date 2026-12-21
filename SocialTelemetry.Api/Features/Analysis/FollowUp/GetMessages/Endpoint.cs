using FastEndpoints;
using SocialTelemetry.Application.Features.Analysis.FollowUp.GetMessages;

namespace SocialTelemetry.Api.Features.Analysis.FollowUp.GetMessages;

public sealed class Request
{
    [RouteParam] public Guid InteractionId { get; init; }
    public int Offset { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Result>
{
    public override void Configure()
    {
        Get("/interactions/{interactionId}/messages");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(request.InteractionId, request.Offset, cancellationToken);
        await Send.OkAsync(result, cancellationToken);
    }
}
