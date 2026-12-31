using SocialTelemetry.Application.Features.Analysis.FollowUp;
using FastEndpoints;
using SocialTelemetry.Application.Features.Analysis.FollowUp.GetMessages;

namespace SocialTelemetry.Api.Features.GeneralChats.GetMessages;

public sealed class Request
{
    [RouteParam] public Guid ChatId { get; init; }
    public int Offset { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Result>
{
    public override void Configure()
    {
        Get("/advisor/chats/{chatId}/messages");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(ChatTarget.General(request.ChatId), request.Offset, cancellationToken);
        await Send.OkAsync(result, cancellationToken);
    }
}
