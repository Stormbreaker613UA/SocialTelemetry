using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.JournalEntries;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Journal;

namespace SocialTelemetry.Infrastructure.Persistence;

public sealed class JournalEntryPersistence(AppDbContext database, IOptions<AnalysisOptions> options) : IJournalEntryPersistence
{
    private IQueryable<JournalEntry> Owned(Guid owner) =>
        database.JournalEntries.AsNoTracking().Where(row => row.UserProfileId == owner &&
            (row.PersonId == null || row.Person!.UserProfileId == owner));

    public async Task<IReadOnlyList<EntrySummary>> ListAsync(Guid owner, int offset, int take, CancellationToken token) =>
        await Owned(owner).OrderByDescending(row => row.UpdatedAt).ThenByDescending(row => row.Id)
            .Skip(offset).Take(take)
            .Select(row => new EntrySummary(row.Id, row.PersonId, row.Title, row.CreatedAt, row.UpdatedAt))
            .ToListAsync(token);

    public async Task<EntryDetails?> FindAsync(Guid owner, Guid id, CancellationToken token)
    {
        var row = await Owned(owner).Include(entry => entry.Sources).SingleOrDefaultAsync(entry => entry.Id == id, token);
        if (row is null) return null;
        var sources = await ResolveAsync(owner, row.Sources, null, token);
        return new EntryDetails(row.Id, row.PersonId, row.Title, row.Content, row.CreatedAt, row.UpdatedAt, sources);
    }

    public async Task<EntryDetails> SaveAsync(Guid owner, Guid? id, EntryWrite input, CancellationToken token)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await database.LockAnalysisContextAsync(owner, token);
        JournalEntry? previous = null;
        if (id.HasValue)
            previous = await Owned(owner).Include(entry => entry.Sources)
                .SingleOrDefaultAsync(entry => entry.Id == id.Value, token) ?? throw new NotFoundException();

        var personId = input.ReplacePerson ? input.PersonId : previous?.PersonId;
        if (personId.HasValue && !await database.People.AnyAsync(person =>
            person.Id == personId && person.UserProfileId == owner, token))
            throw new NotFoundException();

