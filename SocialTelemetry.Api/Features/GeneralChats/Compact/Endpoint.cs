using SocialTelemetry.Application.Features.Analysis.FollowUp;
using System.Text.Json.Serialization;
using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using SocialTelemetry.Api.Features.AiConnection;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.FollowUp.Compact;

namespace SocialTelemetry.Api.Features.GeneralChats.Compact;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class Request
{
    [RouteParam] public Guid ChatId { get; init; }
}

public sealed record Response(bool Compacted);

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/advisor/chats/{chatId}/messages/compact");
        AllowAnonymous();
        Options(route => route.WithMetadata(new RequireLocalAiRequestAttribute()));
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.Query.Count != 0) throw new InvalidInputException();
        var changed = await scenario.ExecuteAsync(ChatTarget.General(request.ChatId), cancellationToken);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.ResponseAsync(new Response(changed), 200, transport);
    }
}
