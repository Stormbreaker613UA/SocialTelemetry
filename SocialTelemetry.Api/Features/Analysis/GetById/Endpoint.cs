using FastEndpoints;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Features.Analysis.GetById;

namespace SocialTelemetry.Api.Features.Analysis.GetById;

public sealed class Request
{
    public Guid AnalysisId { get; init; }
}

public sealed record Response(Guid Id, Guid InteractionId, string Summary, InteractionAnalysisResult? Result,
    string? Provider, string? Model, string? SchemaVersion, string? PromptVersion,
    DateTimeOffset CreatedAt, bool HasNewerEvidence);

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/analyses/{analysisId}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var detail = await scenario.ExecuteAsync(request.AnalysisId, cancellationToken);
        var row = detail.Metadata;
        await Send.OkAsync(new Response(row.Id, row.InteractionId, row.Summary, detail.Analysis,
            row.Provider, row.Model, row.SchemaVersion, row.PromptVersion, row.CreatedAt, row.HasNewerEvidence),
            cancellationToken);
    }
}
