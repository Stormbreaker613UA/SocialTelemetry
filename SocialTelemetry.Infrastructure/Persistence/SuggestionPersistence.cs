using Microsoft.EntityFrameworkCore;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.ProfileSuggestions;
using SocialTelemetry.Domain.People;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class SuggestionPersistence(AppDbContext database) : ISuggestionPersistence
{
    private IQueryable<SuggestedProfileUpdate> Owned(Guid owner, Guid analysisId) =>
        database.SuggestedProfileUpdates.Where(row => row.InteractionAnalysisId == analysisId &&
            row.Person.UserProfileId == owner && row.InteractionAnalysis.Interaction.UserProfileId == owner);

    public async Task<IReadOnlyList<PendingSuggestion>> ListPendingAsync(Guid owner, Guid analysisId, int offset, int take,
        CancellationToken cancellationToken)
    {
        var rows = await Owned(owner, analysisId).AsNoTracking()
            .Where(row => row.Status == SuggestionStatus.Pending)
            .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).Skip(offset).Take(take)
            .Select(row => new PendingSuggestion(row.Id, row.PersonId, row.Person.DisplayName, row.Field,
                row.SuggestedValue, row.Status, row.CreatedAt, row.InteractionAnalysisId, row.InteractionAnalysis.InteractionId,
                row.InteractionAnalysis.Summary, row.InteractionAnalysis.Provider, row.InteractionAnalysis.Model,
                row.InteractionAnalysis.SchemaVersion, row.InteractionAnalysis.PromptVersion, row.InteractionAnalysis.CreatedAt))
            .ToListAsync(cancellationToken);
        if (rows.Count == 0 && !await database.InteractionAnalyses.AsNoTracking()
                .AnyAsync(row => row.Id == analysisId && row.Interaction.UserProfileId == owner, cancellationToken))
            throw new NotFoundException();
        return rows;
    }

    public async Task<ReviewedSuggestion> ReviewAsync(Guid owner, Guid analysisId, Guid suggestionId,
        Func<SuggestedProfileUpdate, Person, ReviewedSuggestion> review, CancellationToken cancellationToken)
    {
        // Both the pre-reload check and saving the review depend on detecting tracked edits.
        if (!database.ChangeTracker.AutoDetectChangesEnabled) throw new ConflictException();
        database.RequireCleanLifecycleScope();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.LockAnalysisContextAsync(owner, cancellationToken);
        var target = await Owned(owner, analysisId).Where(row => row.Id == suggestionId)
            .Select(row => new { Suggestion = row, row.Person }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException();

        // A retained scope can still track the pre-lock status or a former target value.
        var suggestion = database.Entry(target.Suggestion);
        var person = database.Entry(target.Person);
        await suggestion.ReloadAsync(cancellationToken);
        await person.ReloadAsync(cancellationToken);
        if (suggestion.State == EntityState.Detached || person.State == EntityState.Detached ||
            target.Suggestion.PersonId != target.Person.Id || target.Suggestion.InteractionAnalysisId != analysisId ||
            target.Person.UserProfileId != owner) throw new NotFoundException();

        database.RequireCleanLifecycleScope();
        ReviewedSuggestion result;
        try
        {
            result = review(target.Suggestion, target.Person);
            await database.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            // Don't leave a failed review queued for a later save in the same scope.
            suggestion.CurrentValues.SetValues(suggestion.OriginalValues);
            person.CurrentValues.SetValues(person.OriginalValues);
            suggestion.State = EntityState.Unchanged;
            person.State = EntityState.Unchanged;
            if (exception is DbUpdateConcurrencyException) throw new ConflictException();
            throw;
        }
        database.ChangeTracker.AcceptAllChanges();
        return result;
    }
}
