using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Interactions.Outcome;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Infrastructure.AI;
using SocialTelemetry.Infrastructure.Persistence;
using Detail = SocialTelemetry.Api.Features.Interactions.GetById.Response;
using Draft = SocialTelemetry.Application.Features.Interactions.Outcome.Draft;
using Save = SocialTelemetry.Application.Features.Interactions.Outcome.Save;

namespace SocialTelemetry.Tests.Infrastructure.AI;

public abstract partial class LocalAiIntegrationTestsContract<TFixture>
{
    [Fact]
    public async Task Outcome_draft_and_revision_use_only_current_situation_without_writing_to_journal()
    {
        var seed = await SeedAsync();
        var path = $"/interactions/{seed.Interaction}/outcome/draft";
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var other = Guid.NewGuid();
        database.Interactions.Add(new() { Id = other, UserProfileId = seed.Owner, Title = "Unrelated situation",
            Participants = [new InteractionParticipant { PersonId = seed.Person }] });
        await database.SaveChangesAsync(Cancellation);
        database.AddRange(ChatRow(await SituationChatAsync(database, other), "user", "Different chat", 4),
            ChatRow(seed.ChatId, "user", "Last detail", 3),
            ChatRow(seed.ChatId, "assistant", "Earlier guess", 2),
            ChatRow(seed.ChatId, "user", "Outside tail", 1));
        await database.SaveChangesAsync(Cancellation);
        using var server = new OutcomeServer();
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<AnalysisOptions>(options => options.HistoryPageSize = 2));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await UploadAsync(client, seed.Interaction, AttachmentType.Text);
        using var response = await client.PostAsJsonAsync(path, new { }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var draft = Assert.IsType<Draft.Result>(await response.Content.ReadFromJsonAsync<Draft.Result>(Cancellation));
        Assert.Equal("Brief", draft.Summary);
        Assert.Equal("Initial conclusions", draft.Conclusions);
        Assert.Equal(LocalAiConfiguration.ProviderId, draft.Provider);
        Assert.Equal("returned-local-a", draft.Model);
        Assert.Contains("Last detail", server.Input);
        Assert.Contains("Earlier guess", server.Input);
        Assert.DoesNotContain("Outside tail", server.Input);
        Assert.DoesNotContain("Unrelated situation", server.Input);
        Assert.DoesNotContain("Different chat", server.Input);
        Assert.DoesNotContain("Selected note", server.Input);
        Assert.DoesNotContain("Last detail", server.Instructions);
        await AssertNoOutcomeAsync(seed);

        var analysisId = await AddAnalysisAsync(seed);
        var original = await database.InteractionAnalyses.AsNoTracking().SingleAsync(row => row.Id == analysisId, Cancellation);
        await SelectAsync(client, "local-b");
        server.Output = """{"summary":"Revised","conclusions":"Revised conclusions"}""";
        using var revision = await client.PostAsJsonAsync(path, new
        {
            previousDraft = new { draft.Summary, conclusions = "My edits" }, revisionInstruction = "Keep it short"
        }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, revision.StatusCode);
        var revised = Assert.IsType<Draft.Result>(await revision.Content.ReadFromJsonAsync<Draft.Result>(Cancellation));
        Assert.Equal("returned-local-b", revised.Model);
        Assert.Equal("Revised", revised.Summary);
        Assert.Contains("My edits", server.Input);
        Assert.Contains("Keep it short", server.Input);
        Assert.DoesNotContain("Keep it short", server.Instructions);
        Assert.Contains("Original summary", server.Input);
        Assert.DoesNotContain("Prior observation", server.Input);
        Assert.Contains("hypotheses", server.Instructions);
        Assert.Equal(2, server.Calls);
        await AssertNoOutcomeAsync(seed, 1);
        Assert.Equal(original.ResultJson, (await database.InteractionAnalyses.AsNoTracking()
            .SingleAsync(row => row.Id == analysisId, Cancellation)).ResultJson);
        Assert.Equal(3, await database.AnalysisConversationMessages.CountAsync(row => row.ChatId == seed.ChatId, Cancellation));
    }

