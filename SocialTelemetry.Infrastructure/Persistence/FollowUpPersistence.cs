using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class FollowUpPersistence(AppDbContext database) : IFollowUpPersistence
{
    internal static IQueryable<Chat> OwnedChats(AppDbContext db, Guid owner, ChatTarget target) =>
        target.Kind switch
        {
            ChatKind.General => db.Chats.Where(chat => chat.Id == target.Id && chat.UserProfileId == owner),
            ChatKind.Person => db.Chats.Where(chat => chat.PersonId == target.Id && chat.Person!.UserProfileId == owner),
            ChatKind.Situation => db.Chats.Where(chat => chat.InteractionId == target.Id && chat.Interaction!.UserProfileId == owner),
            _ => throw new NotFoundException()
        };

    internal static IOrderedQueryable<AnalysisConversationMessage> NewestOwned(AppDbContext database,
        Guid owner, ChatTarget target, Guid? excludeQuestion = null)
    {
        var chats = OwnedChats(database, owner, target);
        return database.AnalysisConversationMessages.AsNoTracking()
            .Where(row => row.Id != excludeQuestion && chats.Any(chat => chat.Id == row.ChatId) &&
                (row.InteractionAnalysisId == null || row.InteractionAnalysis!.InteractionId == target.InteractionId))
            .OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id);
    }

    private Task<bool> ExistsAsync(Guid owner, ChatTarget target, CancellationToken token) =>
        target.Kind switch
        {
            ChatKind.Person => database.People.AnyAsync(row => row.Id == target.Id && row.UserProfileId == owner, token),
            ChatKind.Situation => database.Interactions.AnyAsync(row => row.Id == target.Id && row.UserProfileId == owner, token),
            _ => OwnedChats(database, owner, target).AnyAsync(token)
        };

    public async Task<IReadOnlyList<Message>> ReadNewestAsync(Guid owner, ChatTarget target, int offset, int take,
        int characterLimit, CancellationToken cancellationToken, Guid? excludeQuestion = null)
    {
        var page = NewestOwned(database, owner, target, excludeQuestion).Skip(offset).Take(take);
        if (await page.AnyAsync(row => row.Content.Length > characterLimit, cancellationToken))
            throw new AiProviderException(AiFailure.EvidenceLimitExceeded);
        var rows = await page.Select(row => new Message(row.Id, target.InteractionId, row.InteractionAnalysisId, row.Role, row.Content,
            row.CreatedAt, row.Provider, row.Model, row.ReplyToMessageId,
            row.Role == "user" && (row.SelectedAttachmentIdsJson != null || row.ReferencedInteractionIdsJson != null) &&
                !database.AnalysisConversationMessages.Any(answer => answer.ReplyToMessageId == row.Id && answer.ChatId == row.ChatId),
            row.LastFailureCode, row.InputTokens, row.OutputTokens, target.PersonId, References(row.ReferencedInteractionIdsJson),
            AdvisorAttachments(target.InteractionId == null, row.SelectedAttachmentIdsJson), target.GeneralChatId,
            target.GeneralChatId != null && excludeQuestion == null && row.Role == "assistant"
                ? ReadSources(row.GeneralSourcesJson) : null))
            .ToListAsync(cancellationToken);
        if (rows.Count == 0 && !await ExistsAsync(owner, target, cancellationToken)) throw new NotFoundException();
        await ResolveAvailabilityAsync(owner, rows, cancellationToken);
        return rows;
    }

    public async Task<SavedQuestion> PrepareAsync(Guid owner, ChatTarget target, Guid messageId, QuestionInput? input,
        Func<Guid, CancellationToken, Task> validateEvidence, CancellationToken cancellationToken)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.LockAnalysisContextAsync(owner, cancellationToken);
        var chat = await OwnedChats(database, owner, target).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (chat is null && (!target.IsPerson || input is null || !await ExistsAsync(owner, target, cancellationToken)))
            throw new NotFoundException();

        var existing = await FindAsync(owner, target, messageId, cancellationToken);
        if (existing is not null)
        {
            if (input is not null && (input.Content != existing.Question.Content || input.Selection != existing.Selection ||
                target.IsPerson && !(existing.Question.AttachmentIds ?? []).SequenceEqual(References(input.PersonAttachmentIdsJson) ?? [])))
                throw new ConflictException();
            await transaction.CommitAsync(cancellationToken);
            return existing;
        }
        if (input is null) throw new NotFoundException();
        var chatId = chat?.Id ?? Guid.NewGuid();
        await validateEvidence(chatId, cancellationToken);
        var analysis = target.InteractionId is null ? null : await database.InteractionAnalyses.Where(row => row.InteractionId == target.Id)
            .OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Select(row => (Guid?)row.Id).FirstOrDefaultAsync(cancellationToken);
        var previous = await database.AnalysisConversationMessages.Where(row => row.ChatId == chatId)
            .OrderByDescending(row => row.CreatedAt).Select(row => (DateTimeOffset?)row.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var time = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        if (previous >= time) time = previous.Value.AddMicroseconds(1);
        var attachments = target.IsPerson ? input.PersonAttachmentIdsJson : input.Selection;
        var question = new Message(messageId, target.InteractionId, analysis, "user", input.Content, time, null, null, CanRetry: true,
            PersonId: target.PersonId, ReferencedInteractionIds: target.IsPerson ? References(input.Selection) : null,
            AttachmentIds: AdvisorAttachments(target.InteractionId == null, attachments), GeneralChatId: target.GeneralChatId);
        var entity = ToEntity(question, chatId);
        entity.SelectedAttachmentIdsJson = attachments;
        RequireCleanContext();
        var newChat = chat is null ? new Chat { Id = chatId, PersonId = target.Id } : null;
        if (newChat is not null) entity.Chat = newChat;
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
        finally
        {
            database.Entry(entity).State = EntityState.Detached;
            if (newChat is not null) database.Entry(newChat).State = EntityState.Detached;
        }
    }

    private async Task<SavedQuestion?> FindAsync(Guid owner, ChatTarget target, Guid id, CancellationToken token)
    {
        var messages = NewestOwned(database, owner, target);
        var question = await messages.SingleOrDefaultAsync(row => row.Id == id, token);
        if (question is null) return null;
        var selection = target.IsPerson ? question.ReferencedInteractionIdsJson : question.SelectedAttachmentIdsJson;
        if (question.Role != "user" || question.ReplyToMessageId != null || selection is null)
            throw new NotFoundException();
        var reply = await messages.SingleOrDefaultAsync(row => row.ReplyToMessageId == id && row.Role == "assistant", token);
        var answer = reply is null ? null : ToMessage(reply, target);
        if (answer?.Sources is not null) await ResolveAvailabilityAsync(owner, [answer], token);
        return new SavedQuestion(question.ChatId, ToMessage(question, target) with { CanRetry = reply is null }, selection, answer);
    }

    private static Message ToMessage(AnalysisConversationMessage row, ChatTarget target) =>
        new(row.Id, target.InteractionId, row.InteractionAnalysisId, row.Role, row.Content, row.CreatedAt, row.Provider,
            row.Model, row.ReplyToMessageId, LastFailureCode: row.LastFailureCode,
            InputTokens: row.InputTokens, OutputTokens: row.OutputTokens, PersonId: target.PersonId,
            ReferencedInteractionIds: References(row.ReferencedInteractionIdsJson),
            AttachmentIds: AdvisorAttachments(target.InteractionId == null, row.SelectedAttachmentIdsJson), GeneralChatId: target.GeneralChatId,
            Sources: target.GeneralChatId.HasValue && row.Role == "assistant" ? ReadSources(row.GeneralSourcesJson) : null);

    private static MessageSource[]? ReadSources(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<MessageSource[]>(json, JsonSerializerOptions.Web);

    private async Task ResolveAvailabilityAsync(Guid owner, IReadOnlyList<Message> messages, CancellationToken token)
    {
        var lists = messages.Select(message => message.Sources).OfType<MessageSource[]>().ToArray();
        if (lists.Length == 0) return;

        Guid[] Ids(string kind) => lists.SelectMany(list => list).Where(source => source.Kind == kind)
            .Select(source => source.Id).Distinct().ToArray();

        var people = Ids("person");
        var situations = Ids("situation");
        var entries = Ids("journalEntry");
        var available = await database.People.Where(row => people.Contains(row.Id) && row.UserProfileId == owner)
            .Select(row => new { Kind = "person", row.Id })
            .Concat(database.Interactions.Where(row => situations.Contains(row.Id) && row.UserProfileId == owner &&
                    !row.Participants.Any(member => member.Person.UserProfileId != owner))
                .Select(row => new { Kind = "situation", row.Id }))
            .Concat(database.JournalEntries.Where(row => entries.Contains(row.Id) && row.UserProfileId == owner &&
                    (row.PersonId == null || row.Person!.UserProfileId == owner))
                .Select(row => new { Kind = "journalEntry", row.Id }))
            .ToHashSetAsync(token);

        foreach (var list in lists)
        {
            for (var index = 0; index < list.Length; index++)
            {
                var source = list[index];
                list[index] = source with { Available = available.Contains(new { source.Kind, source.Id }) };
            }
        }
    }

    private static Guid[]? AdvisorAttachments(bool advisor, string? json)
    {
        // General questions without files already store an empty selection for replay.
        if (!advisor) return null;
        return References(json) is { Length: > 0 } ids ? ids : null;
    }

    private static Guid[]? References(string? json) => json is null ? null : JsonSerializer.Deserialize<Guid[]>(json);

    public async Task RecordFailureAsync(Guid owner, Message question, AiFailure failure, CancellationToken cancellationToken)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.LockAnalysisContextAsync(owner, cancellationToken);
        var code = failure.ToString();
        var chats = OwnedChats(database, owner, question.Target());
        await database.AnalysisConversationMessages.Where(row => row.Id == question.Id &&
                chats.Any(chat => chat.Id == row.ChatId) &&
                row.Role == "user" && (row.SelectedAttachmentIdsJson != null || row.ReferencedInteractionIdsJson != null) &&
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
            var current = await FindAsync(owner, question.Question.Target(), question.Question.Id, cancellationToken)
                ?? throw new NotFoundException();
            if (current.ChatId != question.ChatId || current.Selection != question.Selection || current.Question.Content != question.Question.Content ||
                !(current.Question.AttachmentIds ?? []).SequenceEqual(question.Question.AttachmentIds ?? []))
                throw new AiProviderException(AiFailure.StaleContext);
            if (current.Reply is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new Delivery(new Turn(current.Question, current.Reply), true);
            }
            if (current.Question.AnalysisId != question.Question.AnalysisId ||
                current.Question.CreatedAt != question.Question.CreatedAt || reply.ReplyToMessageId != current.Question.Id ||
                reply.Target() != current.Question.Target() || reply.Role != "assistant")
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
        ReferencedInteractionIdsJson = message.ReferencedInteractionIds is null ? null : JsonSerializer.Serialize(message.ReferencedInteractionIds),
        // Availability belongs to the current read, never to the historical snapshot.
        GeneralSourcesJson = message.Sources is null ? null : JsonSerializer.Serialize(
            message.Sources.Select(source => new { source.Kind, source.Id, source.TitleSnapshot }), JsonSerializerOptions.Web),
        Provider = message.Provider, Model = message.Model, InputTokens = message.InputTokens, OutputTokens = message.OutputTokens
    };
}
