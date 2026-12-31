using SocialTelemetry.Api.Common.Profiles;
using FastEndpoints;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Interactions.TranscribeAttachment;
using SocialTelemetry.Api.Features.AiConnection;

namespace SocialTelemetry.Api.Features.Interactions.TranscribeAttachment;

public sealed class Endpoint(Scenario scenario) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/interactions/{interactionId}/attachments/{attachmentId}/transcribe",
            "/people/{personId}/attachments/{attachmentId}/transcribe",
            "/advisor/chats/{chatId}/attachments/{attachmentId}/transcribe");
        AllowAnonymous();
        Options(route => route.WithMetadata(new RequireLocalAiRequestAttribute()));
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        Guid? personId = HttpContext.Request.RouteValues.ContainsKey("personId") ? Route<Guid>("personId") : null;
        Guid? chatId = HttpContext.Request.RouteValues.ContainsKey("chatId") ? Route<Guid>("chatId") : null;
        try
        {
            var result = await scenario.ExecuteAsync(new Input
            {
                InteractionId = request.InteractionId,
                AttachmentId = request.AttachmentId
            }, cancellationToken, personId, chatId);
            var transcript = result.Transcript;
            var response = new Response(transcript.AttachmentId, transcript.GeneratedText, transcript.CorrectedText,
                transcript.CorrectedText ?? transcript.GeneratedText ?? string.Empty, transcript.ReviewStatus, transcript.ReviewedAt,
                transcript.Version, transcript.SourceSha256, transcript.Provider, transcript.Model, transcript.TranscriptionVersion,
                transcript.CreatedAt, transcript.UpdatedAt, result.Reused);
            var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
            await Send.ResponseAsync(response, result.Created ? 201 : 200, transport);
        }
        catch (FeatureValidationException exception)
        {
            AddError(exception.Message);
            await Send.ErrorsAsync(400, cancellationToken);
        }
    }
}
