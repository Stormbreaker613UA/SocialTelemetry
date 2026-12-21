using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.AnalyzeInteraction;

namespace SocialTelemetry.Application.Features.Analysis.GetById;

public sealed record Result(AnalysisSummary Metadata, InteractionAnalysisResult? Analysis);

public sealed class Scenario(IAnalysisHistoryQuery query, LocalProfileOperation operation)
{
    public async Task<Result> ExecuteAsync(Guid analysisId, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken);
        var stored = await query.FindAsync(owner, analysisId, admission.CancellationToken)
            ?? throw new NotFoundException();
        return new Result(stored.Summary, AnalysisContract.ReadStoredResult(stored.Summary.SchemaVersion, stored.ResultJson));
    }
}
