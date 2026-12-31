using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using Scenario = SocialTelemetry.Application.Features.JournalEntries.Delete.Scenario;

namespace SocialTelemetry.Api.Features.JournalEntries.Delete;

public sealed class Request
{
    [RouteParam] public Guid EntryId { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request>
{
    public override void Configure()
    {
        Delete("/journal/entries/{entryId}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        await scenario.ExecuteAsync(request.EntryId, cancellationToken);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.NoContentAsync(transport);
    }
}
