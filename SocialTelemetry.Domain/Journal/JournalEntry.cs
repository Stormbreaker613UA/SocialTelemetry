using SocialTelemetry.Domain.People;
using SocialTelemetry.Domain.Users;

namespace SocialTelemetry.Domain.Journal;

public sealed class JournalEntry
{
    public Guid Id { get; set; }
    public Guid UserProfileId { get; set; }
    public Guid? PersonId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public UserProfile UserProfile { get; set; } = null!;
    public Person? Person { get; set; }
    public ICollection<JournalSource> Sources { get; set; } = [];
}

public enum JournalSourceKind { Interaction = 1, Chat, Message, Analysis, Person }

public sealed class JournalSource
{
    public Guid JournalEntryId { get; set; }
    public JournalSourceKind Kind { get; set; }
    public Guid SourceId { get; set; }
    public string TitleSnapshot { get; set; } = string.Empty;
    public JournalEntry Entry { get; set; } = null!;
}
