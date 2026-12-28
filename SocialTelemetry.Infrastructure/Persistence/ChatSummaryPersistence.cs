using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.FollowUp.Compact;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class ChatSummaryPersistence(AppDbContext database, IOptions<AnalysisOptions> options) : IChatSummaryPersistence
{
    private readonly AnalysisOptions limits = options.Value;

    public Task<ChatSummary?> ReadCurrentAsync(Guid owner, Guid chatId, CancellationToken token) =>
        database.ChatSummaries.AsNoTracking().SingleOrDefaultAsync(summary => summary.ChatId == chatId &&
            summary.Chat.Interaction.UserProfileId == owner && summary.Content.Length <= limits.ChatSummaryCharacters &&
            database.AnalysisConversationMessages.Any(message => message.InteractionId == chatId &&
                message.Id == summary.ThroughMessageId && message.CreatedAt == summary.ThroughCreatedAt), token);

    public async Task<SummarySource> SnapshotAsync(Guid owner, Guid chatId, CancellationToken token)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var source = await ReadSourceAsync(owner, chatId, token);
        await transaction.CommitAsync(token);
        return source;
    }

    private async Task<SummarySource> ReadSourceAsync(Guid owner, Guid chatId, CancellationToken token)
    {
        if (!await database.Chats.AnyAsync(chat => chat.Id == chatId && chat.Interaction.UserProfileId == owner, token))
            throw new NotFoundException();
        var previous = await ReadCurrentAsync(owner, chatId, token);
        var rows = database.AnalysisConversationMessages.AsNoTracking()
            .Where(row => row.InteractionId == chatId && row.Chat.Interaction.UserProfileId == owner);
        if (previous is not null)
            rows = rows.Where(row => row.CreatedAt > previous.ThroughCreatedAt ||
                row.CreatedAt == previous.ThroughCreatedAt && row.Id.CompareTo(previous.ThroughMessageId) > 0);
        var page = await rows.OrderBy(row => row.CreatedAt).ThenBy(row => row.Id)
            .Take(limits.HistoryPageSize + limits.ChatRecentMessages)
            .Select(row => new SourceMessage(row.Id, row.CreatedAt, row.Role,
                row.Content.Length <= limits.ContextCharacters &&
                (row.InteractionAnalysisId == null || row.InteractionAnalysis!.InteractionId == chatId) ? row.Content : null,
                row.Role == "user" && row.SelectedAttachmentIdsJson != null &&
                !database.AnalysisConversationMessages.Any(reply => reply.ReplyToMessageId == row.Id &&
                    reply.InteractionId == chatId && reply.Role == "assistant")))
            .ToListAsync(token);
        return new SummarySource(previous, page);
    }

    public async Task ReplaceAsync(Guid owner, ChatSummary summary, Func<SummarySource, bool> stillCurrent,
        Func<CancellationToken, Task<IAiExecutionLease>> acquireLease, CancellationToken token)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await database.LockAnalysisContextAsync(owner, token);
        var source = await ReadSourceAsync(owner, summary.ChatId, token);
        if (!stillCurrent(source)) throw new AiProviderException(AiFailure.StaleContext);
        using var lease = await acquireLease(token);
        RequireCleanContext();
        await database.ChatSummaries.Where(row => row.ChatId == summary.ChatId).ExecuteDeleteAsync(token);
        RequireCleanContext();

        // Stage only the replacement. A retained instance may be older than the protected snapshot.
        var retained = database.ChatSummaries.Local.FindEntry(summary.ChatId);
        var original = retained?.OriginalValues.Clone();
        if (retained is not null) retained.State = EntityState.Detached;
        var committed = false;
        try
        {
            database.ChatSummaries.Add(summary);
            await database.SaveChangesAsync(false, token);
            await lease.ValidateAsync(token);
            await transaction.CommitAsync(token);
            committed = true;
        }
        finally
        {
            database.Entry(summary).State = EntityState.Detached;
            if (retained is not null && original is not null)
            {
                retained.State = EntityState.Unchanged;
                retained.OriginalValues.SetValues(original);
                retained.DetectChanges();
                // Preserve edits made to the caller's POCO during save, including on rollback.
                if (committed && retained.State == EntityState.Unchanged)
                {
                    retained.CurrentValues.SetValues(summary);
                    retained.OriginalValues.SetValues(summary);
                    retained.State = EntityState.Unchanged;
                }
            }
        }
    }

    private void RequireCleanContext()
    {
        if (!database.ChangeTracker.AutoDetectChangesEnabled || database.ChangeTracker.HasChanges())
            throw new ConflictException();
    }
}
