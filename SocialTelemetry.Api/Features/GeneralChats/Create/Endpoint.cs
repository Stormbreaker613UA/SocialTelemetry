using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using SocialTelemetry.Application.Features.GeneralChats;
using Scenario = SocialTelemetry.Application.Features.GeneralChats.Create.Scenario;

namespace SocialTelemetry.Api.Features.GeneralChats.Create;

public sealed class Request
{
    public string? Title { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, ChatInfo>
{
    public override void Configure()
    {
        Post("/advisor/chats");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(request.Title, cancellationToken);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.ResponseAsync(result, 201, transport);
    }
}
