using System.Text.Json.Serialization;
using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using SocialTelemetry.Application.Features.JournalEntries;
using Scenario = SocialTelemetry.Application.Features.JournalEntries.Update.Scenario;

namespace SocialTelemetry.Api.Features.JournalEntries.Update;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class Request
{
    [RouteParam] public Guid EntryId { get; init; }
    public string? Title { get; init; }
    public string? Content { get; init; }
    public SourceKey[]? Sources { get; init; }
    [JsonIgnore] public bool PersonSpecified { get; private set; }
    public Guid? PersonId
    {
        get;
        init { field = value; PersonSpecified = true; }
    }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, EntryDetails>
{
    public override void Configure()
    {
        Put("/journal/entries/{entryId}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var input = new EntryInput(request.Title, request.Content, request.PersonId, request.Sources, request.PersonSpecified);
        var result = await scenario.ExecuteAsync(request.EntryId, input, cancellationToken);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.OkAsync(result, transport);
    }
}
