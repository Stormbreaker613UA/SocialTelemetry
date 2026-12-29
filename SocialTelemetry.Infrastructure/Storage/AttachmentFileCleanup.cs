using SocialTelemetry.Application.Contracts.Storage;
using Microsoft.EntityFrameworkCore;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Infrastructure.Persistence;

namespace SocialTelemetry.Infrastructure.Storage;

public static class AttachmentFileCleanup
{
    public static async Task<bool> DeleteUnreferencedAsync(AppDbContext database, IAttachmentStorage storage,
        IEnumerable<string> keys, ILogger logger)
    {
        var complete = true;
        foreach (var key in keys)
        {
            try
            {
                if (await IsReferencedAsync(database, key, CancellationToken.None)) continue;
                await storage.DeleteAsync(key, CancellationToken.None);
                await storage.DeleteStagedAsync(key, CancellationToken.None);
            }
            catch (Exception exception)
            {
                complete = false;
                logger.LogWarning("Attachment cleanup deferred ({ExceptionType})", exception.GetType().Name);
            }
        }
        return complete;
    }

    public static async Task DeleteForMarkedAttachmentsAsync(AppDbContext database, IAttachmentStorage storage,
        string key, CancellationToken cancellationToken)
    {
        var normalizedKey = key.ToLowerInvariant();
        // Preserve a shared file while any usable or pending attachment still owns it.
        if (await database.InteractionAttachments.AsNoTracking().AnyAsync(attachment =>
            attachment.StorageKey != null && attachment.StorageKey.ToLower() == normalizedKey &&
            attachment.Status != AttachmentStatus.Deleting, cancellationToken)) return;

        await storage.DeleteAsync(key, cancellationToken);
        await storage.DeleteStagedAsync(key, cancellationToken);
    }

    public static Task<bool> IsReferencedAsync(AppDbContext database, string key, CancellationToken cancellationToken)
    {
        var normalizedKey = key.ToLowerInvariant();
        return database.InteractionAttachments.AsNoTracking().AnyAsync(attachment =>
            attachment.StorageKey != null && attachment.StorageKey.ToLower() == normalizedKey, cancellationToken);
    }
}
