namespace SocialTelemetry.Application.Features.Analysis;

public sealed record AnalysisSummary(Guid Id, Guid InteractionId, string Summary, string? Provider, string? Model,
    string? SchemaVersion, string? PromptVersion, DateTimeOffset CreatedAt, bool HasNewerEvidence);

public sealed record StoredAnalysis(AnalysisSummary Summary, string? ResultJson);

public interface IAnalysisHistoryQuery
{
    Task<IReadOnlyList<AnalysisSummary>?> ListAsync(Guid owner, Guid interactionId, int offset, int take,
        CancellationToken cancellationToken);

    Task<StoredAnalysis?> FindAsync(Guid owner, Guid analysisId, CancellationToken cancellationToken);
}
