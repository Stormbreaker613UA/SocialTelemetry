using SocialTelemetry.Domain.People;
using SocialTelemetry.Domain.Users;

namespace SocialTelemetry.Domain.Interactions;

public sealed class Chat
{
    public Guid Id { get; set; }
    public Guid? InteractionId { get; set; }
    public Guid? PersonId { get; set; }
    public Guid? UserProfileId { get; set; }
    public string? Title { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Interaction? Interaction { get; set; }
    public Person? Person { get; set; }
    public UserProfile? UserProfile { get; set; }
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
