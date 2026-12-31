using Microsoft.EntityFrameworkCore;
using SocialTelemetry.Application.Contracts.Storage;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.GeneralChats;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Infrastructure.Storage;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class GeneralChatPersistence(AppDbContext database, IAttachmentStorage storage,
    ILogger<GeneralChatPersistence> logger) : IGeneralChatPersistence
{
    private IQueryable<Chat> Owned(Guid owner) =>
        database.Chats.AsNoTracking().Where(chat => chat.UserProfileId == owner);

    public async Task<IReadOnlyList<ChatInfo>> ListAsync(Guid owner, int offset, int take, CancellationToken token) =>
        await Owned(owner).OrderByDescending(chat => chat.CreatedAt).ThenByDescending(chat => chat.Id)
            .Skip(offset).Take(take).Select(chat => new ChatInfo(chat.Id, chat.Title, chat.CreatedAt)).ToListAsync(token);

    public Task<ChatInfo?> FindAsync(Guid owner, Guid chatId, CancellationToken token) =>
        Owned(owner).Where(chat => chat.Id == chatId).Select(chat => new ChatInfo(chat.Id, chat.Title, chat.CreatedAt))
            .SingleOrDefaultAsync(token);

    public async Task CreateAsync(Guid owner, ChatInfo chat, CancellationToken token)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await database.LockAnalysisContextAsync(owner, token);
        RequireCleanContext();
        var row = new Chat { Id = chat.Id, UserProfileId = owner, Title = chat.Title, CreatedAt = chat.CreatedAt };
        database.Chats.Add(row);
        try
        {
            await database.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
        finally { database.Entry(row).State = EntityState.Detached; }
    }

    public async Task<ChatInfo> RenameAsync(Guid owner, Guid chatId, string title, CancellationToken token)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await database.LockAnalysisContextAsync(owner, token);
        var chat = await LoadCurrentAsync(owner, chatId, token);
        chat.Title = title;
        try
        {
            await database.SaveChangesAsync(acceptAllChangesOnSuccess: false, token);
            await transaction.CommitAsync(token);
        }
        catch
        {
            var entry = database.Entry(chat);
            entry.CurrentValues.SetValues(entry.OriginalValues);
            entry.State = EntityState.Unchanged;
            throw;
        }
        database.ChangeTracker.AcceptAllChanges();
        return new ChatInfo(chat.Id, title, chat.CreatedAt);
    }

    public async Task DeleteAsync(Guid owner, Guid chatId, CancellationToken token)
    {
        RequireCleanContext();
        string[] keys;
        await using (var transaction = await database.Database.BeginTransactionAsync(token))
        {
            await database.LockAnalysisContextAsync(owner, token);
            if (!await Owned(owner).AnyAsync(chat => chat.Id == chatId, token)) throw new NotFoundException();
            var files = await database.InteractionAttachments.Where(file => file.ChatId == chatId)
                .Select(file => new { file.Id, file.StorageKey }).ToArrayAsync(token);
            keys = files.Select(file => file.StorageKey).OfType<string>().Distinct().ToArray();
            RequireCleanContext();
            var fileIds = files.Select(file => file.Id).ToHashSet();
            var affected = database.ChangeTracker.Entries().Where(entry => entry.Entity switch
            {
                Chat chat => chat.Id == chatId,
                ChatSummary summary => summary.ChatId == chatId,
                AnalysisConversationMessage message => message.ChatId == chatId,
                InteractionAttachment attachment => fileIds.Contains(attachment.Id),
                AttachmentTranscript transcript => fileIds.Contains(transcript.AttachmentId),
                _ => false
            }).ToArray();

            // Leave tracked relationships intact on failure, including the optional reply link.
            await database.DeleteGeneralChatAsync(owner, chatId, token);
            await transaction.CommitAsync(token);
            foreach (var entry in affected) entry.State = EntityState.Detached;
        }
        await AttachmentFileCleanup.DeleteUnreferencedAsync(database, storage, keys, logger);
    }

    private async Task<Chat> LoadCurrentAsync(Guid owner, Guid chatId, CancellationToken token)
    {
        var durable = await Owned(owner).SingleOrDefaultAsync(chat => chat.Id == chatId, token)
            ?? throw new NotFoundException();
        RequireCleanContext();
        var tracked = database.Chats.Local.SingleOrDefault(chat => chat.Id == chatId);
        if (tracked is null) return database.Chats.Attach(durable).Entity;
        var entry = database.Entry(tracked);
        entry.CurrentValues.SetValues(durable);
        entry.OriginalValues.SetValues(durable);
        entry.State = EntityState.Unchanged;
        return tracked;
    }

    private void RequireCleanContext()
    {
        if (!database.ChangeTracker.AutoDetectChangesEnabled) throw new ConflictException();
        database.RequireCleanLifecycleScope();
    }
}
