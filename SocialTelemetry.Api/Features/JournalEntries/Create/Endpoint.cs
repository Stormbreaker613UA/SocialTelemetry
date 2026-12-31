using System.Text.Json.Serialization;
using FastEndpoints;
using SocialTelemetry.Api.Common.Profiles;
using SocialTelemetry.Application.Features.JournalEntries;
using Scenario = SocialTelemetry.Application.Features.JournalEntries.Create.Scenario;

namespace SocialTelemetry.Api.Features.JournalEntries.Create;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class Request
{
    public string? Title { get; init; }
    public string? Content { get; init; }
    public SourceKey[]? Sources { get; init; }
    public Guid? PersonId { get; init; }
}

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, EntryDetails>
{
    public override void Configure()
    {
        Post("/journal/entries");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var input = new EntryInput(request.Title, request.Content, request.PersonId, request.Sources);
        var result = await scenario.ExecuteAsync(input, cancellationToken);
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.ResponseAsync(result, 201, transport);
    }
}
