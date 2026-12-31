using SocialTelemetry.Application.Contracts.Profiles;

namespace SocialTelemetry.Application.Features.JournalEntries.Delete;

public sealed class Scenario(IJournalEntryPersistence persistence, LocalProfileOperation operation)
{
    public async Task ExecuteAsync(Guid entryId, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken, userMutation: true);
        await persistence.DeleteAsync(owner, entryId, admission.CancellationToken);
    }
}
