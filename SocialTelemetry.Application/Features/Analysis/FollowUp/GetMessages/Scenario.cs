using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Options;

namespace SocialTelemetry.Application.Features.Analysis.FollowUp.GetMessages;

public sealed record Result(IReadOnlyList<Message> Messages, bool HasMore);

public sealed class Scenario(IFollowUpPersistence persistence, AnalysisOptions options, LocalProfileOperation operation)
{
    public Task<Result> ExecuteAsync(Guid interactionId, int offset, CancellationToken cancellationToken) =>
        ExecuteAsync(ChatTarget.Situation(interactionId), offset, cancellationToken);

    public async Task<Result> ExecuteAsync(ChatTarget target, int offset, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken);
        if (offset < 0) throw new InvalidInputException();

        var size = options.HistoryPageSize;
        var rows = await persistence.ReadNewestAsync(owner, target, offset, size + 1,
            Math.Max(options.ResultCharacters, options.ContextCharacters), admission.CancellationToken);
        return new Result(rows.Take(size).Reverse().ToArray(), rows.Count > size);
    }
}
