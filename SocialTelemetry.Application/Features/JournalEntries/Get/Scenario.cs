using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;

namespace SocialTelemetry.Application.Features.JournalEntries.Get;

public sealed class Scenario(IJournalEntryPersistence persistence, LocalProfileOperation operation)
{
    public async Task<EntryDetails> ExecuteAsync(Guid entryId, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken);
        return await persistence.FindAsync(owner, entryId, admission.CancellationToken) ?? throw new NotFoundException();
    }
}
