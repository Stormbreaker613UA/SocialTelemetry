using FastEndpoints;
using SocialTelemetry.Application.Features.JournalEntries.List;
using Scenario = SocialTelemetry.Application.Features.JournalEntries.List.Scenario;

namespace SocialTelemetry.Api.Features.JournalEntries.List;

public sealed class Request
{
    [QueryParam] public int Offset { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Page>
{
    public override void Configure()
    {
        Get("/journal/entries");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(request.Offset, cancellationToken);
        await Send.OkAsync(result, cancellationToken);
    }
}
