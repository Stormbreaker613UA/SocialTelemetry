using Microsoft.EntityFrameworkCore;
using SocialTelemetry.Application.Contracts.Storage;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Features.Interactions;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Infrastructure.Storage;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class AttachmentPersistence(
    AppDbContext database, IAttachmentStorage attachmentStorage, ILoggerFactory loggerFactory) : IAttachmentPersistence
{
    // Retain the existing technical event category across the physical relocation.
    private readonly ILogger logger = loggerFactory.CreateLogger("SocialTelemetry.Api.Features.Interactions.AddAttachment.Endpoint");

    internal static IQueryable<InteractionAttachment> AdvisorFiles(AppDbContext database, Guid owner, ChatTarget target)
    {
        if (target.Kind is not (ChatKind.Person or ChatKind.General)) throw new NotFoundException();
        var chats = FollowUpPersistence.OwnedChats(database, owner, target);
        return database.InteractionAttachments.Where(file => chats.Any(chat => chat.Id == file.ChatId));
    }

    public Task<bool> AdvisorExistsAsync(Guid ownerId, ChatTarget target, CancellationToken cancellationToken) =>
        target.Kind switch
        {
            ChatKind.Person => database.People.AnyAsync(person => person.Id == target.Id && person.UserProfileId == ownerId, cancellationToken),
            ChatKind.General => FollowUpPersistence.OwnedChats(database, ownerId, target).AnyAsync(cancellationToken),
            _ => throw new NotFoundException()
        };

    public async Task AddPendingAdvisorFileAsync(Guid ownerId, ChatTarget target, InteractionAttachment attachment,
        CancellationToken cancellationToken)
    {
        if (!database.ChangeTracker.AutoDetectChangesEnabled) throw new ConflictException();
        database.RequireCleanLifecycleScope();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.LockAnalysisContextAsync(ownerId, cancellationToken);
        if (target.Kind is not (ChatKind.Person or ChatKind.General)) throw new NotFoundException();
        var chatId = await FollowUpPersistence.OwnedChats(database, ownerId, target)
            .Select(chat => (Guid?)chat.Id).SingleOrDefaultAsync(cancellationToken);
        // Only a contact can start a chat with its first file.
        if (chatId is null && (!target.IsPerson || !await AdvisorExistsAsync(ownerId, target, cancellationToken)))
            throw new NotFoundException();
        database.RequireCleanLifecycleScope();
        var created = chatId.HasValue ? null : new Chat { Id = Guid.NewGuid(), PersonId = target.Id };
        attachment.ChatId = chatId ?? created!.Id;
        if (created is not null) database.Add(created);
        database.InteractionAttachments.Add(attachment);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            database.Entry(attachment).State = EntityState.Detached;
            if (created is not null) database.Entry(created).State = EntityState.Detached;
            throw;
        }
    }

    public Task<bool> InteractionExistsAsync(Guid ownerId, Guid interactionId, CancellationToken cancellationToken) =>
        database.Interactions.AsNoTracking().AnyAsync(interaction =>
            interaction.UserProfileId == ownerId && interaction.Id == interactionId, cancellationToken);

    public Task<InteractionAttachment?> FindAttachmentAsync(Guid ownerId, Guid interactionId, Guid attachmentId, bool readOnly, CancellationToken cancellationToken)
    {
        var attachments = readOnly ? database.InteractionAttachments.AsNoTracking() : database.InteractionAttachments;
        return attachments.SingleOrDefaultAsync(attachment => attachment.Interaction!.UserProfileId == ownerId &&
            attachment.InteractionId == interactionId && attachment.Id == attachmentId, cancellationToken);
    }

    public async Task AddPendingAttachmentAsync(InteractionAttachment attachment, CancellationToken cancellationToken)
    {
        database.InteractionAttachments.Add(attachment);
        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task CompletePendingAttachmentAsync(Guid ownerId, InteractionAttachment attachment, CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await LockUploadAsync(ownerId, attachment, cancellationToken);
        var status = await OwnedUpload(ownerId, attachment).AsNoTracking()
            .Select(existing => (AttachmentStatus?)existing.Status).SingleOrDefaultAsync(cancellationToken);
        if (status is not (AttachmentStatus.Pending or AttachmentStatus.Ready))
            throw new SocialTelemetry.Application.Exceptions.ConflictException();

        // This completion may reconcile its status only, never flush or discard caller work.
        var tracked = database.Entry(attachment);
        if (tracked.State is not (EntityState.Unchanged or EntityState.Modified) ||
            database.ChangeTracker.Entries().Any(entry =>
                entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted &&
                (!ReferenceEquals(entry.Entity, attachment) || entry.Properties.Any(property =>
                    property.IsModified && property.Metadata.Name != nameof(InteractionAttachment.Status)))))
            throw new SocialTelemetry.Application.Exceptions.ConflictException();

        // Recovery can already have committed Ready for this exact upload. Refresh only
        // its concurrency token under protection; Deleting/missing/reparented rows fail above.
        tracked.Property(existing => existing.Status).OriginalValue = status.Value;
        attachment.Status = AttachmentStatus.Ready;
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SaveAttachmentStatusAsync(InteractionAttachment attachment, CancellationToken cancellationToken) =>
        await database.SaveChangesAsync(cancellationToken);

    public Task DeleteMarkedFileAsync(string key, CancellationToken cancellationToken) =>
        AttachmentFileCleanup.DeleteForMarkedAttachmentsAsync(database, attachmentStorage, key, cancellationToken);

    public async Task DeleteAttachmentAsync(InteractionAttachment attachment, CancellationToken cancellationToken)
    {
        database.InteractionAttachments.Remove(attachment);
        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task CleanupFailedUploadAsync(Guid ownerId, InteractionAttachment attachment)
    {
        if (attachment.StorageKey is null)
        {
            return;
        }

        // Persist cleanup intent when possible; cancellation must not prevent recovery.
        try
        {
            await using var transaction = await database.Database.BeginTransactionAsync(CancellationToken.None);
            await LockUploadAsync(ownerId, attachment, CancellationToken.None);
            var unfinished = OwnedUpload(ownerId, attachment)
                .Where(existing => existing.Status == AttachmentStatus.Pending || existing.Status == AttachmentStatus.Deleting);
            if (await database.InteractionAttachments.AnyAsync(existing => existing.Id == attachment.Id, CancellationToken.None) &&
                !await unfinished.AnyAsync(CancellationToken.None)) return;
            await unfinished
                .ExecuteUpdateAsync(update => update.SetProperty(existingAttachment => existingAttachment.Status, AttachmentStatus.Deleting),
                    CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception cleanupException)
        {
            logger.LogWarning("Could not persist cleanup intent for Attachment {AttachmentId} ({ExceptionType})",
                attachment.Id, cleanupException.GetType().Name);
        }

        try
        {
            await using var transaction = await database.Database.BeginTransactionAsync(CancellationToken.None);
            await LockUploadAsync(ownerId, attachment, CancellationToken.None);
            var deleting = OwnedUpload(ownerId, attachment).Where(existing => existing.Status == AttachmentStatus.Deleting);
            if (await database.InteractionAttachments.AnyAsync(existing => existing.Id == attachment.Id, CancellationToken.None) &&
                !await deleting.AnyAsync(CancellationToken.None)) return;
            await AttachmentFileCleanup.DeleteForMarkedAttachmentsAsync(
                database, attachmentStorage, attachment.StorageKey, CancellationToken.None);
            await deleting.ExecuteDeleteAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception cleanupException)
        {
            logger.LogWarning("Cleanup incomplete for Attachment {AttachmentId} ({ExceptionType}); startup recovery will retry",
                attachment.Id, cleanupException.GetType().Name);
        }
    }

    private Task LockUploadAsync(Guid ownerId, InteractionAttachment attachment, CancellationToken token) =>
        attachment.InteractionId is Guid interactionId
            ? database.LockAttachmentAnalysisContextAsync(attachment.Id, interactionId, token)
            : database.LockAnalysisContextAsync(ownerId, token);

    private IQueryable<InteractionAttachment> OwnedUpload(Guid ownerId, InteractionAttachment attachment) =>
        database.InteractionAttachments.Where(existing => existing.Id == attachment.Id &&
                                                          existing.InteractionId == attachment.InteractionId &&
                                                          existing.ChatId == attachment.ChatId &&
                                                          (existing.Interaction!.UserProfileId == ownerId ||
                                                           existing.Chat!.Person!.UserProfileId == ownerId ||
                                                           existing.Chat!.UserProfileId == ownerId) &&
                                                          existing.StorageKey == attachment.StorageKey &&
                                                          existing.Type == attachment.Type &&
                                                          existing.MimeType == attachment.MimeType);
}