    [Fact]
    public async Task Outcome_explicit_save_survives_ordinary_edits_and_only_one_versioned_replacement_wins()
    {
        var seed = await SeedAsync();
        var path = $"/interactions/{seed.Interaction}";
        using var server = new OutcomeServer();
        using var host = new LocalHost(fixture, server);
        using var second = new LocalHost(fixture, server);
        using var client = host.Client();
        using var contender = second.Client();
        using var created = await client.PutAsJsonAsync(path + "/outcome",
            new { summary = "  My summary ", conclusions = " Approved edit " }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var saved = Assert.IsType<ApprovedOutcome>(await created.Content.ReadFromJsonAsync<ApprovedOutcome>(Cancellation));
        Assert.Equal(seed.Interaction, saved.InteractionId);
        Assert.NotEqual(Guid.Empty, saved.Version);
        Assert.Equal("My summary", saved.Summary);
        Assert.Equal("Approved edit", saved.Conclusions);
        using var updated = await client.PutAsJsonAsync(path,
            new { title = "Updated", description = "New details", participantIds = new[] { seed.Person } }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        database.Add(ChatRow(seed.ChatId, "user", "Another detail", 1));
        await database.SaveChangesAsync(Cancellation);
        var card = Assert.IsType<Detail>(await contender.GetFromJsonAsync<Detail>(path, Cancellation));
        Assert.Equal("Updated", card.Title);
        Assert.Equal(saved.Summary, card.OutcomeSummary);
        Assert.Equal(saved.Conclusions, card.OutcomeConclusions);
        Assert.Equal(saved.SavedAt, card.OutcomeSavedAt);
        Assert.Equal(saved.Version, card.OutcomeVersion);
        var list = await client.GetFromJsonAsync<JsonElement>($"/people/{seed.Person}/interactions", Cancellation);
        Assert.Equal(saved.Summary, list.GetProperty("interactions")[0].GetProperty("outcomeSummary").GetString());

        using var missing = await client.PutAsJsonAsync(path + "/outcome", new { summary = "New", conclusions = "New" }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        var first = client.PutAsJsonAsync(path + "/outcome",
            new { summary = "First", conclusions = "One", expectedVersion = saved.Version }, Cancellation);
        var other = contender.PutAsJsonAsync(path + "/outcome",
            new { summary = "Second", conclusions = "Two", expectedVersion = saved.Version }, Cancellation);
        var responses = await Task.WhenAll(first, other);
        using var winner = Assert.Single(responses, item => item.StatusCode == HttpStatusCode.OK);
        using var stale = Assert.Single(responses, item => item.StatusCode == HttpStatusCode.Conflict);
        var replacement = Assert.IsType<ApprovedOutcome>(await winner.Content.ReadFromJsonAsync<ApprovedOutcome>(Cancellation));
        Assert.NotEqual(saved.Version, replacement.Version);
        var current = Assert.IsType<Detail>(await client.GetFromJsonAsync<Detail>(path, Cancellation));
        Assert.Equal(replacement.Version, current.OutcomeVersion);
        Assert.Equal(replacement.Summary, current.OutcomeSummary);
        Assert.Equal(replacement.Conclusions, current.OutcomeConclusions);
        Assert.Equal(0, server.Calls);
        Assert.False(await database.PersonFacts.AnyAsync(row => row.PersonId == seed.Person, Cancellation));
        Assert.False(await database.InteractionAnalyses.AnyAsync(row => row.InteractionId == seed.Interaction, Cancellation));
    }

    [Fact]
    public async Task Outcome_save_preserves_pending_title_edited_during_protected_read()
    {
        var seed = await SeedAsync();
        var gate = new OutcomeReadGate();
        using var host = fixture.WithServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(gate)));
        await using var scope = host.Services.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, seed.Owner);
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var interaction = await database.Interactions.SingleAsync(row => row.Id == seed.Interaction, Cancellation);
        var title = database.Entry(interaction).Property(row => row.Title);
        var original = interaction.Title;
        var save = scope.ServiceProvider.GetRequiredService<Save.Scenario>();
        gate.Target = database;
        var pending = save.ExecuteAsync(seed.Interaction, "Summary", "Conclusions", null, Cancellation);
        try
        {
            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
            interaction.Title = "Pending edit";
        }
        finally { gate.Release.TrySetResult(); }

        await Assert.ThrowsAsync<ConflictException>(() => pending);
        Assert.Null(database.Database.CurrentTransaction);
        Assert.Equal("Pending edit", title.CurrentValue);
        Assert.Equal(original, title.OriginalValue);
        Assert.True(title.IsModified);
        Assert.Equal(EntityState.Modified, database.Entry(interaction).State);
        await AssertNoOutcomeAsync(seed);

        await using var fresh = host.Services.CreateAsyncScope();
        await BindAsync(fresh.ServiceProvider, seed.Owner);
        var current = fresh.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await current.Interactions.AsNoTracking().SingleAsync(row => row.Id == seed.Interaction, Cancellation);
        Assert.Equal(original, stored.Title);
        var saved = await fresh.ServiceProvider.GetRequiredService<Save.Scenario>()
            .ExecuteAsync(seed.Interaction, "Fresh", "Approved", null, Cancellation);
        var approved = await current.Interactions.AsNoTracking().SingleAsync(row => row.Id == seed.Interaction, Cancellation);
        Assert.Equal(saved.Version, approved.OutcomeVersion);
        Assert.Equal("Fresh", approved.OutcomeSummary);
        Assert.Equal("Approved", approved.OutcomeConclusions);
        Assert.Equal(original, approved.Title);
    }

