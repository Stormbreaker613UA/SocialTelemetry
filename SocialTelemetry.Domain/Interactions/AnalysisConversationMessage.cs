namespace SocialTelemetry.Domain.Interactions;

public sealed class AnalysisConversationMessage
{
    public Guid Id { get; set; }
    public Guid InteractionId { get; set; }
    public Guid? InteractionAnalysisId { get; set; }
    public Guid? ReplyToMessageId { get; set; }
    public string? SelectedAttachmentIdsJson { get; set; }
    public string? LastFailureCode { get; set; }
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public Interaction Interaction { get; set; } = null!;
    public InteractionAnalysis? InteractionAnalysis { get; set; }
}
