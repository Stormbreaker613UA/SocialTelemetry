using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Features.Analysis.FollowUp.Compact;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class ChatSummaryPersistence(AppDbContext database, IOptions<AnalysisOptions> options) : IChatSummaryPersistence
{
    private readonly AnalysisOptions limits = options.Value;

    public Task<ChatSummary?> ReadCurrentAsync(Guid owner, ChatTarget target, CancellationToken token)
    {
        var chats = FollowUpPersistence.OwnedChats(database, owner, target);
        return database.ChatSummaries.AsNoTracking().SingleOrDefaultAsync(summary =>
            chats.Any(chat => chat.Id == summary.ChatId) && summary.Content.Length <= limits.ChatSummaryCharacters &&
            database.AnalysisConversationMessages.Any(message => message.ChatId == summary.ChatId &&
                message.Id == summary.ThroughMessageId && message.CreatedAt == summary.ThroughCreatedAt), token);
    }

    public async Task<SummarySource> SnapshotAsync(Guid owner, ChatTarget target, CancellationToken token)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var source = await ReadSourceAsync(owner, target, token);
        await transaction.CommitAsync(token);
        return source;
    }

    private async Task<SummarySource> ReadSourceAsync(Guid owner, ChatTarget target, CancellationToken token)
    {
        var chatId = await FollowUpPersistence.OwnedChats(database, owner, target)
            .Select(chat => (Guid?)chat.Id).SingleOrDefaultAsync(token) ?? throw new NotFoundException();
        var previous = await ReadCurrentAsync(owner, target, token);
        var rows = database.AnalysisConversationMessages.AsNoTracking()
            .Where(row => row.ChatId == chatId);
        if (previous is not null)
            rows = rows.Where(row => row.CreatedAt > previous.ThroughCreatedAt ||
                row.CreatedAt == previous.ThroughCreatedAt && row.Id.CompareTo(previous.ThroughMessageId) > 0);
        var page = await rows.OrderBy(row => row.CreatedAt).ThenBy(row => row.Id)
            .Take(limits.HistoryPageSize + limits.ChatRecentMessages)
            .Select(row => new SourceMessage(row.Id, row.CreatedAt, row.Role,
                row.Content.Length <= limits.ContextCharacters &&
                (row.InteractionAnalysisId == null || row.InteractionAnalysis!.InteractionId == target.InteractionId) ? row.Content : null,
                row.Role == "user" && (row.SelectedAttachmentIdsJson != null || row.ReferencedInteractionIdsJson != null) &&
                !database.AnalysisConversationMessages.Any(reply => reply.ReplyToMessageId == row.Id &&
                    reply.ChatId == chatId && reply.Role == "assistant")))
            .ToListAsync(token);
        return new SummarySource(chatId, previous, page);
    }

    public async Task ReplaceAsync(Guid owner, ChatTarget target, ChatSummary summary, Func<SummarySource, bool> stillCurrent,
        Func<CancellationToken, Task<IAiExecutionLease>> acquireLease, CancellationToken token)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await database.LockAnalysisContextAsync(owner, token);
        var source = await ReadSourceAsync(owner, target, token);
        if (source.ChatId != summary.ChatId || !stillCurrent(source)) throw new AiProviderException(AiFailure.StaleContext);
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
