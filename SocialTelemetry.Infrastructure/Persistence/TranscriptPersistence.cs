using SocialTelemetry.Application.Features.Analysis.FollowUp;
using Microsoft.EntityFrameworkCore;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Interactions;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class TranscriptPersistence(AppDbContext database) : ITranscriptPersistence
{
    private IQueryable<InteractionAttachment> OwnedAttachments(Guid ownerId, ChatTarget target) =>
        target.IsPerson
            ? database.InteractionAttachments.Where(file => file.Chat!.PersonId == target.Id &&
                file.Chat.Person!.UserProfileId == ownerId)
            : database.InteractionAttachments.Where(file => target.InteractionId != null && file.InteractionId == target.InteractionId &&
                file.Interaction!.UserProfileId == ownerId);

    public async Task<TranscriptSource> LoadSourceAsync(Guid ownerId, ChatTarget target, Guid attachmentId,
        CancellationToken cancellationToken) =>
        await OwnedAttachments(ownerId, target).AsNoTracking().Where(file => file.Id == attachmentId)
            .Select(file => new TranscriptSource(ownerId, file.Type, file.Status, file.StorageKey, file.ChatId))
            .SingleOrDefaultAsync(cancellationToken) ?? throw new NotFoundException();

    public Task<AttachmentTranscript?> ReadReadyTranscriptAsync(Guid ownerId, ChatTarget target, Guid attachmentId,
        CancellationToken cancellationToken)
    {
        var files = OwnedAttachments(ownerId, target);
        return database.AttachmentTranscripts.AsNoTracking().SingleOrDefaultAsync(row =>
            row.AttachmentId == attachmentId && files.Any(file => file.Id == row.AttachmentId &&
                file.Type == AttachmentType.Audio && file.Status == AttachmentStatus.Ready), cancellationToken);
    }

    public async Task<TranscriptMutation> CommitTranscriptAsync(Guid ownerId, ChatTarget target, Guid attachmentId,
        Action<TranscriptSource> validateSource, Func<AttachmentTranscript?, TranscriptMutation> decide,
        CancellationToken cancellationToken)
    {
        RequireCleanContext();
        try
        {
            await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
            if (target.IsPerson)
                await database.LockAnalysisContextAsync(ownerId, cancellationToken);
            else
                await database.LockAttachmentAnalysisContextAsync(attachmentId, target.Id, cancellationToken);
            var source = await LoadSourceAsync(ownerId, target, attachmentId, cancellationToken);
            validateSource(source);
            var durable = await database.AttachmentTranscripts.AsNoTracking()
                .SingleOrDefaultAsync(row => row.AttachmentId == attachmentId, cancellationToken);
            // Do not overwrite edits made by the caller while waiting for protection or the read.
            RequireCleanContext();
            var transcript = ReconcileTranscript(attachmentId, durable);
            var mutation = decide(transcript);
            if (!mutation.SaveChanges)
            {
                await transaction.CommitAsync(cancellationToken);
                return mutation;
            }

            var entry = database.Entry(mutation.Transcript);
            if (transcript is null) entry.State = EntityState.Added;
            try
            {
                await database.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                if (transcript is null) entry.State = EntityState.Detached;
                else
                {
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                    entry.State = EntityState.Unchanged;
                }
                throw;
            }
            database.ChangeTracker.AcceptAllChanges();
            return mutation;
        }
        catch (DbUpdateConcurrencyException) { throw new ConflictException(); }
        catch (Exception exception) when (AnalysisPersistence.IsConcurrentSourceChange(exception)) { throw new ConflictException(); }
    }

    private void RequireCleanContext()
    {
        if (!database.ChangeTracker.AutoDetectChangesEnabled) throw new ConflictException();
        database.RequireCleanLifecycleScope();
    }

    private AttachmentTranscript? ReconcileTranscript(Guid attachmentId, AttachmentTranscript? durable)
    {
        var tracked = database.AttachmentTranscripts.Local.SingleOrDefault(row => row.AttachmentId == attachmentId);
        if (tracked is null)
        {
            if (durable is not null) database.AttachmentTranscripts.Attach(durable);
            return durable;
        }
        if (durable is null) throw new ConflictException();
        var entry = database.Entry(tracked);
        entry.CurrentValues.SetValues(durable);
        entry.OriginalValues.SetValues(durable);
        entry.State = EntityState.Unchanged;
        return tracked;
    }
}