    [Fact]
    public async Task Outcome_clean_retained_interaction_accepts_current_durable_version()
    {
        var seed = await SeedAsync();
        await using var retained = fixture.CreateAsyncScope();
        await BindAsync(retained.ServiceProvider, seed.Owner);
        var database = retained.ServiceProvider.GetRequiredService<AppDbContext>();
        var tracked = await database.Interactions.SingleAsync(row => row.Id == seed.Interaction, Cancellation);
        await using var writer = fixture.CreateAsyncScope();
        await BindAsync(writer.ServiceProvider, seed.Owner);
        var first = await writer.ServiceProvider.GetRequiredService<Save.Scenario>()
            .ExecuteAsync(seed.Interaction, "First", "Initial", null, Cancellation);
        Assert.Null(tracked.OutcomeVersion);

        var replacement = await retained.ServiceProvider.GetRequiredService<Save.Scenario>()
            .ExecuteAsync(seed.Interaction, "Second", "Revised", first.Version, Cancellation);

        Assert.NotEqual(first.Version, replacement.Version);
        Assert.Equal(replacement.Version, tracked.OutcomeVersion);
        Assert.Equal(replacement.Version, database.Entry(tracked).Property(row => row.OutcomeVersion).OriginalValue);
        Assert.False(database.ChangeTracker.HasChanges());
        var stored = await database.Interactions.AsNoTracking().SingleAsync(row => row.Id == seed.Interaction, Cancellation);
        Assert.Equal(replacement.Version, stored.OutcomeVersion);
        Assert.Equal("Second", stored.OutcomeSummary);
        Assert.Equal("Revised", stored.OutcomeConclusions);
    }

