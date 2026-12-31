using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Options;

namespace SocialTelemetry.Application.Features.GeneralChats.Rename;

public sealed class Scenario(IGeneralChatPersistence persistence, LocalProfileOperation operation, AnalysisOptions limits)
{
    public async Task<ChatInfo> ExecuteAsync(Guid chatId, string? title, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken, userMutation: true);
        var normalized = ChatTitle.Normalize(title, limits);
        return await persistence.RenameAsync(owner, chatId, normalized, admission.CancellationToken);
    }
}
