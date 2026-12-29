using SocialTelemetry.Application.Features.Analysis.FollowUp;
using FastEndpoints;
using SocialTelemetry.Application.Features.Analysis.FollowUp.GetMessages;

namespace SocialTelemetry.Api.Features.PersonAdvisor.GetMessages;

public sealed class Request
{
    [RouteParam] public Guid PersonId { get; init; }
    public int Offset { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Result>
{
    public override void Configure()
    {
        Get("/people/{personId}/messages");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(ChatTarget.Person(request.PersonId), request.Offset, cancellationToken);
        await Send.OkAsync(result, cancellationToken);
    }
}
