using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Options;

namespace SocialTelemetry.Application.Features.GeneralChats.Create;

public sealed class Scenario(IGeneralChatPersistence persistence, LocalProfileOperation operation, AnalysisOptions limits)
{
    public async Task<ChatInfo> ExecuteAsync(string? title, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken, userMutation: true);
        var normalized = ChatTitle.Normalize(title, limits);
        var now = DateTimeOffset.UtcNow;
        var chat = new ChatInfo(Guid.NewGuid(), normalized, now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)));
        await persistence.CreateAsync(owner, chat, admission.CancellationToken);
        return chat;
    }
}
