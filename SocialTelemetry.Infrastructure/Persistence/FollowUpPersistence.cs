using System.Data;
using Microsoft.EntityFrameworkCore;
using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class FollowUpPersistence(AppDbContext database) : IFollowUpPersistence
{
    internal static IOrderedQueryable<AnalysisConversationMessage> NewestOwned(AppDbContext database,
        Guid owner, Guid interactionId, Guid? excludeQuestion = null) =>
        database.AnalysisConversationMessages.AsNoTracking()
            .Where(row => row.Id != excludeQuestion && row.Chat.InteractionId == interactionId && row.Chat.Interaction!.UserProfileId == owner &&
                (row.InteractionAnalysisId == null || row.InteractionAnalysis!.InteractionId == interactionId))
            .OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id);

    public async Task<IReadOnlyList<Message>> ReadNewestAsync(Guid owner, Guid interactionId, int offset, int take,
        int characterLimit, CancellationToken cancellationToken, Guid? excludeQuestion = null)
    {
        var page = NewestOwned(database, owner, interactionId, excludeQuestion).Skip(offset).Take(take);
        if (await page.AnyAsync(row => row.Content.Length > characterLimit, cancellationToken))
            throw new AiProviderException(AiFailure.EvidenceLimitExceeded);
        var rows = await page.Select(row => new Message(row.Id, interactionId, row.InteractionAnalysisId, row.Role, row.Content,
            row.CreatedAt, row.Provider, row.Model, row.ReplyToMessageId,
            row.Role == "user" && row.SelectedAttachmentIdsJson != null &&
                !database.AnalysisConversationMessages.Any(answer => answer.ReplyToMessageId == row.Id && answer.ChatId == row.ChatId),
            row.LastFailureCode, row.InputTokens, row.OutputTokens)).ToListAsync(cancellationToken);
        if (rows.Count == 0 && !await database.Interactions.AsNoTracking()
                .AnyAsync(row => row.Id == interactionId && row.UserProfileId == owner, cancellationToken))
            throw new NotFoundException();
        return rows;
    }

    public async Task<SavedQuestion> PrepareAsync(Guid owner, Guid interactionId, Guid messageId, QuestionInput? input,
        Func<CancellationToken, Task> validateEvidence, CancellationToken cancellationToken)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.LockAnalysisContextAsync(owner, cancellationToken);
        var chatId = await database.Chats.Where(chat => chat.InteractionId == interactionId && chat.Interaction!.UserProfileId == owner)
            .Select(chat => (Guid?)chat.Id).SingleOrDefaultAsync(cancellationToken) ?? throw new NotFoundException();

        var existing = await FindAsync(owner, interactionId, messageId, cancellationToken);
        if (existing is not null)
        {
            if (input is not null && (input.Content != existing.Question.Content || input.Selection != existing.Selection))
                throw new ConflictException();
            await transaction.CommitAsync(cancellationToken);
            return existing;
        }
        if (input is null) throw new NotFoundException();
        await validateEvidence(cancellationToken);
        var analysis = await database.InteractionAnalyses.Where(row => row.InteractionId == interactionId)
            .OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Select(row => (Guid?)row.Id).FirstOrDefaultAsync(cancellationToken);
        var previous = await database.AnalysisConversationMessages.Where(row => row.ChatId == chatId)
            .OrderByDescending(row => row.CreatedAt).Select(row => (DateTimeOffset?)row.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var time = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        if (previous >= time) time = previous.Value.AddMicroseconds(1);
        var question = new Message(messageId, interactionId, analysis, "user", input.Content, time, null, null, CanRetry: true);
        var entity = ToEntity(question, chatId);
        entity.SelectedAttachmentIdsJson = input.Selection;
        RequireCleanContext();
        database.Add(entity);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new SavedQuestion(chatId, question, input.Selection, null);
        }
        catch (DbUpdateException error) when (error.InnerException is
            Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_AnalysisConversationMessages" }
            or Microsoft.Data.Sqlite.SqliteException { SqliteExtendedErrorCode: 1555 })
        {
            throw new NotFoundException();
        }
        finally { database.Entry(entity).State = EntityState.Detached; }
    }

    private async Task<SavedQuestion?> FindAsync(Guid owner, Guid interactionId, Guid id, CancellationToken token)
    {
        var messages = database.AnalysisConversationMessages.AsNoTracking()
            .Where(row => row.Chat.InteractionId == interactionId && row.Chat.Interaction!.UserProfileId == owner &&
                (row.InteractionAnalysisId == null || row.InteractionAnalysis!.InteractionId == interactionId));
        var question = await messages.SingleOrDefaultAsync(row => row.Id == id, token);
        if (question is null) return null;
        if (question.Role != "user" || question.ReplyToMessageId != null || question.SelectedAttachmentIdsJson is null)
            throw new NotFoundException();
        var reply = await messages.SingleOrDefaultAsync(row => row.ReplyToMessageId == id && row.Role == "assistant", token);
        return new SavedQuestion(question.ChatId, ToMessage(question, interactionId) with { CanRetry = reply is null }, question.SelectedAttachmentIdsJson,
            reply is null ? null : ToMessage(reply, interactionId));
    }

    private static Message ToMessage(AnalysisConversationMessage row, Guid interactionId) =>
        new(row.Id, interactionId, row.InteractionAnalysisId, row.Role, row.Content, row.CreatedAt, row.Provider,
            row.Model, row.ReplyToMessageId, LastFailureCode: row.LastFailureCode,
            InputTokens: row.InputTokens, OutputTokens: row.OutputTokens);

    public async Task RecordFailureAsync(Guid owner, Message question, AiFailure failure, CancellationToken cancellationToken)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.LockAnalysisContextAsync(owner, cancellationToken);
        var code = failure.ToString();
        await database.AnalysisConversationMessages.Where(row => row.Id == question.Id &&
                row.Chat.InteractionId == question.InteractionId && row.Chat.Interaction!.UserProfileId == owner &&
                row.Role == "user" && row.SelectedAttachmentIdsJson != null &&
                !database.AnalysisConversationMessages.Any(reply => reply.ReplyToMessageId == row.Id))
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.LastFailureCode, code), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<ConversationContext> SnapshotAsync(Func<CancellationToken, Task<ConversationContext>> build,
        CancellationToken cancellationToken)
    {
        RequireCleanContext();
        await using var snapshot = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var context = await build(cancellationToken);
        RequireCleanContext();
        await snapshot.CommitAsync(cancellationToken);
        return context;
    }

    public async Task<Delivery> AppendAsync(Guid owner, SavedQuestion question, Message reply, Func<CancellationToken, Task> verifyContext,
        Func<CancellationToken, Task<IAiExecutionLease>> acquireLease, CancellationToken cancellationToken)
    {
        RequireCleanContext();
        try
        {
            await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
            await database.LockAnalysisContextAsync(owner, cancellationToken);
            var current = await FindAsync(owner, question.Question.InteractionId, question.Question.Id, cancellationToken)
                ?? throw new NotFoundException();
            if (current.ChatId != question.ChatId || current.Selection != question.Selection || current.Question.Content != question.Question.Content)
                throw new AiProviderException(AiFailure.StaleContext);
            if (current.Reply is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new Delivery(new Turn(current.Question, current.Reply), true);
            }
            if (current.Question.AnalysisId != question.Question.AnalysisId ||
                current.Question.CreatedAt != question.Question.CreatedAt || reply.ReplyToMessageId != current.Question.Id ||
                reply.InteractionId != current.Question.InteractionId || reply.Role != "assistant")
                throw new AiProviderException(AiFailure.StaleContext);
            await verifyContext(cancellationToken);
            using var lease = await acquireLease(cancellationToken);
            RequireCleanContext();
            var entity = ToEntity(reply, current.ChatId);
            try
            {
                if (current.Question.LastFailureCode != null)
                    await database.AnalysisConversationMessages.Where(row => row.Id == current.Question.Id)
                        .ExecuteUpdateAsync(update => update.SetProperty(row => row.LastFailureCode, (string?)null), cancellationToken);
                database.Add(entity);
                await database.SaveChangesAsync(cancellationToken);
                await lease.ValidateAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new Delivery(new Turn(current.Question with { CanRetry = false, LastFailureCode = null }, reply), false);
            }
            finally { database.Entry(entity).State = EntityState.Detached; }
        }
        catch (Exception exception) when (AnalysisPersistence.IsConcurrentSourceChange(exception))
        {
            throw new AiProviderException(AiFailure.StaleContext);
        }
    }

    private void RequireCleanContext()
    {
        if (!database.ChangeTracker.AutoDetectChangesEnabled || database.ChangeTracker.HasChanges())
            throw new ConflictException();
    }

    private static AnalysisConversationMessage ToEntity(Message message, Guid chatId) => new()
    {
        Id = message.Id, ChatId = chatId, InteractionAnalysisId = message.AnalysisId, Role = message.Role,
        Content = message.Content, CreatedAt = message.CreatedAt, ReplyToMessageId = message.ReplyToMessageId,
        Provider = message.Provider, Model = message.Model, InputTokens = message.InputTokens, OutputTokens = message.OutputTokens
    };
}
