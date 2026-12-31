using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;

namespace SocialTelemetry.Application.Features.GeneralChats.Get;

public sealed class Scenario(IGeneralChatPersistence persistence, LocalProfileOperation operation)
{
    public async Task<ChatInfo> ExecuteAsync(Guid chatId, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken);
        return await persistence.FindAsync(owner, chatId, admission.CancellationToken) ?? throw new NotFoundException();
    }
}
