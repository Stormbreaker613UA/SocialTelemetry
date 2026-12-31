using SocialTelemetry.Application.Contracts.Profiles;

namespace SocialTelemetry.Application.Features.GeneralChats.Delete;

public sealed class Scenario(IGeneralChatPersistence persistence, LocalProfileOperation operation)
{
    public async Task ExecuteAsync(Guid chatId, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken, userMutation: true);
        await persistence.DeleteAsync(owner, chatId, admission.CancellationToken);
    }
}
