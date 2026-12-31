using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using SocialTelemetry.Application.Features.GeneralChats;
using Scenario = SocialTelemetry.Application.Features.GeneralChats.Rename.Scenario;

namespace SocialTelemetry.Api.Features.GeneralChats.Rename;

public sealed class Request
{
    [RouteParam] public Guid ChatId { get; init; }
    public string? Title { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, ChatInfo>
{
    public override void Configure()
    {
        Patch("/advisor/chats/{chatId}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(request.ChatId, request.Title, cancellationToken);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.OkAsync(result, transport);
    }
}
