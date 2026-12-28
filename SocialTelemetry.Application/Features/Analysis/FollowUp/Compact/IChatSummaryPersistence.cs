using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Application.Features.Analysis.FollowUp.Compact;

public sealed record SourceMessage(Guid Id, DateTimeOffset CreatedAt, string Role, string? Content, bool CanRetry);
public sealed record SummarySource(ChatSummary? Previous, IReadOnlyList<SourceMessage> Messages);

public interface IChatSummaryPersistence
{
    Task<ChatSummary?> ReadCurrentAsync(Guid owner, Guid chatId, CancellationToken token);
    Task<SummarySource> SnapshotAsync(Guid owner, Guid chatId, CancellationToken token);
    Task ReplaceAsync(Guid owner, ChatSummary summary, Func<SummarySource, bool> stillCurrent,
        Func<CancellationToken, Task<IAiExecutionLease>> acquireLease, CancellationToken token);
}
