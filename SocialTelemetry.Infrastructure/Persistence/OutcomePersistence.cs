using Microsoft.EntityFrameworkCore;
using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Interactions.Outcome;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class OutcomePersistence(AppDbContext database) : IOutcomePersistence
{
    public async Task<PriorHypothesis?> LatestAsync(Guid owner, Guid interactionId, int characterLimit, CancellationToken cancellationToken)
    {
        var latest = await database.InteractionAnalyses.AsNoTracking()
            .Where(row => row.InteractionId == interactionId && row.Interaction.UserProfileId == owner)
            .OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Select(row => new { row.Id, Summary = row.Summary.Length <= characterLimit ? row.Summary : null })
            .FirstOrDefaultAsync(cancellationToken);
        if (latest is null) return null;
        return new PriorHypothesis(latest.Id, latest.Summary ?? throw new AiProviderException(AiFailure.EvidenceLimitExceeded));
    }

    public async Task ValidateDraftAsync(Guid owner, Func<CancellationToken, Task> verifyContext,
        Func<CancellationToken, Task<IAiExecutionLease>> acquireLease, CancellationToken cancellationToken)
    {
        database.RequireCleanLifecycleScope();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.LockAnalysisContextAsync(owner, cancellationToken);
        await verifyContext(cancellationToken);
        using var lease = await acquireLease(cancellationToken);
        await lease.ValidateAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<ApprovedOutcome> SaveAsync(Guid owner, Guid interactionId, Func<Interaction, ApprovedOutcome> approve,
        CancellationToken cancellationToken)
    {
        if (!database.ChangeTracker.AutoDetectChangesEnabled) throw new ConflictException();
        database.RequireCleanLifecycleScope();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.LockAnalysisContextAsync(owner, cancellationToken);
        var interaction = await database.Interactions.SingleOrDefaultAsync(row =>
            row.Id == interactionId && row.UserProfileId == owner, cancellationToken) ?? throw new NotFoundException();
        var entry = database.Entry(interaction);
        // Read the durable version without overwriting edits made while waiting for protection.
        var durable = await entry.GetDatabaseValuesAsync(cancellationToken);
        if (durable is null || durable.GetValue<Guid>(nameof(Interaction.UserProfileId)) != owner)
            throw new NotFoundException();
        if (!database.ChangeTracker.AutoDetectChangesEnabled) throw new ConflictException();
        database.RequireCleanLifecycleScope();
        entry.CurrentValues.SetValues(durable);
        entry.OriginalValues.SetValues(durable);
        entry.State = EntityState.Unchanged;
        ApprovedOutcome result;
        try
        {
            result = approve(interaction);
            await database.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            entry.CurrentValues.SetValues(entry.OriginalValues);
            entry.State = EntityState.Unchanged;
            throw;
        }
        database.ChangeTracker.AcceptAllChanges();
        return result;
    }
}
