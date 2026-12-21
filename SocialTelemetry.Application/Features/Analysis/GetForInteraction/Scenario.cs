using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Options;

namespace SocialTelemetry.Application.Features.Analysis.GetForInteraction;

public sealed record Result(IReadOnlyList<AnalysisSummary> Analyses, bool HasMore);

public sealed class Scenario(IAnalysisHistoryQuery query, AnalysisOptions options, LocalProfileOperation operation)
{
    public async Task<Result> ExecuteAsync(Guid interactionId, int offset, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken);
        if (offset < 0) throw new InvalidInputException();

        var pageSize = options.HistoryPageSize;
        var rows = await query.ListAsync(owner, interactionId, offset, pageSize + 1, admission.CancellationToken)
            ?? throw new NotFoundException();
        return new Result(rows.Take(pageSize).ToArray(), rows.Count > pageSize);
    }
}
