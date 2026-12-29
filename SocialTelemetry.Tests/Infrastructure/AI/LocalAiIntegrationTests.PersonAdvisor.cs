using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Contracts.Profiles;
using SendMessage = SocialTelemetry.Application.Features.Analysis.FollowUp.Send.Scenario;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.People;
using SocialTelemetry.Infrastructure.AI;
using SocialTelemetry.Infrastructure.Persistence;
using History = SocialTelemetry.Application.Features.Analysis.FollowUp.GetMessages;

namespace SocialTelemetry.Tests.Infrastructure.AI;

public abstract partial class LocalAiIntegrationTestsContract<TFixture>
{
    private static string AdvisorPath(Guid person) => $"/people/{person}/messages";

    private static async Task<Turn> AdvisorTurnAsync(HttpClient client, Guid person, string question,
        params Guid[] references)
    {
        using var response = await client.PostAsJsonAsync(AdvisorPath(person),
            new { messageId = Guid.NewGuid(), question, interactionIds = references }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return Assert.IsType<Turn>(await response.Content.ReadFromJsonAsync<Turn>(Cancellation));
    }

    [Fact]
    public async Task Person_advisor_prioritizes_explicit_group_and_preserves_verified_links_on_reopen()
    {
        var seed = await SeedAsync();
        var path = AdvisorPath(seed.Person);
        var companion = Guid.NewGuid();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var person = await db.People.SingleAsync(row => row.Id == seed.Person, Cancellation);
        person.Notes = "Selected notes";
        db.PersonFacts.Add(new() { Id = Guid.NewGuid(), PersonId = seed.Person, Value = "Known fact" });
        db.PersonInferences.Add(new() { Id = Guid.NewGuid(), PersonId = seed.Person, Value = "Hypothesis",
            SourceInteractionId = seed.Interaction, Confidence = 0.5m });
        db.People.Add(new Person { Id = companion, UserProfileId = seed.Owner, DisplayName = "Team member", Notes = "Private companion" });
        var meeting = await db.Interactions.SingleAsync(row => row.Id == seed.Interaction, Cancellation);
        meeting.OutcomeSummary = "Approved summary";
        meeting.OutcomeConclusions = "Approved conclusions";
        meeting.OutcomeVersion = Guid.NewGuid();
        meeting.OutcomeSavedAt = DateTimeOffset.UtcNow;
        meeting.Participants.Add(new() { PersonId = companion });
        db.Interactions.Add(new Interaction { Id = Guid.NewGuid(), Title = "Newer excluded", UserProfileId = seed.Owner,
            OccurredAt = meeting.OccurredAt.AddDays(1), Participants = [new() { PersonId = seed.Person }] });
        db.Add(ChatRow(seed.ChatId, "user", "Private situation chat", 1));
        db.InteractionAttachments.Add(new() { Id = Guid.NewGuid(), InteractionId = seed.Interaction, TextContent = "Private file" });
        await db.SaveChangesAsync(Cancellation);
        await AddAnalysisAsync(seed);

        using var server = new TextServer { FirstAnswer = $"Discuss [situation:{seed.Interaction}]", Usage = (120, 0) };
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<AnalysisOptions>(options => options.PreviousInteractions = 1));
        using var client = host.Client();
        var empty = await client.GetFromJsonAsync<History.Result>(path, Cancellation);
        Assert.Empty(empty!.Messages);
        Assert.False(await db.Chats.AnyAsync(row => row.PersonId == seed.Person, Cancellation));
        await SelectAsync(client, "local-a");
        var turn = await AdvisorTurnAsync(client, seed.Person, "Group?", seed.Interaction);
        Assert.Equal(seed.Person, turn.Question.PersonId);
        Assert.Null(turn.Question.AnalysisId);
        Assert.Null(turn.Reply.InteractionId);
        Assert.Null(turn.Reply.AnalysisId);
        Assert.Equal(turn.Question.Id, turn.Reply.ReplyToMessageId);
        Assert.Equal(LocalAiConfiguration.ProviderId, turn.Reply.Provider);
        Assert.Equal("returned-local-a", turn.Reply.Model);
        Assert.Equal(120, turn.Reply.InputTokens);
        Assert.Equal(0, turn.Reply.OutputTokens);
        Assert.Equal(seed.Interaction, Assert.Single(turn.Question.ReferencedInteractionIds!));
        Assert.Equal(seed.Interaction, Assert.Single(turn.Reply.ReferencedInteractionIds!));
        using var input = JsonDocument.Parse(server.Input!);
        var group = Assert.Single(input.RootElement.GetProperty("situations").EnumerateArray());
        Assert.Equal(seed.Interaction, group.GetProperty("id").GetGuid());
        Assert.Equal(2, group.GetProperty("participants").GetArrayLength());
        foreach (var text in new[] { "Selected notes", "Team member", "Known fact", "Hypothesis", "Approved summary", "Approved conclusions" })
            Assert.Contains(text, server.Input);
        foreach (var text in new[] { "Private companion", "Newer excluded", "Private file", "Private situation chat" })
            Assert.DoesNotContain(text, server.Input);

        using var reopened = new LocalHost(fixture, server);
        using var current = reopened.Client();
        var history = await current.GetFromJsonAsync<History.Result>(path, Cancellation);
        Assert.Equal(new[] { turn.Question.Id, turn.Reply.Id }, history!.Messages.Select(row => row.Id));
        Assert.All(history.Messages, row => Assert.Equal(seed.Interaction, Assert.Single(row.ReferencedInteractionIds!)));
        using var replay = await current.PostAsJsonAsync($"{path}/{turn.Question.Id}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var restored = await replay.Content.ReadFromJsonAsync<Turn>(Cancellation);
        Assert.Equal(turn.Reply.Id, restored!.Reply.Id);
        Assert.Equal(seed.Interaction, Assert.Single(restored.Reply.ReferencedInteractionIds!));
        Assert.Equal(1, server.Calls);
        Assert.Equal(2, await db.AnalysisConversationMessages.CountAsync(row => row.Chat.PersonId == seed.Person &&
            row.SelectedAttachmentIdsJson == null && row.InteractionAnalysisId == null, Cancellation));
        Assert.Equal("Selected notes", await db.People.Where(row => row.Id == seed.Person).Select(row => row.Notes).SingleAsync(Cancellation));
    }

    [Fact]
    public async Task Person_advisor_refuses_missing_foreign_unrelated_and_deleted_references_without_creating_chat()
    {
        var foreign = await SeedAsync();
        var own = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var other = new Person { Id = Guid.NewGuid(), UserProfileId = own.Owner, DisplayName = "Other" };
        var unrelated = new Interaction { Id = Guid.NewGuid(), Title = "Separate", UserProfileId = own.Owner,
            Participants = [new() { PersonId = other.Id }] };
        db.AddRange(other, unrelated);
        db.Remove(await db.Interactions.SingleAsync(row => row.Id == own.Interaction, Cancellation));
        await db.SaveChangesAsync(Cancellation);
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        using var denied = await client.GetAsync(AdvisorPath(foreign.Person), Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        foreach (var reference in new[] { foreign.Interaction, unrelated.Id, own.Interaction, Guid.NewGuid() })
        {
            using var response = await client.PostAsJsonAsync(AdvisorPath(own.Person),
                new { messageId = Guid.NewGuid(), question = "Why?", interactionIds = new[] { reference } }, Cancellation);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var foreignSend = await client.PostAsJsonAsync(AdvisorPath(foreign.Person),
            new { messageId = Guid.NewGuid(), question = "Ask" }, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, foreignSend.StatusCode);
        await using var direct = host.Application.Services.CreateAsyncScope();
        var services = direct.ServiceProvider;
        services.GetRequiredService<LocalProfileOperation>().Bind(new(own.Owner, Guid.NewGuid()), Cancellation);
        await Assert.ThrowsAsync<LocalAccessException>(() =>
            services.GetRequiredService<SendMessage>().AskPersonAsync(own.Person, Guid.NewGuid(), "Ask", null, Cancellation));
        Assert.Equal(0, server.Calls);
        Assert.False(await db.Chats.AnyAsync(row => row.PersonId == own.Person, Cancellation));
    }

    [Fact]
    public async Task Person_advisor_rejects_unsupplied_link_and_retries_same_question_with_current_model()
    {
        var foreign = await SeedAsync();
        var seed = await SeedAsync();
        var path = AdvisorPath(seed.Person);
        var request = new { messageId = Guid.NewGuid(), question = "Review", interactionIds = new[] { seed.Interaction } };
        using var server = new TextServer { FirstAnswer = $"See [situation:{foreign.Interaction}]" };
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        using var failure = await client.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.BadGateway, failure.StatusCode);
        Assert.DoesNotContain(foreign.Interaction.ToString(), await failure.Content.ReadAsStringAsync(Cancellation));
        var page = await client.GetFromJsonAsync<History.Result>(path, Cancellation);
        var question = Assert.Single(page!.Messages);
        Assert.True(question.CanRetry);
        Assert.Equal(request.messageId, question.Id);
        Assert.NotNull(question.LastFailureCode);
        using var changed = await client.PostAsJsonAsync(path, new { request.messageId, request.question }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        await SelectAsync(client, "local-b");
        using var success = await client.PostAsJsonAsync($"{path}/{question.Id}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, success.StatusCode);
        var turn = await success.Content.ReadFromJsonAsync<Turn>(Cancellation);
        Assert.Equal("returned-local-b", turn!.Reply.Model);
        Assert.Equal(question.Id, turn.Reply.ReplyToMessageId);
        Assert.Null(turn.Question.LastFailureCode);
        Assert.Empty(turn.Reply.ReferencedInteractionIds!);
        Assert.Equal(2, server.Calls);
    }

    [Theory]
    [InlineData("notes")]
    [InlineData("outcome")]
    [InlineData("delete")]
    [InlineData("model")]
    public async Task Person_advisor_rechecks_actual_sources_before_committing_reply(string change)
    {
        var seed = await SeedAsync();
        var path = AdvisorPath(seed.Person);
        var messageId = Guid.NewGuid();
        using var slow = new TextServer { Pause = true };
        using var host = new LocalHost(fixture, slow);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var pending = client.PostAsJsonAsync(path,
            new { messageId, question = "Advice?", interactionIds = new[] { seed.Interaction } }, Cancellation);
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        try
        {
            var meeting = await db.Interactions.SingleAsync(row => row.Id == seed.Interaction, Cancellation);
            switch (change)
            {
                case "notes": (await db.People.SingleAsync(row => row.Id == seed.Person, Cancellation)).Notes = "Changed"; break;
                case "outcome":
                    meeting.OutcomeSummary = "Revised";
                    meeting.OutcomeConclusions = "Updated";
                    meeting.OutcomeSavedAt = DateTimeOffset.UtcNow;
                    meeting.OutcomeVersion = Guid.NewGuid();
                    break;
                case "delete": db.Remove(meeting); break;
                case "model": await SelectAsync(client, "local-b"); break;
            }
            if (change != "model") await db.SaveChangesAsync(Cancellation);
        }
        finally { slow.Continue.TrySetResult(); }
        using var response = await pending;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var question = await db.AnalysisConversationMessages.SingleAsync(row => row.Chat.PersonId == seed.Person, Cancellation);
        Assert.Equal(messageId, question.Id);
        if (change == "delete")
        {
            using var retry = await client.PostAsJsonAsync($"{path}/{messageId}/retry", new { }, Cancellation);
            Assert.Equal(HttpStatusCode.NotFound, retry.StatusCode);
        }
        Assert.Equal(1, slow.Calls);
    }

    [Fact]
    public async Task Person_advisor_first_send_two_hosts_share_one_chat_and_one_reply()
    {
        var seed = await SeedAsync();
        var path = AdvisorPath(seed.Person);
        var request = new { messageId = Guid.NewGuid(), question = "Only once" };
        using var slow = new TextServer { Pause = true };
        using var fast = new TextServer();
        using var first = new LocalHost(fixture, slow);
        using var second = new LocalHost(fixture, fast);
        using var client = first.Client();
        using var competing = second.Client();
        await SelectAsync(client, "local-a");
        var pending = client.PostAsJsonAsync(path, request, Cancellation);
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        Turn winner;
        try
        {
            using var response = await competing.PostAsJsonAsync(path, request, Cancellation);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            winner = Assert.IsType<Turn>(await response.Content.ReadFromJsonAsync<Turn>(Cancellation));
        }
        finally { slow.Continue.TrySetResult(); }
        using var replay = await pending;
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(winner.Reply.Id, (await replay.Content.ReadFromJsonAsync<Turn>(Cancellation))!.Reply.Id);
        using var again = await client.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(1, slow.Calls);
        Assert.Equal(1, fast.Calls);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var chat = await db.Chats.SingleAsync(row => row.PersonId == seed.Person, Cancellation);
        Assert.Equal(2, await db.AnalysisConversationMessages.CountAsync(row => row.ChatId == chat.Id, Cancellation));
        Assert.True(await db.AnalysisConversationMessages.AnyAsync(row => row.Id == winner.Reply.Id &&
            row.ChatId == chat.Id && row.ReplyToMessageId == request.messageId, Cancellation));
    }

    [Fact]
    public async Task Person_advisor_compaction_preserves_history_and_reuses_summary_on_same_chat()
    {
        var seed = await SeedAsync();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var first = await AdvisorTurnAsync(client, seed.Person, "Earlier question");
        await AdvisorTurnAsync(client, seed.Person, "Recent question");
        var path = AdvisorPath(seed.Person);
        using var compact = await client.PostAsJsonAsync($"{path}/compact", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, compact.StatusCode);
        Assert.True((await compact.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("compacted").GetBoolean());
        await AdvisorTurnAsync(client, seed.Person, "Continue");
        using var input = JsonDocument.Parse(server.Input!);
        Assert.Equal("Answer for local-a", input.RootElement.GetProperty("workingSummary").GetString());
        Assert.Contains("Recent question", server.Input);
        Assert.DoesNotContain("Earlier question", server.Input);
        var page = await client.GetFromJsonAsync<History.Result>(path, Cancellation);
        Assert.Equal(6, page!.Messages.Count);
        Assert.Equal(first.Question.Id, page.Messages[0].Id);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.ChatSummaries.AnyAsync(row => row.Chat.PersonId == seed.Person, Cancellation));
        Assert.False(await db.ChatSummaries.AnyAsync(row => row.ChatId == seed.ChatId, Cancellation));
    }

    [Fact]
    public async Task Person_advisor_escaped_budget_skips_optional_sources_and_refuses_oversized_explicit_request()
    {
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var meeting = await db.Interactions.SingleAsync(row => row.Id == seed.Interaction, Cancellation);
        meeting.Description = new string('Ж', 5000);
        await db.SaveChangesAsync(Cancellation);
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<AnalysisOptions>(options => options.ContextCharacters = 16000));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await AdvisorTurnAsync(client, seed.Person, "Optional");
        Assert.DoesNotContain(meeting.Id.ToString(), server.Input);
        Assert.InRange(server.Input!.Length, 1, 16000);
        using var response = await client.PostAsJsonAsync(AdvisorPath(seed.Person),
            new { messageId = Guid.NewGuid(), question = "Explicit", interactionIds = new[] { meeting.Id } }, Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var page = await client.GetFromJsonAsync<History.Result>(AdvisorPath(seed.Person), Cancellation);
        Assert.Equal("EvidenceLimitExceeded", page!.Messages.Last().LastFailureCode);
        Assert.Equal(1, server.Calls);
    }

    [Fact]
    public async Task Person_advisor_automatically_compacts_at_selected_window_without_changing_history()
    {
        var seed = await SeedAsync();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services =>
            services.PostConfigure<LocalAiOptions>(options => options.CompatibilityProfiles[0].ContextWindowTokens = 1000));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await AdvisorTurnAsync(client, seed.Person, "Early");
        await AdvisorTurnAsync(client, seed.Person, "Recent");
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var latest = await db.AnalysisConversationMessages.Where(row => row.Chat.PersonId == seed.Person && row.Role == "assistant")
            .OrderByDescending(row => row.CreatedAt).FirstAsync(Cancellation);
        latest.InputTokens = 850;
        latest.OutputTokens = 0;
        latest.Model = "local-a";
        await db.SaveChangesAsync(Cancellation);
        await AdvisorTurnAsync(client, seed.Person, "Next");
        Assert.Equal(4, server.Calls);
        Assert.DoesNotContain("Early", server.Input);
        Assert.Contains("Next", server.Input);
        Assert.True(await db.ChatSummaries.AnyAsync(row => row.Chat.PersonId == seed.Person, Cancellation));
        Assert.Equal(6, await db.AnalysisConversationMessages.CountAsync(row => row.Chat.PersonId == seed.Person, Cancellation));
    }

    public static bool AdvisorSmokeEnabled => Environment.GetEnvironmentVariable("SOCIALTELEMETRY_ADVISOR_SMOKE") == "1";

    [Fact(SkipUnless = nameof(AdvisorSmokeEnabled), Skip = "Requires an explicitly prepared local text model.")]
    public async Task Real_local_person_advisor()
    {
        var endpoint = Environment.GetEnvironmentVariable("SOCIALTELEMETRY_LOCAL_ENDPOINT");
        var model = Environment.GetEnvironmentVariable("SOCIALTELEMETRY_LOCAL_MODEL");
        Assert.NotNull(model);
        Assert.NotNull(endpoint);
        Assert.True(LocalAiOptions.IsLoopbackEndpoint(endpoint));
        var seed = await SeedAsync();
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
        var turn = await AdvisorTurnAsync(client, seed.Person,
            "In one sentence, suggest a friendly response to the thanks. No citation needed.", seed.Interaction);
        Assert.False(string.IsNullOrWhiteSpace(turn.Reply.Content));
        Assert.Equal(model, turn.Reply.Model);
        var page = await client.GetFromJsonAsync<History.Result>(AdvisorPath(seed.Person), Cancellation);
        Assert.Equal(new[] { turn.Question.Id, turn.Reply.Id }, page!.Messages.Select(row => row.Id));
    }
}
