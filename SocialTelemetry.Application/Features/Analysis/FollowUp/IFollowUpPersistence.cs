using System.Text.Json.Serialization;
using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.AI.Models;

namespace SocialTelemetry.Application.Features.Analysis.FollowUp;

public enum ChatKind { Situation, Person, General }

public readonly record struct ChatTarget(Guid Id, ChatKind Kind)
{
    public bool IsPerson => Kind == ChatKind.Person;
    public Guid? InteractionId => Kind == ChatKind.Situation ? Id : null;
    public Guid? PersonId => IsPerson ? Id : null;
    public Guid? GeneralChatId => Kind == ChatKind.General ? Id : null;
    public static ChatTarget Situation(Guid id) => new(id, ChatKind.Situation);
    public static ChatTarget Person(Guid id) => new(id, ChatKind.Person);
    public static ChatTarget General(Guid id) => new(id, ChatKind.General);

    public static ChatTarget ForAttachment(Guid interactionId, Guid? personId, Guid? generalChatId)
    {
        if (generalChatId is Guid chat) return General(chat);
        return personId is Guid person ? Person(person) : Situation(interactionId);
    }
}

public sealed record MessageSource(string Kind, Guid Id, string TitleSnapshot, bool Available = false);

public sealed record Message(Guid Id, Guid? InteractionId, Guid? AnalysisId, string Role, string Content, DateTimeOffset CreatedAt,
    string? Provider, string? Model, Guid? ReplyToMessageId = null, bool CanRetry = false, string? LastFailureCode = null,
    int? InputTokens = null, int? OutputTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PersonId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid[]? ReferencedInteractionIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid[]? AttachmentIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? GeneralChatId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MessageSource[]? Sources = null)
{
    public ChatTarget Target()
    {
        if (GeneralChatId is Guid chat) return ChatTarget.General(chat);
        return PersonId is Guid person ? ChatTarget.Person(person) : ChatTarget.Situation(InteractionId!.Value);
    }
}

public sealed record Turn(Message Question, Message Reply);
public sealed record Delivery(Turn Turn, bool Replayed);
public sealed record QuestionInput(string Content, string Selection, string? PersonAttachmentIdsJson = null);
public sealed record SavedQuestion(Guid ChatId, Message Question, string Selection, Message? Reply);
public sealed record ConversationContext(string Input, Guid? AnalysisId, DateTimeOffset? LastMessageAt,
    IReadOnlyList<AiImageInput> Images, Guid? SummaryVersion, Message? LastReply, Guid[]? SuppliedInteractions = null,
    IReadOnlyList<GeneralPreview>? SuppliedPreviews = null);

public interface IFollowUpPersistence
{
    Task<IReadOnlyList<Message>> ReadNewestAsync(Guid owner, ChatTarget target, int offset, int take,
        int characterLimit, CancellationToken cancellationToken, Guid? excludeQuestion = null);

    Task<SavedQuestion> PrepareAsync(Guid owner, ChatTarget target, Guid messageId, QuestionInput? input,
        Func<Guid, CancellationToken, Task> validateEvidence, CancellationToken cancellationToken);

    Task RecordFailureAsync(Guid owner, Message question, AiFailure failure, CancellationToken cancellationToken);

    Task<ConversationContext> SnapshotAsync(Func<CancellationToken, Task<ConversationContext>> build,
        CancellationToken cancellationToken);

    Task<Delivery> AppendAsync(Guid owner, SavedQuestion question, Message reply, Func<CancellationToken, Task> verifyContext,
        Func<CancellationToken, Task<IAiExecutionLease>> acquireLease, CancellationToken cancellationToken);
}
