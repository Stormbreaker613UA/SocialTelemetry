using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Application.Features.Interactions.GetTranscript;

public sealed class Scenario(ITranscriptPersistence persistence, LocalProfileOperation operation)
{
    public async Task<AttachmentTranscript> ExecuteAsync(Guid interactionId, Guid attachmentId, CancellationToken cancellationToken,
        Guid? personId = null, Guid? generalChatId = null)
    {
        var ownerId = operation.RequireOwner();
        var target = ChatTarget.ForAttachment(interactionId, personId, generalChatId);
        using var admission = await operation.EnterAsync(cancellationToken);
        cancellationToken = admission.CancellationToken;
        var attachment = await persistence.LoadSourceAsync(ownerId, target, attachmentId, cancellationToken);
        if (attachment.Type != AttachmentType.Audio)
            throw new FeatureValidationException("Transcripts require an Audio attachment.");
        if (attachment.Status != AttachmentStatus.Ready) throw new ConflictException();
        return await persistence.ReadReadyTranscriptAsync(ownerId, target, attachmentId, cancellationToken)
            ?? throw new NotFoundException();
    }
}
