using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Contracts.Storage;
using SocialTelemetry.Application.Contracts.Transcription;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Application.Features.Interactions.AddAttachment;

public sealed class Scenario(IAttachmentPersistence persistence, LocalProfileOperation operation,
    IAttachmentStorage storage, UploadOptions options, AnalysisOptions analysis)
{
    public Task<InteractionAttachment> ExecuteAsync(Input request, CancellationToken cancellationToken) =>
        UploadAsync(ChatTarget.Situation(request.InteractionId), request.Type, request.TextContent, request.File, cancellationToken);

    public Task<InteractionAttachment> UploadAdvisorFileAsync(ChatTarget target, AttachmentType type, UploadFile? file,
        CancellationToken cancellationToken)
    {
        if (target.Kind is not (ChatKind.Person or ChatKind.General)) throw new InvalidInputException();
        return UploadAsync(target, type, null, file, cancellationToken);
    }

    private async Task<InteractionAttachment> UploadAsync(ChatTarget target, AttachmentType type,
        string? textContent, UploadFile? upload, CancellationToken cancellationToken)
    {
        var ownerId = operation.RequireOwner();
        var advisor = target.Kind != ChatKind.Situation;
        using var admission = await operation.EnterAsync(cancellationToken);
        cancellationToken = admission.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operation.Lifetime);
        cancellationToken = lifetime.Token;
        if (!Enum.IsDefined(type) || advisor && type is not (AttachmentType.Image or AttachmentType.Screenshot or AttachmentType.Audio))
            throw new FeatureValidationException("Attachment type is not supported.");
        if (type == AttachmentType.Text)
        {
            if (upload is not null || string.IsNullOrWhiteSpace(textContent))
                throw new FeatureValidationException("Text attachments require TextContent and cannot include a file.");
        }
        else if (upload is null || upload.Length == 0 || textContent is not null)
            throw new FeatureValidationException("File attachments require a non-empty file and cannot include TextContent.");
        var maximum = advisor && type != AttachmentType.Audio
            ? Math.Min(options.AttachmentMaxBytes, analysis.ImageBytes) : options.AttachmentMaxBytes;
        if (upload?.Length > maximum)
            throw new FeatureValidationException("Attachment files exceed the configured upload limit.");

        var exists = advisor
            ? await persistence.AdvisorExistsAsync(ownerId, target, cancellationToken)
            : await persistence.InteractionExistsAsync(ownerId, target.Id, cancellationToken);
        if (!exists) throw new NotFoundException();
        var attachment = new InteractionAttachment
        {
            Id = Guid.NewGuid(),
            InteractionId = target.InteractionId,
            Type = type,
            Status = type == AttachmentType.Text ? AttachmentStatus.Ready : AttachmentStatus.Pending,
            TextContent = type == AttachmentType.Text ? textContent?.Trim() : null,
            CreatedAt = DateTimeOffset.UtcNow
        };
        if (upload is { } file)
        {
            await using var content = file.OpenRead();
            using var buffer = await ReadBoundedAsync(content, maximum, cancellationToken);
            if (advisor)
            {
                var mime = file.MimeType?.Split(';', 2)[0].Trim().ToLowerInvariant();
                var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
                if (type == AttachmentType.Audio)
                {
                    if (mime is null || !AudioSignature.Matches(bytes, mime))
                        throw new FeatureValidationException("Expected supported audio with matching content type.");
                }
                else if (!ImageSignature.Matches(bytes, file.MimeType?.ToLowerInvariant()))
                    throw new FeatureValidationException("Expected a PNG, JPEG or WebP image with matching content type.");
            }
            attachment.StorageKey = await storage.SaveAsync(buffer, file.FileName, file.MimeType, cancellationToken);
            attachment.MimeType = file.MimeType;
        }
        try
        {
            // A Pending file row is not a completed user mutation. Only the Ready commit
            // extends activity; failed completion/cleanup must not keep access alive.
            if (attachment.Status == AttachmentStatus.Ready)
            {
                using var successfulMutation = await operation.EnterAsync(cancellationToken, userMutation: true);
                await persistence.AddPendingAttachmentAsync(attachment, successfulMutation.CancellationToken);
            }
            else if (advisor)
                await persistence.AddPendingAdvisorFileAsync(ownerId, target, attachment, cancellationToken);
            else await persistence.AddPendingAttachmentAsync(attachment, cancellationToken);
            if (attachment.StorageKey is not null)
            {
                if (!await storage.CompleteUploadAsync(attachment.StorageKey, cancellationToken))
                    throw new IOException("The staged attachment file is missing.");
                attachment.Status = AttachmentStatus.Ready;
                using var successfulMutation = await operation.EnterAsync(cancellationToken, userMutation: true);
                await persistence.CompletePendingAttachmentAsync(ownerId, attachment, successfulMutation.CancellationToken);
            }
        }
        catch
        {
            await persistence.CleanupFailedUploadAsync(ownerId, attachment);
            throw;
        }
        return attachment;
    }

    private static async Task<MemoryStream> ReadBoundedAsync(Stream content, int maximum, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        try
        {
            var chunk = new byte[81920];
            int count;
            while ((count = await content.ReadAsync(chunk.AsMemory(), cancellationToken)) > 0)
            {
                if (buffer.Length + count > maximum)
                    throw new FeatureValidationException("Attachment files exceed the configured upload limit.");
                await buffer.WriteAsync(chunk.AsMemory(0, count), cancellationToken);
            }
            if (buffer.Length == 0)
                throw new FeatureValidationException("File attachments require a non-empty file and cannot include TextContent.");
            buffer.Position = 0;
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }
}
