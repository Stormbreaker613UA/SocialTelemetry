using FastEndpoints;
using SocialTelemetry.Application.Features.GeneralChats;
using Scenario = SocialTelemetry.Application.Features.GeneralChats.Get.Scenario;

namespace SocialTelemetry.Api.Features.GeneralChats.Get;

public sealed class Request
{
    [RouteParam] public Guid ChatId { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, ChatInfo>
{
    public override void Configure()
    {
        Get("/advisor/chats/{chatId}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(request.ChatId, cancellationToken);
        await Send.OkAsync(result, cancellationToken);
    }
}
