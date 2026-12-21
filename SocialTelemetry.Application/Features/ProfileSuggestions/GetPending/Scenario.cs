using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Options;

namespace SocialTelemetry.Application.Features.ProfileSuggestions.GetPending;

public sealed record Result(IReadOnlyList<PendingSuggestion> Suggestions, bool HasMore);

public sealed class Scenario(ISuggestionPersistence persistence, AnalysisOptions options, LocalProfileOperation operation)
{
    public async Task<Result> ExecuteAsync(Guid analysisId, int offset, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken);
        if (offset < 0) throw new InvalidInputException();

        var size = options.HistoryPageSize;
        var rows = await persistence.ListPendingAsync(owner, analysisId, offset, size + 1, admission.CancellationToken);
        return new Result(rows.Take(size).ToArray(), rows.Count > size);
    }
}
