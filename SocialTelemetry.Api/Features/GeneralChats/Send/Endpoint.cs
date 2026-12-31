using System.Text.Json.Serialization;
using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using SocialTelemetry.Api.Features.AiConnection;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Features.Analysis.FollowUp.Send;

namespace SocialTelemetry.Api.Features.GeneralChats.Send;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class Request
{
    [RouteParam] public Guid ChatId { get; init; }
    public Guid MessageId { get; init; }
    public string? Question { get; init; }
    public Guid[]? AttachmentIds { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Turn>
{
    public override void Configure()
    {
        Post("/advisor/chats/{chatId}/messages");
        AllowAnonymous();
        Options(route => route.WithMetadata(new RequireLocalAiRequestAttribute()));
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.Query.Count != 0) throw new InvalidInputException();
        var result = await scenario.AskGeneralAsync(request.ChatId, request.MessageId, request.Question, cancellationToken, request.AttachmentIds);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.ResponseAsync(result.Turn, result.Replayed ? 200 : 201, transport);
    }
}