    private sealed class OutcomeReadGate : DbCommandInterceptor
    {
        public AppDbContext? Target { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Target is not null && eventData.Context == Target && command.Transaction is not null &&
                command.CommandText.Contains(nameof(Interaction.OutcomeVersion), StringComparison.Ordinal))
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Outcome_refuses_foreign_targets_missing_admission_and_invalid_text_or_attribution()
    {
        var foreign = await SeedAsync();
        var seed = await SeedAsync();
        using var server = new OutcomeServer();
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<AnalysisOptions>(options => options.OutcomeSummaryCharacters = 10));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        foreach (var id in new[] { foreign.Interaction, Guid.NewGuid() })
        {
            using var draft = await client.PostAsJsonAsync($"/interactions/{id}/outcome/draft", new { }, Cancellation);
            using var save = await client.PutAsJsonAsync($"/interactions/{id}/outcome", new { summary = "OK", conclusions = "OK" }, Cancellation);
            Assert.Equal(HttpStatusCode.NotFound, draft.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, save.StatusCode);
        }
        var path = $"/interactions/{seed.Interaction}/outcome";
        foreach (var payload in new object[] { new { summary = " ", conclusions = "OK" },
            new { summary = "12345678901", conclusions = "OK" }, new { summary = "OK", conclusions = "OK", provider = "forged" } })
        {
            using var invalid = await client.PutAsJsonAsync(path, payload, Cancellation);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var incomplete = await client.PostAsJsonAsync(path + "/draft", new { revisionInstruction = "Edit" }, Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
        await using var scope = host.Application.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<LocalProfileOperation>().Bind(new(seed.Owner, Guid.NewGuid()), Cancellation);
        await Assert.ThrowsAsync<LocalAccessException>(() =>
            services.GetRequiredService<Draft.Scenario>().ExecuteAsync(seed.Interaction, null, null, Cancellation));
        await Assert.ThrowsAsync<LocalAccessException>(() =>
            services.GetRequiredService<Save.Scenario>().ExecuteAsync(seed.Interaction, "OK", "OK", null, Cancellation));
        Assert.Equal(0, server.Calls);
        await AssertNoOutcomeAsync(seed);
        await AssertNoOutcomeAsync(foreign);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("extra")]
    [InlineData("blank")]
    [InlineData("oversize")]
    [InlineData("duplicate")]
    [InlineData("surrogate")]
    public async Task Outcome_provider_errors_do_not_create_journal_entries(string fault)
    {
        var seed = await SeedAsync();
        using var server = new OutcomeServer { Output = fault switch
        {
            "extra" => """{"summary":"OK","conclusions":"OK","fact":"forged"}""",
            "blank" => """{"summary":"OK","conclusions":" "}""",
            "oversize" => """{"summary":"12345678901","conclusions":"OK"}""",
            "duplicate" => """{"summary":"OK","summary":"Other","conclusions":"OK"}""",
            "surrogate" => """{"summary":"\uD800","conclusions":"OK"}""",
            _ => null
        }};
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<AnalysisOptions>(options => options.OutcomeSummaryCharacters = 10));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        using var response = await client.PostAsJsonAsync($"/interactions/{seed.Interaction}/outcome/draft", new { }, Cancellation);
        Assert.Equal(fault == "unavailable" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway, response.StatusCode);
        var error = await response.Content.ReadAsStringAsync(Cancellation);
        Assert.DoesNotContain("forged", error);
        if (fault == "surrogate") Assert.Contains("InvalidStructuredResponse", error);
        Assert.Equal(1, server.Calls);
        await AssertNoOutcomeAsync(seed);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("chat")]
    [InlineData("analysis")]
    public async Task Outcome_late_draft_is_refused_after_change(string change)
    {
        var seed = await SeedAsync();
        using var server = new OutcomeServer { Pause = true };
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var pending = client.PostAsJsonAsync($"/interactions/{seed.Interaction}/outcome/draft", new { }, Cancellation);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        try
        {
            if (change == "model") await SelectAsync(client, "local-b");
            else if (change == "analysis") await AddAnalysisAsync(seed);
            else
            {
                await using var scope = fixture.CreateAsyncScope();
                var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                database.Add(ChatRow(seed.ChatId, "user", "Later correction", 1));
                await database.SaveChangesAsync(Cancellation);
            }
        }
        finally { server.Continue.TrySetResult(); }
        using var response = await pending;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain("Initial conclusions", await response.Content.ReadAsStringAsync(Cancellation));
        await AssertNoOutcomeAsync(seed, change == "analysis" ? 1 : 0);
    }

    private async Task AssertNoOutcomeAsync(Seed seed, int historical = 0)
    {
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var interaction = await database.Interactions.AsNoTracking().SingleAsync(row => row.Id == seed.Interaction, Cancellation);
        Assert.Null(interaction.OutcomeSummary);
        Assert.Null(interaction.OutcomeConclusions);
        Assert.Null(interaction.OutcomeVersion);
        Assert.Null(interaction.OutcomeSavedAt);
        Assert.Equal(historical, await database.InteractionAnalyses.CountAsync(row => row.InteractionId == seed.Interaction, Cancellation));
        Assert.Equal(historical, await database.SuggestedProfileUpdates.CountAsync(row => row.PersonId == seed.Person, Cancellation));
        Assert.False(await database.PersonFacts.AnyAsync(row => row.PersonId == seed.Person, Cancellation));
    }

    private sealed class OutcomeServer : HttpMessageHandler
    {
        public string? Output { get; set; } = """{"summary":"Brief","conclusions":"Initial conclusions"}""";
        public bool Pause { get; init; }
        public int Calls { get; private set; }
        public string? Input { get; private set; }
        public string? Instructions { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"local-a"},{"id":"local-b"}]}""") };
            Calls++;
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var body = payload.RootElement;
            Assert.Equal("situation_outcome", body.GetProperty("response_format").GetProperty("json_schema").GetProperty("name").GetString());
            var messages = body.GetProperty("messages");
            Instructions = messages[0].GetProperty("content").GetString();
            var part = Assert.Single(messages[1].GetProperty("content").EnumerateArray());
            Input = part.GetProperty("text").GetString();
            Started.TrySetResult();
            if (Pause) await Continue.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
            if (Output is null) return new(HttpStatusCode.ServiceUnavailable);
            var model = body.GetProperty("model").GetString();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
            {
                model = $"returned-{model}",
                choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = Output } } }
            }) };
        }
    }
}
