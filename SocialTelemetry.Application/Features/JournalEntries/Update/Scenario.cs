using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Options;

namespace SocialTelemetry.Application.Features.JournalEntries.Update;

public sealed class Scenario(IJournalEntryPersistence persistence, LocalProfileOperation operation, AnalysisOptions limits)
{
    public async Task<EntryDetails> ExecuteAsync(Guid entryId, EntryInput input, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken, userMutation: true);
        return await persistence.SaveAsync(owner, entryId, input.Normalize(limits), admission.CancellationToken);
    }
}
