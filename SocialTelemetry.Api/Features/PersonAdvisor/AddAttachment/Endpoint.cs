using System.Text.Json.Serialization;
using FastEndpoints;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using Microsoft.Extensions.Options;
using SocialTelemetry.Api.Common.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Interactions.AddAttachment;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Api.Features.PersonAdvisor.AddAttachment;

public sealed class Request
{
    public AttachmentType Type { get; init; }
    public IFormFile? File { get; init; }
    public string? TextContent { get; init; }
}

public sealed record Response(Guid Id, AttachmentType Type, AttachmentStatus Status,
    string? MimeType, DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PersonId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ChatId);

public sealed class Endpoint(Scenario scenario, IOptions<UploadOptions> options) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/people/{personId}/attachments", "/advisor/chats/{chatId}/attachments");
        AllowAnonymous();
        AllowFileUploads();
        MaxRequestBodySize(options.Value.AttachmentRequestBodyBytes);
    }

    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.Query.Count != 0 || request.TextContent is not null ||
            !HttpContext.Request.HasFormContentType || HttpContext.Request.Form.Files.Count != 1)
            throw new InvalidInputException();
        var file = request.File is null ? null : new UploadFile(request.File.Length, request.File.FileName,
            request.File.ContentType, request.File.OpenReadStream);
        var target = HttpContext.Request.RouteValues.ContainsKey("chatId")
            ? ChatTarget.General(Route<Guid>("chatId"))
            : ChatTarget.Person(Route<Guid>("personId"));
        InteractionAttachment attachment;
        try
        {
            attachment = await scenario.UploadAdvisorFileAsync(target, request.Type, file, cancellationToken);
        }
        catch (FeatureValidationException exception)
        {
            AddError(exception.Message);
            await Send.ErrorsAsync(400, cancellationToken);
            return;
        }
        var transport = HttpContext.Features.Get<LocalProfileRequestTransport>()?.OriginalCancellation ?? cancellationToken;
        await Send.ResponseAsync(new Response(attachment.Id, attachment.Type, attachment.Status,
            attachment.MimeType, attachment.CreatedAt, target.PersonId, target.GeneralChatId), 201, transport);
    }
}
