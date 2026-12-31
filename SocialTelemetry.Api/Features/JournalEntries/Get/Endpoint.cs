using FastEndpoints;
using SocialTelemetry.Application.Features.JournalEntries;
using Scenario = SocialTelemetry.Application.Features.JournalEntries.Get.Scenario;

namespace SocialTelemetry.Api.Features.JournalEntries.Get;

public sealed class Request
{
    [RouteParam] public Guid EntryId { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, EntryDetails>
{
    public override void Configure()
    {
        Get("/journal/entries/{entryId}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var result = await scenario.ExecuteAsync(request.EntryId, cancellationToken);
        await Send.OkAsync(result, cancellationToken);
    }
}
