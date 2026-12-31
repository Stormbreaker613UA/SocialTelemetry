using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Journal;

namespace SocialTelemetry.Application.Features.JournalEntries;

public sealed record SourceKey(JournalSourceKind Kind, Guid SourceId);
public sealed record EntrySource(JournalSourceKind Kind, Guid SourceId, string TitleSnapshot, bool Available);
public sealed record EntrySummary(Guid Id, Guid? PersonId, string Title, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public sealed record EntryDetails(Guid Id, Guid? PersonId, string Title, string Content, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, IReadOnlyList<EntrySource> Sources);

public sealed record EntryWrite(string Title, string Content, Guid? PersonId, bool ReplacePerson, IReadOnlyList<SourceKey>? Sources);

public sealed record EntryInput(string? Title, string? Content, Guid? PersonId, IReadOnlyList<SourceKey>? Sources,
    bool PersonSpecified = false)
{
    internal EntryWrite Normalize(AnalysisOptions limits)
    {
        if (string.IsNullOrWhiteSpace(Title) || Title.Length > limits.InteractionTitleCharacters || Title.Contains('\0') ||
            string.IsNullOrWhiteSpace(Content) || Content.Length > limits.TextEvidenceCharacters || Content.Contains('\0') ||
            PersonId == Guid.Empty || Sources?.Count > limits.EvidenceCount)
            throw new InvalidInputException();
        var sources = Sources?.Distinct().ToArray();
        if (sources?.Any(source => source is null || !Enum.IsDefined(source.Kind) || source.SourceId == Guid.Empty) == true)
            throw new InvalidInputException();
        return new EntryWrite(Title.Trim(), Content.Trim(), PersonId, PersonSpecified || PersonId.HasValue, sources);
    }
}

public interface IJournalEntryPersistence
{
    Task<IReadOnlyList<EntrySummary>> ListAsync(Guid owner, int offset, int take, CancellationToken token);
    Task<EntryDetails?> FindAsync(Guid owner, Guid id, CancellationToken token);
    Task<EntryDetails> SaveAsync(Guid owner, Guid? id, EntryWrite input, CancellationToken token);
    Task DeleteAsync(Guid owner, Guid id, CancellationToken token);
}
