using FastEndpoints;
using SocialTelemetry.Application.Features.GeneralChats.List;
using Scenario = SocialTelemetry.Application.Features.GeneralChats.List.Scenario;

namespace SocialTelemetry.Api.Features.GeneralChats.List;

public sealed class Request
{
    [QueryParam] public int Offset { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Page>
{
    public override void Configure()
    {
        Get("/advisor/chats");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(request.Offset, cancellationToken);
        await Send.OkAsync(result, cancellationToken);
    }
}
