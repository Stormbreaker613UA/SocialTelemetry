using FastEndpoints;
using SocialTelemetry.Application.Features.Analysis;
using SocialTelemetry.Application.Features.Analysis.GetForInteraction;

namespace SocialTelemetry.Api.Features.Analysis.GetForInteraction;

public sealed class Request
{
    public Guid InteractionId { get; init; }
    public int Offset { get; init; }
}

public sealed record Response(IReadOnlyList<AnalysisSummary> Analyses, bool HasMore);

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/interactions/{interactionId}/analyses");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var page = await scenario.ExecuteAsync(request.InteractionId, request.Offset, cancellationToken);
        await Send.OkAsync(new Response(page.Analyses, page.HasMore), cancellationToken);
    }
}
