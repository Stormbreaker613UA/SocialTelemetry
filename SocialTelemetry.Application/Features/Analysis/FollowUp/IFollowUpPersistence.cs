using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.AI.Models;

namespace SocialTelemetry.Application.Features.Analysis.FollowUp;

public sealed record Message(Guid Id, Guid InteractionId, Guid? AnalysisId, string Role, string Content, DateTimeOffset CreatedAt,
    string? Provider, string? Model, Guid? ReplyToMessageId = null, bool CanRetry = false, string? LastFailureCode = null,
    int? InputTokens = null, int? OutputTokens = null);

public sealed record Turn(Message Question, Message Reply);
public sealed record Delivery(Turn Turn, bool Replayed);
public sealed record QuestionInput(string Content, string Selection);
public sealed record SavedQuestion(Guid ChatId, Message Question, string Selection, Message? Reply);
public sealed record ConversationContext(string Input, Guid? AnalysisId, DateTimeOffset? LastMessageAt,
    IReadOnlyList<AiImageInput> Images, Guid? SummaryVersion, Message? LastReply);

public interface IFollowUpPersistence
{
    Task<IReadOnlyList<Message>> ReadNewestAsync(Guid owner, Guid interactionId, int offset, int take,
        int characterLimit, CancellationToken cancellationToken, Guid? excludeQuestion = null);

    Task<SavedQuestion> PrepareAsync(Guid owner, Guid interactionId, Guid messageId, QuestionInput? input,
        Func<CancellationToken, Task> validateEvidence, CancellationToken cancellationToken);

    Task RecordFailureAsync(Guid owner, Message question, AiFailure failure, CancellationToken cancellationToken);

    Task<ConversationContext> SnapshotAsync(Func<CancellationToken, Task<ConversationContext>> build,
        CancellationToken cancellationToken);

    Task<Delivery> AppendAsync(Guid owner, SavedQuestion question, Message reply, Func<CancellationToken, Task> verifyContext,
        Func<CancellationToken, Task<IAiExecutionLease>> acquireLease, CancellationToken cancellationToken);
}
