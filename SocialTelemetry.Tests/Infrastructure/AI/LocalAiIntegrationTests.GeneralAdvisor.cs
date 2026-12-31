using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Features.GeneralChats;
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
