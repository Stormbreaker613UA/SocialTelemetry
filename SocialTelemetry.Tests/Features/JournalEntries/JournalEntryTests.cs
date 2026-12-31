using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Features.GeneralChats;
using SocialTelemetry.Application.Features.JournalEntries;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.Journal;
using SocialTelemetry.Infrastructure.Persistence;
using SocialTelemetry.Infrastructure.Profiles;
using SocialTelemetry.Tests.Features.People;
using EntryPage = SocialTelemetry.Application.Features.JournalEntries.List.Page;
using EntriesApi = SocialTelemetry.Application.Features.JournalEntries;
using Resolve = SocialTelemetry.Application.Features.ProfileAccess.Resolve.Scenario;

namespace SocialTelemetry.Tests.Features.JournalEntries;

public abstract class JournalEntryTestsContract<TFixture>(TFixture fixture) : IClassFixture<TFixture>
    where TFixture : PeopleApiFixture
{
    private const string Entries = "/journal/entries";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Journal_retained_scope_reconciles_cleared_links_before_readd_or_delete(bool delete, bool fail)
    {
        var owner = await fixture.CreateUserProfileAsync();
        var person = await fixture.CreatePersonAsync(new() { UserProfileId = owner, DisplayName = "Contact" });
        var source = new SourceKey(JournalSourceKind.Person, person);
        var input = new { title = "Initial", content = "Original", sources = new[] { source } };
        var entry = await CreateAsync(input);
        var keep = await CreateAsync(input);
        var fault = new CommitFault();
        using var host = fixture.WithServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(fault)));
        await using var retained = host.Services.CreateAsyncScope();
        var services = retained.ServiceProvider;
        var selection = await services.GetRequiredService<LocalProfileSelectionService>().GetAsync(Token);
        await services.GetRequiredService<Resolve>().ExecuteAsync(owner, selection.Version, Token);
        var db = services.GetRequiredService<AppDbContext>();
        var tracked = await db.JournalEntries.Include(row => row.Sources).SingleAsync(row => row.Id == entry.Id, Token);
        var stale = Assert.Single(tracked.Sources);
        var unrelated = await db.JournalEntries.Include(row => row.Sources).SingleAsync(row => row.Id == keep.Id, Token);
        var retainedLink = Assert.Single(unrelated.Sources);

        using var clear = await fixture.Client.PutAsJsonAsync($"{Entries}/{entry.Id}",
            new { title = "Cleared", content = "Durable", sources = Array.Empty<SourceKey>() }, Token);
        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        Assert.Equal(EntityState.Unchanged, db.Entry(stale).State);
        Assert.False(await db.JournalSources.AnyAsync(row => row.JournalEntryId == entry.Id, Token));

        async Task ChangeAsync()
        {
            if (delete)
                await services.GetRequiredService<EntriesApi.Delete.Scenario>().ExecuteAsync(entry.Id, Token);
            else
                await services.GetRequiredService<EntriesApi.Update.Scenario>().ExecuteAsync(entry.Id,
                    new EntryInput("Re-added", "Revised", null, [source]), Token);
        }
        if (fail)
        {
            fault.Target = entry.Id;
            await Assert.ThrowsAsync<CommitFailedException>(ChangeAsync);
            Assert.Equal(delete, fault.SawDelete);
        }
        else await ChangeAsync();

        Assert.Null(db.Database.CurrentTransaction);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(EntityState.Unchanged, db.Entry(retainedLink).State);
        unrelated.Title = "Independent write";
        await db.SaveChangesAsync(Token);
        await using var fresh = fixture.CreateAsyncScope();
        var stored = fresh.ServiceProvider.GetRequiredService<AppDbContext>();
        var actual = await stored.JournalEntries.Include(row => row.Sources)
            .SingleOrDefaultAsync(row => row.Id == entry.Id, Token);
        if (delete && !fail) Assert.Null(actual);
        else
        {
            Assert.NotNull(actual);
            Assert.Equal(fail ? "Cleared" : "Re-added", actual.Title);
            Assert.Equal(fail ? "Durable" : "Revised", actual.Content);
            if (fail) Assert.Empty(actual.Sources);
            else
            {
                var link = Assert.Single(actual.Sources);
                Assert.Equal(person, link.SourceId);
                Assert.Equal("Contact", link.TitleSnapshot);
            }
        }
        Assert.True(await stored.People.AnyAsync(row => row.Id == person && row.UserProfileId == owner, Token));
        Assert.True(await stored.JournalEntries.AnyAsync(row => row.Id == keep.Id && row.Title == "Independent write" &&
            row.Sources.Any(link => link.SourceId == person), Token));
    }

    private sealed class CommitFailedException : Exception;

    private sealed class CommitFault : DbTransactionInterceptor
    {
        public Guid? Target { get; set; }
        public bool? SawDelete { get; private set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Target is not Guid id || eventData.Context is not AppDbContext database) return result;
            Target = null;
            SawDelete = !await database.JournalEntries.AnyAsync(row => row.Id == id, cancellationToken);
            Assert.Equal(!SawDelete.Value, await database.JournalSources.AnyAsync(row => row.JournalEntryId == id, cancellationToken));
            throw new CommitFailedException();
        }
    }

    private async Task<EntryDetails> CreateAsync(object input)
    {
        using var response = await fixture.Client.PostAsJsonAsync(Entries, input, Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return Assert.IsType<EntryDetails>(await response.Content.ReadFromJsonAsync<EntryDetails>(Token));
    }

    [Fact]
    public async Task Journal_keeps_typed_snapshots_after_source_deletion_until_explicitly_removed()
    {
        var owner = await fixture.CreateUserProfileAsync();
        var person = await fixture.CreatePersonAsync(new() { UserProfileId = owner, DisplayName = "Contact" });
        using var created = await fixture.Client.PostAsJsonAsync("/advisor/chats", new { title = "Before" }, Token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var chat = (await created.Content.ReadFromJsonAsync<ChatInfo>(Token))!.Id;
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var situation = new Interaction { Id = Guid.NewGuid(), UserProfileId = owner, Title = "Discussion" };
        situation.Participants.Add(new() { PersonId = person, InteractionId = situation.Id });
        var analysis = new InteractionAnalysis { Id = Guid.NewGuid(), InteractionId = situation.Id, Summary = "Private" };
        var message = new AnalysisConversationMessage { Id = Guid.NewGuid(), ChatId = chat, Role = "user",
            Content = "Not a title", CreatedAt = DateTimeOffset.UtcNow };
        db.AddRange(situation, analysis, message);
        await db.SaveChangesAsync(Token);

        SourceKey[] sources =
        [
            new(JournalSourceKind.Person, person), new(JournalSourceKind.Interaction, situation.Id),
            new(JournalSourceKind.Analysis, analysis.Id), new(JournalSourceKind.Message, message.Id),
            new(JournalSourceKind.Chat, chat), new(JournalSourceKind.Chat, chat)
        ];
        var entry = await CreateAsync(new { title = "  Note  ", content = "  Approved  ", personId = person, sources });
        var path = $"{Entries}/{entry.Id}";
        Assert.Equal("Note", entry.Title);
        Assert.Equal("Approved", entry.Content);
        Assert.Equal(5, entry.Sources.Count);
        Assert.Contains(new EntrySource(JournalSourceKind.Person, person, "Contact", true), entry.Sources);
        Assert.Contains(new EntrySource(JournalSourceKind.Interaction, situation.Id, situation.Title, true), entry.Sources);
        Assert.Contains(new EntrySource(JournalSourceKind.Analysis, analysis.Id, situation.Title, true), entry.Sources);
        Assert.Contains(new EntrySource(JournalSourceKind.Chat, chat, "Before", true), entry.Sources);
        Assert.Contains(new EntrySource(JournalSourceKind.Message, message.Id, "Message", true), entry.Sources);

        using var rename = await fixture.Client.PatchAsJsonAsync($"/advisor/chats/{chat}", new { title = "After" }, Token);
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        using var remove = await fixture.Client.DeleteAsync($"/advisor/chats/{chat}", Token);
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        using var edit = await fixture.Client.PutAsJsonAsync(path, new { title = "Edited", content = "Revised" }, Token);
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var saved = await fixture.Client.GetFromJsonAsync<EntryDetails>(path, Token);
        Assert.Equal(person, saved!.PersonId);
        Assert.Equal("Revised", saved.Content);
        Assert.Equal(entry.Sources.Select(source => source.Kind is JournalSourceKind.Chat or JournalSourceKind.Message
            ? source with { Available = false } : source), saved.Sources);
        using var clear = await fixture.Client.PutAsJsonAsync(path,
            new { saved.Title, saved.Content, personId = (Guid?)null, sources = Array.Empty<SourceKey>() }, Token);
        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        var cleared = await fixture.Client.GetFromJsonAsync<EntryDetails>(path, Token);
        Assert.Null(cleared!.PersonId);
        Assert.Empty(cleared.Sources);
        Assert.False(await db.JournalSources.AnyAsync(row => row.JournalEntryId == entry.Id, Token));
        Assert.True(await db.InteractionAnalyses.AnyAsync(row => row.Id == analysis.Id, Token));
    }

    [Fact]
    public async Task Journal_isolates_profiles_rejects_invalid_batches_and_deletes_only_the_entry_and_its_links()
    {
        var foreignOwner = await fixture.CreateUserProfileAsync();
        var foreign = await fixture.CreatePersonAsync(new() { UserProfileId = foreignOwner, DisplayName = "Other" });
        var hidden = await CreateAsync(new { title = "Other", content = "Hidden" });
        var owner = await fixture.CreateUserProfileAsync();
        var person = await fixture.CreatePersonAsync(new() { UserProfileId = owner, DisplayName = "Own" });
        var source = new SourceKey(JournalSourceKind.Person, person);
        var own = await CreateAsync(new { title = "Own", content = "Original", sources = new[] { source } });
        var page = await fixture.Client.GetFromJsonAsync<EntryPage>(Entries, Token);
        Assert.Equal(own.Id, Assert.Single(page!.Entries).Id);
        Assert.Empty((await fixture.Client.GetFromJsonAsync<EntryPage>($"{Entries}?offset=1", Token))!.Entries);
        foreach (var id in new[] { hidden.Id, Guid.NewGuid() })
        {
            using var get = await fixture.Client.GetAsync($"{Entries}/{id}", Token);
            using var put = await fixture.Client.PutAsJsonAsync($"{Entries}/{id}", new { title = "X", content = "Y" }, Token);
            using var delete = await fixture.Client.DeleteAsync($"{Entries}/{id}", Token);
            Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, put.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
        }
        var path = $"{Entries}/{own.Id}";
        foreach (var invalid in new[] { foreign, Guid.NewGuid() })
        {
            using var refused = await fixture.Client.PutAsJsonAsync(path, new { title = "Changed", content = "Changed",
                personId = person, sources = new[] { source, new SourceKey(JournalSourceKind.Person, invalid) } }, Token);
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }
        using var wrongPerson = await fixture.Client.PostAsJsonAsync(Entries,
            new { title = "Rejected", content = "Rejected", personId = foreign }, Token);
        Assert.Equal(HttpStatusCode.NotFound, wrongPerson.StatusCode);
        var unchanged = await fixture.Client.GetFromJsonAsync<EntryDetails>(path, Token);
        Assert.NotNull(unchanged);
        Assert.Equal(own.Title, unchanged.Title);
        Assert.Equal(own.Content, unchanged.Content);
        Assert.Equal(own.UpdatedAt, unchanged.UpdatedAt);
        Assert.Null(unchanged.PersonId);
        Assert.Equal(own.Sources, unchanged.Sources);
        using var removed = await fixture.Client.DeleteAsync(path, Token);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        using var missing = await fixture.Client.GetAsync(path, Token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.JournalEntries.AnyAsync(row => row.UserProfileId == owner, Token));
        Assert.False(await db.JournalSources.AnyAsync(row => row.JournalEntryId == own.Id, Token));
        Assert.True(await db.People.AnyAsync(row => row.Id == person, Token));
        Assert.Equal("Hidden", (await db.JournalEntries.SingleAsync(row => row.Id == hidden.Id, Token)).Content);
    }
}

public sealed class JournalEntryTests(PeopleApiFixture fixture) : JournalEntryTestsContract<PeopleApiFixture>(fixture);
public sealed class SqliteJournalEntryTests(SqliteApiFixture fixture) : JournalEntryTestsContract<SqliteApiFixture>(fixture);