        var sources = await ResolveAsync(owner, previous?.Sources ?? [], input.Sources, token);
        RequireCleanContext();
        var now = DateTimeOffset.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        var row = previous ?? new JournalEntry { Id = Guid.NewGuid(), UserProfileId = owner, CreatedAt = now };
        var result = new EntryDetails(row.Id, personId, input.Title, input.Content, row.CreatedAt, now, sources);
        try
        {
            if (previous is null)
                database.JournalEntries.Add(row);
            else
                row = TrackCurrent(previous);
            row.PersonId = personId;
            row.Title = input.Title;
            row.Content = input.Content;
            row.UpdatedAt = now;
            if (input.Sources is not null) ApplySources(row.Id, previous?.Sources ?? [], sources);
            await database.SaveChangesAsync(acceptAllChangesOnSuccess: false, token);
            await transaction.CommitAsync(token);
        }
        catch
        {
            DetachStaged(row.Id);
            throw;
        }
        database.ChangeTracker.AcceptAllChanges();
        return result;
    }

    public async Task DeleteAsync(Guid owner, Guid id, CancellationToken token)
    {
        RequireCleanContext();
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await database.LockAnalysisContextAsync(owner, token);
        var row = await Owned(owner).Include(entry => entry.Sources)
            .SingleOrDefaultAsync(entry => entry.Id == id, token) ?? throw new NotFoundException();
        RequireCleanContext();
        try
        {
            database.JournalEntries.Remove(TrackCurrent(row));
            await database.SaveChangesAsync(acceptAllChangesOnSuccess: false, token);
            await transaction.CommitAsync(token);
        }
        catch
        {
            DetachStaged(id);
            throw;
        }
        database.ChangeTracker.AcceptAllChanges();
    }

    private JournalEntry TrackCurrent(JournalEntry durable)
    {
        // Another scope may have cleared or replaced a link since this clean graph was loaded.
        var stored = durable.Sources.ToDictionary(source => new SourceKey(source.Kind, source.SourceId));
        foreach (var link in database.ChangeTracker.Entries<JournalSource>()
                     .Where(link => link.Entity.JournalEntryId == durable.Id).ToArray())
        {
            if (link.State != EntityState.Unchanged) throw new ConflictException();
            if (!stored.TryGetValue(new SourceKey(link.Entity.Kind, link.Entity.SourceId), out var current))
            {
                link.State = EntityState.Detached;
                continue;
            }
            link.CurrentValues.SetValues(current);
            link.OriginalValues.SetValues(current);
        }

        var tracked = database.JournalEntries.Local.SingleOrDefault(entry => entry.Id == durable.Id);
        if (tracked is null)
        {
            // Keep the detached source snapshot separate from EF navigation fixup.
            tracked = new JournalEntry { Id = durable.Id };
            database.Entry(tracked).CurrentValues.SetValues(durable);
            database.Entry(tracked).State = EntityState.Unchanged;
            return tracked;
        }
        var entry = database.Entry(tracked);
        entry.CurrentValues.SetValues(durable);
        entry.OriginalValues.SetValues(durable);
        entry.State = EntityState.Unchanged;
        return tracked;
    }

    private void ApplySources(Guid id, ICollection<JournalSource> previous, IReadOnlyList<EntrySource> desired)
    {
        var old = previous.Select(source => new SourceKey(source.Kind, source.SourceId)).ToHashSet();
        var keep = desired.Select(source => new SourceKey(source.Kind, source.SourceId)).ToHashSet();
        foreach (var key in old.Except(keep))
        {
            var row = database.JournalSources.Local.SingleOrDefault(source => source.JournalEntryId == id &&
                source.Kind == key.Kind && source.SourceId == key.SourceId);
            database.Entry(row ?? new JournalSource { JournalEntryId = id, Kind = key.Kind, SourceId = key.SourceId })
                .State = EntityState.Deleted;
        }
        foreach (var source in desired)
        {
            if (old.Contains(new SourceKey(source.Kind, source.SourceId))) continue;
            database.JournalSources.Add(new JournalSource { JournalEntryId = id, Kind = source.Kind,
                SourceId = source.SourceId, TitleSnapshot = source.TitleSnapshot });
        }
    }

    private async Task<EntrySource[]> ResolveAsync(Guid owner, ICollection<JournalSource> previous,
        IReadOnlyList<SourceKey>? requested, CancellationToken token)
    {
        var saved = previous.ToDictionary(row => new SourceKey(row.Kind, row.SourceId), row => row.TitleSnapshot);
        var keys = requested ?? saved.Keys.ToArray();
        if (keys.Count == 0) return [];
        var titles = await SourceTitlesAsync(owner, keys, token);
        var result = new List<EntrySource>();
        foreach (var key in keys.OrderBy(key => key.Kind).ThenBy(key => key.SourceId))
        {
            var available = titles.TryGetValue(key, out var title);
            // A retained source keeps its original label even after rename or deletion.
            if (!saved.TryGetValue(key, out var snapshot))
            {
                if (!available) throw new NotFoundException();
                snapshot = string.IsNullOrWhiteSpace(title) ? key.Kind.ToString() : title;
            }
            result.Add(new EntrySource(key.Kind, key.SourceId, snapshot, available));
        }
        return result.ToArray();
    }

    private async Task<Dictionary<SourceKey, string>> SourceTitlesAsync(Guid owner, IReadOnlyList<SourceKey> keys,
        CancellationToken token)
    {
        Guid[] Ids(JournalSourceKind kind) => keys.Where(key => key.Kind == kind).Select(key => key.SourceId).ToArray();
        var people = Ids(JournalSourceKind.Person);
        var situations = Ids(JournalSourceKind.Interaction);
        var analyses = Ids(JournalSourceKind.Analysis);
        var chats = Ids(JournalSourceKind.Chat);
        var messages = Ids(JournalSourceKind.Message);
        var ownedSituations = database.Interactions.Where(row => row.UserProfileId == owner &&
            !row.Participants.Any(member => member.Person.UserProfileId != owner));
        var ownedChats = database.OwnedChats(owner).Where(chat => chat.InteractionId == null ||
            ownedSituations.Any(row => row.Id == chat.InteractionId));

        // Only project identifiers and canonical labels. A message body is never a title.
        var targets = database.People.Where(row => row.UserProfileId == owner && people.Contains(row.Id))
            .Select(row => new { Kind = JournalSourceKind.Person, row.Id, Title = row.DisplayName })
            .Concat(ownedSituations.Where(row => situations.Contains(row.Id))
                .Select(row => new { Kind = JournalSourceKind.Interaction, row.Id, row.Title }))
            .Concat(database.InteractionAnalyses.Where(row => analyses.Contains(row.Id) &&
                    ownedSituations.Any(parent => parent.Id == row.InteractionId))
                .Select(row => new { Kind = JournalSourceKind.Analysis, row.Id, row.Interaction.Title }))
            .Concat(ownedChats.Where(row => chats.Contains(row.Id))
                .Select(row => new { Kind = JournalSourceKind.Chat, row.Id,
                    Title = row.Title ?? row.Person!.DisplayName ?? row.Interaction!.Title ?? "Chat" }))
            .Concat(database.AnalysisConversationMessages.Where(row => messages.Contains(row.Id) &&
                    ownedChats.Any(chat => chat.Id == row.ChatId) &&
                    (row.InteractionAnalysisId == null || row.InteractionAnalysis!.InteractionId == row.Chat.InteractionId))
                .Select(row => new { Kind = JournalSourceKind.Message, row.Id, Title = "Message" }));
        var limit = options.Value.InteractionTitleCharacters;
        return await targets.Select(row => new { row.Kind, row.Id,
                Title = row.Title.Length > limit ? row.Title.Substring(0, limit) : row.Title })
            .ToDictionaryAsync(row => new SourceKey(row.Kind, row.Id), row => row.Title, token);
    }

    private void RequireCleanContext()
    {
        if (!database.ChangeTracker.AutoDetectChangesEnabled) throw new ConflictException();
        database.RequireCleanLifecycleScope();
    }

    private void DetachStaged(Guid id)
    {
        var affected = database.ChangeTracker.Entries().Where(entry => entry.State != EntityState.Unchanged &&
            (entry.Entity is JournalSource source && source.JournalEntryId == id ||
             entry.Entity is JournalEntry journal && journal.Id == id)).ToArray();
        foreach (var entry in affected) entry.State = EntityState.Detached;
    }
}
