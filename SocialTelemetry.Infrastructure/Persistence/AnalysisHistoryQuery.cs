using Microsoft.EntityFrameworkCore;
using SocialTelemetry.Application.Features.Analysis;
using SocialTelemetry.Domain.Interactions;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class AnalysisHistoryQuery(AppDbContext database) : IAnalysisHistoryQuery
{
    public async Task<IReadOnlyList<AnalysisSummary>?> ListAsync(Guid owner, Guid interactionId, int offset, int take,
        CancellationToken cancellationToken)
    {
        var page = Owned(owner).Where(row => row.InteractionId == interactionId)
            .OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Skip(offset).Take(take);
        var rows = await Project(page, includeResult: false).ToListAsync(cancellationToken);
        if (rows.Count == 0 && !await database.Interactions.AsNoTracking()
                .AnyAsync(row => row.Id == interactionId && row.UserProfileId == owner, cancellationToken))
            return null;
        return rows.Select(row => row.Summary).ToArray();
    }

    public Task<StoredAnalysis?> FindAsync(Guid owner, Guid analysisId, CancellationToken cancellationToken) =>
        Project(Owned(owner).Where(row => row.Id == analysisId), includeResult: true)
            .SingleOrDefaultAsync(cancellationToken);

    private IQueryable<InteractionAnalysis> Owned(Guid owner) =>
        database.InteractionAnalyses.AsNoTracking().Where(row => row.Interaction.UserProfileId == owner);

    private IQueryable<StoredAnalysis> Project(IQueryable<InteractionAnalysis> rows, bool includeResult) =>
        rows.Select(row => new StoredAnalysis(
            new AnalysisSummary(row.Id, row.InteractionId, row.Summary, row.Provider, row.Model,
                row.SchemaVersion, row.PromptVersion, row.CreatedAt,
                row.Interaction.Attachments.Any(attachment => attachment.Status == AttachmentStatus.Ready &&
                    attachment.CreatedAt > row.CreatedAt) ||
                database.AttachmentTranscripts.Any(transcript => transcript.Attachment.InteractionId == row.InteractionId &&
                    transcript.Attachment.Status == AttachmentStatus.Ready && transcript.Attachment.Type == AttachmentType.Audio &&
                    transcript.SourceStorageKey == transcript.Attachment.StorageKey && transcript.Version != Guid.Empty &&
                    transcript.ReviewStatus == TranscriptReviewStatus.Reviewed && transcript.ReviewedAt > row.CreatedAt)),
            includeResult ? row.ResultJson : null));
}
