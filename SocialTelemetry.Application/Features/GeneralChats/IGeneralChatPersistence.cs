namespace SocialTelemetry.Application.Features.GeneralChats;

public sealed record ChatInfo(Guid Id, string? Title, DateTimeOffset CreatedAt);

public interface IGeneralChatPersistence
{
    Task<IReadOnlyList<ChatInfo>> ListAsync(Guid owner, int offset, int take, CancellationToken token);
    Task<ChatInfo?> FindAsync(Guid owner, Guid chatId, CancellationToken token);
    Task CreateAsync(Guid owner, ChatInfo chat, CancellationToken token);
    Task<ChatInfo> RenameAsync(Guid owner, Guid chatId, string title, CancellationToken token);
    Task DeleteAsync(Guid owner, Guid chatId, CancellationToken token);
}
