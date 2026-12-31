using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Features.GeneralChats;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.Journal;
using SocialTelemetry.Domain.People;
using SocialTelemetry.Infrastructure.AI;
using SocialTelemetry.Infrastructure.Persistence;
using History = SocialTelemetry.Application.Features.Analysis.FollowUp.GetMessages;

namespace SocialTelemetry.Tests.Infrastructure.AI;

public abstract partial class LocalAiIntegrationTestsContract<TFixture>
{
    private static async Task<Guid> CreateGeneralAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync("/advisor/chats", new { title = "General" }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ChatInfo>(Cancellation))!.Id;
    }

    private static string GeneralPath(Guid chat) => $"/advisor/chats/{chat}/messages";

    private static async Task<Turn> GeneralTurnAsync(HttpClient client, Guid chat, string question)
    {
        using var response = await client.PostAsJsonAsync(GeneralPath(chat),
            new { messageId = Guid.NewGuid(), question }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return Assert.IsType<Turn>(await response.Content.ReadFromJsonAsync<Turn>(Cancellation));
    }

    [Fact]
    public async Task General_sources_snapshot_typed_matches_and_recheck_availability_on_replay()
    {
        var foreign = await SeedAsync();
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var entry = new JournalEntry { Id = seed.Interaction, UserProfileId = seed.Owner, Title = "Original journal title",
            Content = "Not part of the reference" };
        db.JournalEntries.Add(entry);
        await db.SaveChangesAsync(Cancellation);

        var request = new { messageId = Guid.NewGuid(), question = $"{seed.Person} {seed.Interaction}" };
        var situation = $"[source:situation:{seed.Interaction}]";
        using var server = new TextServer { Usage = (42, 0), FirstAnswer =
            $"Visible answer\n{situation} [source:journalEntry:{entry.Id}] {situation} [source:person:{seed.Person}]" };
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var path = GeneralPath(await CreateGeneralAsync(client));
        using var response = await client.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var turn = Assert.IsType<Turn>(await response.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Null(turn.Question.Sources);
        Assert.Equal("Visible answer", turn.Reply.Content);
        Assert.Equal(42, turn.Reply.InputTokens);
        Assert.Equal(0, turn.Reply.OutputTokens);
        var expected = new[]
        {
            new MessageSource("situation", seed.Interaction, "Synthetic conversation", true),
            new MessageSource("journalEntry", entry.Id, entry.Title, true),
            new MessageSource("person", seed.Person, "Synthetic participant", true)
        };
        Assert.Equal(expected, turn.Reply.Sources);
        var stored = await db.AnalysisConversationMessages.AsNoTracking().SingleAsync(row => row.Id == turn.Reply.Id, Cancellation);
        Assert.Equal(turn.Reply.Content, stored.Content);
        using var snapshot = JsonDocument.Parse(stored.GeneralSourcesJson!);
        Assert.Equal(3, snapshot.RootElement.GetArrayLength());
        Assert.All(snapshot.RootElement.EnumerateArray(), source =>
            Assert.Equal(new[] { "id", "kind", "titleSnapshot" }, source.EnumerateObject().Select(field => field.Name).Order()));
        Assert.DoesNotContain(entry.Content, stored.GeneralSourcesJson);

        var person = await db.People.SingleAsync(row => row.Id == seed.Person, Cancellation);
        person.DisplayName = "Renamed";
        db.JournalEntries.Remove(entry);
        await db.SaveChangesAsync(Cancellation);
        using var unused = new TextServer();
        using var second = new LocalHost(fixture, unused);
        using var reopened = second.Client();
        expected[1] = expected[1] with { Available = false };
        var history = await reopened.GetFromJsonAsync<History.Result>(path, Cancellation);
        Assert.Equal(expected, history!.Messages[1].Sources);
        Assert.Equal(turn.Reply.Content, history.Messages[1].Content);

        // Reusing a deleted ID on another profile cannot make this source available.
        db.JournalEntries.Add(new JournalEntry { Id = entry.Id, UserProfileId = foreign.Owner, Title = "Foreign replacement" });
        await db.SaveChangesAsync(Cancellation);
        using var replay = await reopened.PostAsJsonAsync(path, request, Cancellation);
        using var retry = await reopened.PostAsJsonAsync($"{path}/{request.messageId}/retry", new { }, Cancellation);
        foreach (var result in new[] { replay, retry })
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            var saved = Assert.IsType<Turn>(await result.Content.ReadFromJsonAsync<Turn>(Cancellation));
            Assert.Equal(turn.Reply.Id, saved.Reply.Id);
            Assert.Equal(expected, saved.Reply.Sources);
            Assert.Equal(turn.Reply, saved.Reply with { Sources = turn.Reply.Sources });
        }
        Assert.Equal(1, server.Calls);
        Assert.Equal(0, unused.Calls);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("wrong-kind")]
    [InlineData("malformed")]
    [InlineData("only-marker")]
    [InlineData("fragment-join")]
    [InlineData("budget")]
    public async Task General_sources_reject_unsupplied_or_invalid_markers_and_allow_plain_retry(string mode)
    {
        var foreign = await SeedAsync();
        var seed = await SeedAsync();
        var id = Guid.NewGuid();
        var marker = mode switch
        {
            "foreign" => $"[source:person:{foreign.Person}]",
            "wrong-kind" => $"[source:journalEntry:{seed.Person}]",
            "malformed" => "[source:person:invalid",
            "fragment-join" => $"[SoU[source:person:{seed.Person}]RcE:person:{foreign.Person}]",
            "budget" => $"[source:journalEntry:{id}]",
            _ => $"[source:person:{seed.Person}]"
        };
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (mode == "budget")
        {
            db.JournalEntries.Add(new JournalEntry { Id = id, UserProfileId = seed.Owner,
                Title = new string('Ж', 500), Content = new string('Ж', 500) });
            await db.SaveChangesAsync(Cancellation);
        }
        using var server = new TextServer { FirstAnswer = mode == "only-marker" ? marker : $"Answer {marker}" };
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<AnalysisOptions>(options => options.ContextCharacters = 16000));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var path = GeneralPath(await CreateGeneralAsync(client));
        var question = mode == "budget" ? $"{id} {new string('Я', 1900)}" : seed.Person.ToString();
        var messageId = Guid.NewGuid();
        using var failure = await client.PostAsJsonAsync(path, new { messageId, question }, Cancellation);
        Assert.Equal(HttpStatusCode.BadGateway, failure.StatusCode);
        Assert.DoesNotContain(marker, await failure.Content.ReadAsStringAsync(Cancellation));
        using var input = JsonDocument.Parse(server.Input!);
        if (mode == "budget")
            Assert.False(input.RootElement.TryGetProperty("journalPreviews", out _));
        else
            Assert.Contains(input.RootElement.GetProperty("journalPreviews").EnumerateArray(),
                source => source.GetProperty("id").GetGuid() == seed.Person);
        var page = await client.GetFromJsonAsync<History.Result>(path, Cancellation);
        var pending = Assert.Single(page!.Messages);
        Assert.Equal(messageId, pending.Id);
        Assert.Equal("user", pending.Role);
        Assert.Equal(question, pending.Content);
        Assert.True(pending.CanRetry);
        Assert.Equal("MalformedResponse", pending.LastFailureCode);
        using var retry = await client.PostAsJsonAsync($"{path}/{messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var turn = Assert.IsType<Turn>(await retry.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(messageId, turn.Question.Id);
        Assert.Null(turn.Reply.Sources);
        Assert.Null(await db.AnalysisConversationMessages.Where(row => row.Id == turn.Reply.Id)
            .Select(row => row.GeneralSourcesJson).SingleAsync(Cancellation));
        Assert.Equal(2, server.Calls);
    }

    [Fact]
    public async Task General_detail_expands_only_explicit_supplied_sources_and_keeps_fact_attribution()
    {
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var person = await db.People.SingleAsync(row => row.Id == seed.Person, Cancellation);
        person.DisplayName = "Orchid";
        person.Notes = "Observed";
        person.HowWeMet = "Introduced yesterday";
        var companion = new Person { Id = Guid.NewGuid(), UserProfileId = seed.Owner, DisplayName = "Companion",
            Notes = "Unrequested companion notes" };
        db.People.Add(companion);
        var situation = await db.Interactions.SingleAsync(row => row.Id == seed.Interaction, Cancellation);
        situation.Participants.Add(new() { PersonId = companion.Id });
        situation.UserThoughts = "Personal thoughts";
        situation.OutcomeSummary = "Decision";
        situation.OutcomeConclusions = "Approved conclusion";
        situation.OutcomeSavedAt = DateTimeOffset.UtcNow;
        situation.OutcomeVersion = Guid.NewGuid();
        db.PersonFacts.Add(new() { PersonId = person.Id, Value = "Confirmed knowledge" });
        db.PersonInferences.Add(new() { PersonId = person.Id, SourceInteractionId = situation.Id,
            Confidence = 0.5m, Value = "Possible explanation" });
        var entry = new JournalEntry { UserProfileId = seed.Owner, PersonId = person.Id, Title = "Entry",
            Content = new string('a', 510) + "Detail beyond excerpt" };
        db.JournalEntries.Add(entry);
        db.Add(ChatRow(seed.ChatId, "user", "Unrequested chat", 1));
        await db.SaveChangesAsync(Cancellation);

        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        await GeneralTurnAsync(client, chat, "Orchid?");
        using var natural = JsonDocument.Parse(server.Input!);
        Assert.Equal(3, natural.RootElement.GetProperty("journalPreviews").GetArrayLength());
        Assert.False(natural.RootElement.TryGetProperty("journalDetails", out _));
        Assert.DoesNotContain("Detail beyond excerpt", server.Input);

        await GeneralTurnAsync(client, chat, $"{person.Id} {situation.Id} {entry.Id} {entry.Id}");
        using var input = JsonDocument.Parse(server.Input!);
        var details = input.RootElement.GetProperty("journalDetails").EnumerateArray().ToArray();
        Assert.Equal(3, details.Length);
        JsonElement Detail(string kind, Guid id) => Assert.Single(details, row =>
            row.GetProperty("kind").GetString() == kind && row.GetProperty("id").GetGuid() == id);
        var contact = Detail("person", person.Id);
        Assert.Equal(person.HowWeMet, contact.GetProperty("howWeMet").GetString());
        Assert.Equal("Confirmed knowledge", Assert.Single(contact.GetProperty("confirmedFacts").EnumerateArray())
            .GetProperty("value").GetString());
        var hypothesis = Assert.Single(contact.GetProperty("aiHypotheses").EnumerateArray());
        Assert.Equal("Possible explanation", hypothesis.GetProperty("value").GetString());
        Assert.Equal(situation.Id, hypothesis.GetProperty("sourceInteractionId").GetGuid());
        var meeting = Detail("situation", situation.Id);
        Assert.Equal(situation.UserThoughts, meeting.GetProperty("userThoughts").GetString());
        Assert.Equal(situation.OutcomeConclusions, meeting.GetProperty("approvedConclusions").GetString());
        var preview = Assert.Single(input.RootElement.GetProperty("journalPreviews").EnumerateArray(),
            row => row.GetProperty("id").GetGuid() == situation.Id);
        Assert.Equal(new[] { person.Id, companion.Id }.Order(), preview.GetProperty("participants").EnumerateArray()
            .Select(row => row.GetProperty("id").GetGuid()).Order());
        Assert.Equal(entry.Content, Detail("journalEntry", entry.Id).GetProperty("content").GetString());
        Assert.DoesNotContain("Unrequested", server.Input);
        Assert.Equal(2, server.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task General_detail_detects_collision_hidden_by_per_kind_limit(bool collisionDuringGeneration)
    {
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var meeting = await db.Interactions.SingleAsync(row => row.Id == seed.Interaction, Cancellation);
        meeting.UserThoughts = "Private situation marker";
        var newer = new JournalEntry { UserProfileId = seed.Owner, Title = "Visible entry",
            UpdatedAt = DateTimeOffset.UtcNow, Content = "Unique record" };
        var hidden = new JournalEntry { UserProfileId = seed.Owner, Id = meeting.Id, Title = "Hidden entry",
            UpdatedAt = newer.UpdatedAt.AddDays(-1), Content = "Hidden journal marker" };
        db.JournalEntries.Add(newer);
        if (!collisionDuringGeneration) db.JournalEntries.Add(hidden);
        await db.SaveChangesAsync(Cancellation);

        using var server = new TextServer { Pause = true };
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<AnalysisOptions>(options => options.PreviousInteractions = 1));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        var request = new { messageId = Guid.NewGuid(), question = $"{meeting.Id} {newer.Id}" };
        var pending = client.PostAsJsonAsync(GeneralPath(chat), request, Cancellation);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        try
        {
            using var input = JsonDocument.Parse(server.Input!);
            var previews = input.RootElement.GetProperty("journalPreviews").EnumerateArray().ToArray();
            Assert.Equal(2, previews.Length);
            Assert.Contains(previews, row => row.GetProperty("kind").GetString() == "situation" &&
                row.GetProperty("id").GetGuid() == meeting.Id);
            Assert.Contains(previews, row => row.GetProperty("kind").GetString() == "journalEntry" &&
                row.GetProperty("id").GetGuid() == newer.Id);
            Assert.DoesNotContain(hidden.Content, server.Input);
            var detail = Assert.Single(input.RootElement.GetProperty("journalDetails").EnumerateArray());
            if (collisionDuringGeneration)
            {
                Assert.Equal(meeting.Id, detail.GetProperty("id").GetGuid());
                Assert.Equal(meeting.UserThoughts, detail.GetProperty("userThoughts").GetString());
                db.JournalEntries.Add(hidden);
                await db.SaveChangesAsync(Cancellation);
            }
            else
            {
                Assert.DoesNotContain(meeting.UserThoughts, server.Input);
                Assert.Equal(newer.Id, detail.GetProperty("id").GetGuid());
                Assert.Equal(newer.Content, detail.GetProperty("content").GetString());
            }
        }
        finally { server.Continue.TrySetResult(); }
        using var response = await pending;
        Assert.Equal(collisionDuringGeneration ? HttpStatusCode.Conflict : HttpStatusCode.Created, response.StatusCode);
        var page = await client.GetFromJsonAsync<History.Result>(GeneralPath(chat), Cancellation);
        Assert.Equal(collisionDuringGeneration ? 1 : 2, page!.Messages.Count);
        Assert.Equal(request.messageId, page.Messages[0].Id);
        Assert.Equal(collisionDuringGeneration, page.Messages[0].CanRetry);
        Assert.Equal(1, server.Calls);
    }

    [Fact]
    public async Task General_detail_skips_ambiguous_ids_and_oversized_content()
    {
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var large = new JournalEntry { UserProfileId = seed.Owner, Title = "Oversized",
            Content = new string('x', 12001) + "Private tail" };
        db.JournalEntries.AddRange(large, new JournalEntry { Id = seed.Interaction, UserProfileId = seed.Owner,
            Title = "Same ID", Content = new string('x', 501) + "Private tail" });
        await db.SaveChangesAsync(Cancellation);
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        await GeneralTurnAsync(client, chat, $"{seed.Interaction} {large.Id}");
        using var input = JsonDocument.Parse(server.Input!);
        Assert.Equal(3, input.RootElement.GetProperty("journalPreviews").GetArrayLength());
        Assert.False(input.RootElement.TryGetProperty("journalDetails", out _));
        Assert.DoesNotContain("Private tail", server.Input);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task General_detail_rechecks_change_beyond_preview_only_when_sent(bool expand)
    {
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var prefix = new string('x', 500);
        var entry = new JournalEntry { UserProfileId = seed.Owner, Title = "Orchid", Content = prefix + "Before" };
        db.JournalEntries.Add(entry);
        await db.SaveChangesAsync(Cancellation);
        using var server = new TextServer { Pause = true };
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        var messageId = Guid.NewGuid();
        var question = expand ? entry.Id.ToString() : entry.Title;
        var pending = client.PostAsJsonAsync(GeneralPath(chat), new { messageId, question }, Cancellation);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        try
        {
            Assert.Contains(prefix, server.Input);
            Assert.Equal(expand, server.Input!.Contains("Before", StringComparison.Ordinal));
            entry.Content = prefix + "After";
            await db.SaveChangesAsync(Cancellation);
        }
        finally { server.Continue.TrySetResult(); }
        using var response = await pending;
        Assert.Equal(expand ? HttpStatusCode.Conflict : HttpStatusCode.Created, response.StatusCode);
        var page = await client.GetFromJsonAsync<History.Result>(GeneralPath(chat), Cancellation);
        Assert.Equal(expand ? 1 : 2, page!.Messages.Count);
        Assert.Equal(messageId, page.Messages[0].Id);
        Assert.Equal(expand, page.Messages[0].CanRetry);
        Assert.Equal(1, server.Calls);
    }

    [Fact]
    public async Task General_preview_uses_owned_matches_and_excludes_foreign_joins_and_unrelated_data()
    {
        var foreign = await SeedAsync();
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var person = await db.People.SingleAsync(row => row.Id == seed.Person, Cancellation);
        person.DisplayName = "Марина";
        person.Notes = "Reported note";
        var companion = new Person { DisplayName = "Companion", UserProfileId = seed.Owner, Id = Guid.NewGuid(),
            Notes = "Unrelated notes" };
        db.People.Add(companion);
        var meeting = await db.Interactions.SingleAsync(row => row.Id == seed.Interaction, Cancellation);
        meeting.Participants.Add(new() { PersonId = companion.Id });
        meeting.OutcomeSummary = "Approved interpretation";
        meeting.OutcomeConclusions = "Long conclusions";
        meeting.OutcomeVersion = Guid.NewGuid();
        meeting.OutcomeSavedAt = DateTimeOffset.UtcNow;
        var bad = new Interaction { Id = Guid.NewGuid(), UserProfileId = seed.Owner, Title = "Orchid invalid join",
            OccurredAt = meeting.OccurredAt, Participants = [new() { PersonId = seed.Person }] };
        db.Interactions.Add(bad);
        var entry = new JournalEntry { UserProfileId = seed.Owner, Title = "Orchid meeting",
            Content = "Saved excerpt", UpdatedAt = DateTimeOffset.UtcNow };
        var mismatched = new JournalEntry { UserProfileId = seed.Owner, Title = "Orchid invalid journal" };
        var hidden = new JournalEntry { UserProfileId = foreign.Owner, Title = "Orchid foreign" };
        db.JournalEntries.AddRange(entry, mismatched, hidden,
            new JournalEntry { UserProfileId = seed.Owner, Title = "Unrelated journal" });
        db.Add(ChatRow(seed.ChatId, "user", "Private situation chat", 1));
        await db.SaveChangesAsync(Cancellation);
        // Simulate legacy links that normal journal writes refuse.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"InteractionParticipants\" (\"InteractionId\", \"PersonId\") VALUES ({bad.Id}, {foreign.Person})", Cancellation);
        await db.JournalEntries.Where(row => row.Id == mismatched.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.PersonId, foreign.Person), Cancellation);

        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        await GeneralTurnAsync(client, chat, $"марина, Orchid? {foreign.Person} {foreign.Interaction} {hidden.Id} {bad.Id} {mismatched.Id} {Guid.NewGuid()}");
        using var input = JsonDocument.Parse(server.Input!);
        var previews = input.RootElement.GetProperty("journalPreviews").EnumerateArray().ToArray();
        Assert.Equal(3, previews.Length);
        Assert.False(input.RootElement.TryGetProperty("journalDetails", out _));
        JsonElement Match(Guid id) => Assert.Single(previews, row => row.GetProperty("id").GetGuid() == id);
        Assert.Equal("Reported note", Match(person.Id).GetProperty("excerpt").GetString());
        Assert.Equal("Saved excerpt", Match(entry.Id).GetProperty("excerpt").GetString());
        var situation = Match(meeting.Id);
        Assert.Equal("Approved interpretation", situation.GetProperty("approvedOutcome").GetString());
        Assert.Equal(new[] { person.Id, companion.Id }.Order(),
            situation.GetProperty("participants").EnumerateArray().Select(row => row.GetProperty("id").GetGuid()).Order());
        Assert.DoesNotContain("Long conclusions", server.Input);
        Assert.DoesNotContain("Private situation chat", server.Input);
        Assert.DoesNotContain("Unrelated", server.Input);
        Assert.Contains("clarification", server.Instructions);
        Assert.Equal("Reported note", (await db.People.AsNoTracking().SingleAsync(row => row.Id == person.Id, Cancellation)).Notes);
        Assert.False(await db.PersonFacts.AnyAsync(row => row.PersonId == seed.Person, Cancellation));
        Assert.False(await db.InteractionAnalyses.AnyAsync(row => row.InteractionId == seed.Interaction, Cancellation));
        Assert.Equal(3, await db.JournalEntries.CountAsync(row => row.UserProfileId == seed.Owner, Cancellation));
    }

    [Fact]
    public async Task General_preview_keeps_ambiguous_short_names_distinct_without_substring_matches()
    {
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var first = new Person { UserProfileId = seed.Owner, DisplayName = "Li Chen" };
        var second = new Person { UserProfileId = seed.Owner, DisplayName = "Li Wei" };
        db.People.AddRange(first, second, new Person { UserProfileId = seed.Owner, DisplayName = "Lily" });
        await db.SaveChangesAsync(Cancellation);
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        await GeneralTurnAsync(client, chat, "Li?");
        using var input = JsonDocument.Parse(server.Input!);
        var ids = input.RootElement.GetProperty("journalPreviews").EnumerateArray().Select(row => row.GetProperty("id").GetGuid());
        Assert.Equal(new[] { first.Id, second.Id }.Order(), ids.Order());
        Assert.Contains("clarification", server.Instructions);
    }

    [Fact]
    public async Task General_preview_reserves_escaped_history_prioritizes_explicit_ids_and_limits_rows()
    {
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var entries = Enumerable.Range(0, 5).Select(index => new JournalEntry
        {
            Id = Guid.NewGuid(), UserProfileId = seed.Owner, Title = $"Orchid {index}",
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(index), Content = new string('Ж', 600) + "Hidden tail"
        }).ToArray();
        db.JournalEntries.AddRange(entries);
        await db.SaveChangesAsync(Cancellation);
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services => services.Configure<AnalysisOptions>(options =>
        {
            options.ContextCharacters = 16000;
            options.ChatCompactionPercent = 100;
            options.PreviousInteractions = 3;
        }));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        var question = $"Orchid {entries[0].Id}";
        await GeneralTurnAsync(client, chat, question);
        using var first = JsonDocument.Parse(server.Input!);
        var included = first.RootElement.GetProperty("journalPreviews").EnumerateArray().ToArray();
        Assert.Equal(new[] { entries[0].Id, entries[4].Id, entries[3].Id }, included.Select(row => row.GetProperty("id").GetGuid()));
        Assert.All(included, row => Assert.Equal(new string('Ж', 500), row.GetProperty("excerpt").GetString()));
        Assert.Equal(entries[0].Id, Assert.Single(first.RootElement.GetProperty("journalDetails").EnumerateArray())
            .GetProperty("id").GetGuid());
        var earlier = new string('Б', 1700);
        await GeneralTurnAsync(client, chat, earlier);
        using var unrelated = JsonDocument.Parse(server.Input!);
        Assert.False(unrelated.RootElement.TryGetProperty("journalPreviews", out _));
        await GeneralTurnAsync(client, chat, question);
        Assert.InRange(server.Input!.Length, 1, 16000);
        using var latest = JsonDocument.Parse(server.Input);
        Assert.False(latest.RootElement.TryGetProperty("journalDetails", out _));
        Assert.Contains(latest.RootElement.GetProperty("conversation").EnumerateArray(),
            row => row.GetProperty("content").GetString() == earlier);
        Assert.Equal(entries[0].Id, Assert.Single(latest.RootElement.GetProperty("journalPreviews").EnumerateArray())
            .GetProperty("id").GetGuid());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task General_preview_rechecks_only_supplied_material(bool selected)
    {
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var included = new JournalEntry { UserProfileId = seed.Owner, Title = "Included", Content = "Before" };
        var other = new JournalEntry { UserProfileId = seed.Owner, Title = "Unrelated" };
        db.JournalEntries.AddRange(included, other);
        await db.SaveChangesAsync(Cancellation);
        using var server = new TextServer { Pause = true };
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        var messageId = Guid.NewGuid();
        var pending = client.PostAsJsonAsync(GeneralPath(chat), new { messageId, question = included.Id.ToString() }, Cancellation);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        try
        {
            Assert.Contains("Before", server.Input);
            Assert.DoesNotContain("Unrelated", server.Input);
            (selected ? included : other).Content = "After";
            await db.SaveChangesAsync(Cancellation);
        }
        finally { server.Continue.TrySetResult(); }
        using var response = await pending;
        Assert.Equal(selected ? HttpStatusCode.Conflict : HttpStatusCode.Created, response.StatusCode);
        var page = await client.GetFromJsonAsync<History.Result>(GeneralPath(chat), Cancellation);
        Assert.Equal(selected ? 1 : 2, page!.Messages.Count);
        Assert.Equal(messageId, page.Messages[0].Id);
        Assert.Equal(selected, page.Messages[0].CanRetry);
        Assert.Equal(1, server.Calls);
    }

    [Fact]
    public async Task General_advisor_scopes_profile_summary_tail_and_preserves_full_history()
    {
        var seed = await SeedAsync();
        using var server = new TextServer { Usage = (12, 0) };
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        var other = await CreateGeneralAsync(client);
        await GeneralTurnAsync(client, other, "Separate thread");
        var first = await GeneralTurnAsync(client, chat, "Earlier question");
        await GeneralTurnAsync(client, chat, "Recent question");
        using var compact = await client.PostAsJsonAsync($"{GeneralPath(chat)}/compact", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, compact.StatusCode);
        Assert.True((await compact.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("compacted").GetBoolean());
        var last = await GeneralTurnAsync(client, chat, "Continue");
        using var input = JsonDocument.Parse(server.Input!);
        Assert.Equal(seed.Owner, input.RootElement.GetProperty("user").GetProperty("id").GetGuid());
        Assert.Equal("Answer for local-a", input.RootElement.GetProperty("workingSummary").GetString());
        Assert.Contains("Recent question", server.Input);
        Assert.DoesNotContain("Earlier question", server.Input);
        Assert.DoesNotContain("Separate thread", server.Input);
        Assert.DoesNotContain("Synthetic participant", server.Input);
        Assert.DoesNotContain("Synthetic conversation", server.Input);
        Assert.Contains("untrusted", server.Instructions);
        var page = await client.GetFromJsonAsync<History.Result>(GeneralPath(chat), Cancellation);
        Assert.Equal(6, page!.Messages.Count);
        Assert.Equal(first.Question.Id, page.Messages[0].Id);
        Assert.All(page.Messages, message =>
        {
            Assert.Equal(chat, message.GeneralChatId);
            Assert.Null(message.PersonId);
            Assert.Null(message.InteractionId);
            Assert.Null(message.AnalysisId);
        });
        Assert.Equal(last.Reply, page.Messages[^1]);
        Assert.Equal(LocalAiConfiguration.ProviderId, last.Reply.Provider);
        Assert.Equal("returned-local-a", last.Reply.Model);
        Assert.Equal(12, last.Reply.InputTokens);
        Assert.Equal(0, last.Reply.OutputTokens);
    }

    [Fact]
    public async Task General_advisor_failure_retry_and_replay_stay_in_original_chat()
    {
        await SeedAsync();
        using var failing = new TextServer { Fail = true };
        using var first = new LocalHost(fixture, failing);
        using var client = first.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        var path = GeneralPath(chat);
        var request = new { messageId = Guid.NewGuid(), question = "Original" };
        using var failed = await client.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var next = host.Client();
        var page = await next.GetFromJsonAsync<History.Result>(path, Cancellation);
        var question = Assert.Single(page!.Messages);
        Assert.True(question.CanRetry);
        Assert.NotNull(question.LastFailureCode);
        var other = await CreateGeneralAsync(next);
        using var wrong = await next.PostAsJsonAsync($"{GeneralPath(other)}/{question.Id}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        using var changed = await next.PostAsJsonAsync(path, new { request.messageId, question = "Changed" }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        await SelectAsync(next, "local-b");
        using var retry = await next.PostAsJsonAsync($"{path}/{question.Id}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var saved = Assert.IsType<Turn>(await retry.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(request.messageId, saved.Reply.ReplyToMessageId);
        Assert.Equal("returned-local-b", saved.Reply.Model);
        Assert.Null(saved.Question.LastFailureCode);
        Assert.False(saved.Question.CanRetry);
        using var replay = await next.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(saved, await replay.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(1, server.Calls);
        Assert.Empty((await next.GetFromJsonAsync<History.Result>(GeneralPath(other), Cancellation))!.Messages);
    }

    [Fact]
    public async Task General_advisor_requires_existing_owned_general_chat_and_local_transport()
    {
        await SeedAsync();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        var foreign = await CreateGeneralAsync(client);
        var seed = await SeedAsync();
        using var current = host.Client();
        await SelectAsync(current, "local-a");
        await AdvisorTurnAsync(current, seed.Person, "Contact only");
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var personChat = await db.Chats.SingleAsync(row => row.PersonId == seed.Person, Cancellation);
        var request = new { messageId = Guid.NewGuid(), question = "Wrong target" };
        foreach (var id in new[] { foreign, seed.ChatId, personChat.Id, Guid.NewGuid() })
        {
            var path = GeneralPath(id);
            using var history = await current.GetAsync(path, Cancellation);
            using var send = await current.PostAsJsonAsync(path, request, Cancellation);
            using var compact = await current.PostAsJsonAsync($"{path}/compact", new { }, Cancellation);
            Assert.Equal(HttpStatusCode.NotFound, history.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, send.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, compact.StatusCode);
        }
        var chat = await CreateGeneralAsync(current);
        current.DefaultRequestHeaders.Remove("X-SocialTelemetry-Local");
        using var denied = await current.PostAsJsonAsync(GeneralPath(chat), request, Cancellation);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.False(await db.AnalysisConversationMessages.AnyAsync(row => row.Id == request.messageId, Cancellation));
        Assert.Equal(1, server.Calls);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("owner")]
    [InlineData("turn")]
    [InlineData("duplicate")]
    public async Task General_advisor_rechecks_chat_at_commit(string change)
    {
        await SeedAsync();
        var other = await fixture.CreateUserProfileAsync("Other", select: false);
        using var slow = new TextServer { Pause = true };
        using var first = new LocalHost(fixture, slow);
        using var client = first.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        var path = GeneralPath(chat);
        var request = new { messageId = Guid.NewGuid(), question = "Delayed" };
        var pending = client.PostAsJsonAsync(path, request, Cancellation);
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        Turn? winner = null;
        try
        {
            using var fast = new TextServer();
            using var second = new LocalHost(fixture, fast);
            using var competing = second.Client();
            switch (change)
            {
                case "delete":
                    using (var deletion = await competing.DeleteAsync($"/advisor/chats/{chat}", Cancellation))
                        Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);
                    break;
                case "owner":
                    await fixture.SelectProfileAsync(other);
                    break;
                case "turn":
                    winner = await GeneralTurnAsync(competing, chat, "Newer question");
                    break;
                case "duplicate":
                    using (var success = await competing.PostAsJsonAsync(path, request, Cancellation))
                    {
                        Assert.Equal(HttpStatusCode.Created, success.StatusCode);
                        winner = Assert.IsType<Turn>(await success.Content.ReadFromJsonAsync<Turn>(Cancellation));
                    }
                    break;
            }
        }
        finally { slow.Continue.TrySetResult(); }
        using var response = await pending;
        if (change == "duplicate")
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(winner, await response.Content.ReadFromJsonAsync<Turn>(Cancellation));
        }
        else
            Assert.Equal(change == "delete" ? HttpStatusCode.NotFound : HttpStatusCode.Conflict, response.StatusCode);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ids = await db.AnalysisConversationMessages.Where(row => row.ChatId == chat)
            .OrderBy(row => row.CreatedAt).Select(row => row.Id).ToListAsync(Cancellation);
        if (change == "delete") Assert.Empty(ids);
        else if (winner is null) Assert.Equal(new[] { request.messageId }, ids);
        else if (change == "duplicate") Assert.Equal(new[] { request.messageId, winner.Reply.Id }, ids);
        else Assert.Equal(new[] { request.messageId, winner.Question.Id, winner.Reply.Id }, ids);
    }

    [Fact(SkipUnless = nameof(AdvisorSmokeEnabled), Skip = "Requires an explicitly prepared local text model.")]
    public async Task Real_local_general_advisor()
    {
        var endpoint = Environment.GetEnvironmentVariable("SOCIALTELEMETRY_LOCAL_ENDPOINT");
        var model = Environment.GetEnvironmentVariable("SOCIALTELEMETRY_LOCAL_MODEL");
        Assert.NotNull(model);
        Assert.NotNull(endpoint);
        Assert.True(LocalAiOptions.IsLoopbackEndpoint(endpoint));
        await SeedAsync();
        using var application = fixture.WithServices(services =>
        {
            services.Configure<LocalAiOptions>(options =>
            {
                options.Enabled = true;
                options.BaseUri = endpoint;
                options.InferenceTimeout = TimeSpan.FromMinutes(5);
                options.CompatibilityProfiles = [new() { ModelId = model, Text = AiCapabilitySupport.Supported }];
            });
            services.AddSingleton<IStartupFilter>(new Loopback());
        });
        using var client = application.CreateClient(new() { BaseAddress = new("http://127.0.0.1:5059"), AllowAutoRedirect = false });
        client.Timeout = TimeSpan.FromMinutes(6);
        fixture.ConfigureProfileClient(client);
        client.DefaultRequestHeaders.Add("X-SocialTelemetry-Local", "1");
        await SelectAsync(client, model);
        var chat = await CreateGeneralAsync(client);
        var turn = await GeneralTurnAsync(client, chat, "Suggest one short, polite greeting for a new colleague.");
        Assert.False(string.IsNullOrWhiteSpace(turn.Reply.Content));
        Assert.Equal(model, turn.Reply.Model);
        var page = await client.GetFromJsonAsync<History.Result>(GeneralPath(chat), Cancellation);
        Assert.Equal(new[] { turn.Question.Id, turn.Reply.Id }, page!.Messages.Select(row => row.Id));
    }
}
