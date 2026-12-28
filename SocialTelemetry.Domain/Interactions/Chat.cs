namespace SocialTelemetry.Domain.Interactions;

public sealed class Chat
{
    // A situation and its single chat share a key. Ownership stays on the situation.
    public Guid Id { get; set; }
    public Interaction Interaction { get; set; } = null!;
}

public sealed class ChatSummary
{
    public Guid ChatId { get; set; }
    public Chat Chat { get; set; } = null!;
    public Guid Version { get; set; }
    public Guid ThroughMessageId { get; set; }
    public DateTimeOffset ThroughCreatedAt { get; set; }
    public string Content { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }
}
