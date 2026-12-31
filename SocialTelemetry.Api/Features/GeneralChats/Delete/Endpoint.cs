using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using Scenario = SocialTelemetry.Application.Features.GeneralChats.Delete.Scenario;

namespace SocialTelemetry.Api.Features.GeneralChats.Delete;

public sealed class Request
{
    [RouteParam] public Guid ChatId { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request>
{
    public override void Configure()
    {
        Delete("/advisor/chats/{chatId}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        await scenario.ExecuteAsync(request.ChatId, cancellationToken);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.NoContentAsync(transport);
    }
}
