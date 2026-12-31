using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Options;

namespace SocialTelemetry.Application.Features.JournalEntries.List;

public sealed record Page(IReadOnlyList<EntrySummary> Entries, bool HasMore);

public sealed class Scenario(IJournalEntryPersistence persistence, LocalProfileOperation operation, AnalysisOptions limits)
{
    public async Task<Page> ExecuteAsync(int offset, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken);
        if (offset < 0) throw new InvalidInputException();
        var size = limits.HistoryPageSize;
        var rows = await persistence.ListAsync(owner, offset, size + 1, admission.CancellationToken);
        return new Page(rows.Take(size).ToArray(), rows.Count > size);
    }
}
