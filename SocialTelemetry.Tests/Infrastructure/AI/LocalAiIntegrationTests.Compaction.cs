using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Infrastructure.AI;
using SocialTelemetry.Infrastructure.Persistence;
using Compact = SocialTelemetry.Application.Features.Analysis.FollowUp.Compact.Scenario;
using History = SocialTelemetry.Application.Features.Analysis.FollowUp.GetMessages;

namespace SocialTelemetry.Tests.Infrastructure.AI;

public abstract partial class LocalAiIntegrationTestsContract<TFixture>
{
    private async Task<Guid> ConversationAsync(bool unanswered = false)
    {
        var seed = await SeedAsync();
        var id = seed.Interaction;
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var first = ChatRow(seed.ChatId, "user", "I offered to help on Monday.", 1);
        if (unanswered) first.SelectedAttachmentIdsJson = "[]";
        var last = ChatRow(seed.ChatId, "assistant", "Ask about the venue.", 4);
        last.Provider = LocalAiConfiguration.ProviderId;
        last.Model = "local-a";
        last.InputTokens = 850;
        last.OutputTokens = 0;
        database.AddRange(first, ChatRow(seed.ChatId, "assistant", "Confirm the day.", 2),
            ChatRow(seed.ChatId, "user", "We agreed on Friday instead.", 3), last);
        await database.SaveChangesAsync(Cancellation);
        return id;
    }

    private static Task<HttpResponseMessage> CompactAsync(HttpClient client, Guid id) =>
        client.PostAsJsonAsync($"/interactions/{id}/messages/compact", new { }, Cancellation);

    private static async Task AssertCompactAsync(HttpClient client, Guid id, bool expected)
    {
        using var response = await CompactAsync(client, id);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(expected, body.GetProperty("compacted").GetBoolean());
    }

    [Fact]
    public async Task Chat_compact_preserves_history_and_replay_and_uses_only_the_uncovered_tail()
    {
        var foreign = await ConversationAsync();
        var id = await ConversationAsync();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        using var denied = await CompactAsync(client, foreign);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(0, server.Calls);
        await AssertCompactAsync(client, id, true);
        Assert.Contains("Monday", server.Input);
        Assert.DoesNotContain("Friday", server.Input);
        await AssertCompactAsync(client, id, false);
        var turn = await AskAsync(client, id, "Where?");
        Assert.Contains("Answer for local-a", server.Input);
        Assert.Contains("Friday", server.Input);
        Assert.DoesNotContain("Monday", server.Input);
        await AssertCompactAsync(client, id, true);
        Assert.Contains("Answer for local-a", server.Input);
        Assert.Contains("Friday", server.Input);
        Assert.DoesNotContain("Where?", server.Input);
        using var replay = await client.PostAsJsonAsync($"/interactions/{id}/messages/{turn.Question.Id}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(turn.Reply.Id, (await replay.Content.ReadFromJsonAsync<Turn>(Cancellation))!.Reply.Id);
        Assert.Equal(3, server.Calls);
        var history = await client.GetFromJsonAsync<History.Result>($"/interactions/{id}/messages", Cancellation);
        Assert.Equal(6, history!.Messages.Count);
        Assert.Contains("Monday", history.Messages.First().Content);
        Assert.Equal(850, history.Messages[3].InputTokens);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var summary = await db.ChatSummaries.AsNoTracking().SingleAsync(row => row.Chat.InteractionId == id, Cancellation);
        Assert.Equal(history.Messages[3].Id, summary.ThroughMessageId);
        Assert.Equal("returned-local-a", summary.Model);
        Assert.Equal(LocalAiConfiguration.ProviderId, summary.Provider);
        var covered = await db.AnalysisConversationMessages.SingleAsync(row => row.Id == history.Messages[0].Id, Cancellation);
        covered.Content = "Corrected earlier message";
        await db.SaveChangesAsync(Cancellation);
        Assert.False(await db.ChatSummaries.AnyAsync(row => row.Chat.InteractionId == id, Cancellation));
        await AskAsync(client, id, "Check the change.");
        Assert.Contains(covered.Content, server.Input);
    }

    [Fact]
    public async Task Chat_compact_stops_before_a_retryable_question()
    {
        var id = await ConversationAsync(unanswered: true);
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await AssertCompactAsync(client, id, false);
        Assert.Equal(0, server.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chat_compact_rechecks_the_range_and_concurrent_version(bool competingSummary)
    {
        var id = await ConversationAsync();
        using var server = new TextServer { Pause = true };
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var pending = CompactAsync(client, id);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var query = db.ChatSummaries.AsNoTracking().Where(row => row.Chat.InteractionId == id).Select(row => row.Version);
        Guid winner;
        try
        {
            if (competingSummary)
            {
                using var other = new LocalHost(fixture, new TextServer());
                using var second = other.Client();
                await AssertCompactAsync(second, id, true);
                winner = await query.SingleAsync(Cancellation);
            }
            else
            {
                var first = await db.AnalysisConversationMessages.Where(row => row.Chat.InteractionId == id)
                    .OrderBy(row => row.CreatedAt).FirstAsync(Cancellation);
                first.Content = "Changed";
                await db.SaveChangesAsync(Cancellation);
                winner = Guid.Empty;
            }
        }
        finally { server.Continue.TrySetResult(); }
        using var response = await pending;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(winner, await query.SingleOrDefaultAsync(Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chat_compact_automatically_at_configured_budget_and_preserve_on_failure(bool knownWindow)
    {
        var id = await ConversationAsync();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services =>
        {
            if (knownWindow)
                services.PostConfigure<LocalAiOptions>(options => options.CompatibilityProfiles[0].ContextWindowTokens = 1000);
            else
                services.Configure<AnalysisOptions>(options => options.ChatCompactionPercent = 1);
        });
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await AskAsync(client, id, "Next?");
        Assert.Equal(2, server.Calls);
        Assert.DoesNotContain("Monday", server.Input);
        Assert.Contains("Next?", server.Input);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var query = db.ChatSummaries.AsNoTracking().Where(row => row.Chat.InteractionId == id).Select(row => row.Version);
        var version = await query.SingleAsync(Cancellation);
        using var other = new LocalHost(fixture, new TextServer { Fail = true });
        using var second = other.Client();
        await SelectAsync(second, "local-a");
        using var failure = await CompactAsync(second, id);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
        Assert.Equal(version, await query.SingleAsync(Cancellation));
        Assert.Equal(6, await db.AnalysisConversationMessages.CountAsync(row => row.Chat.InteractionId == id, Cancellation));
    }

    [Fact]
    public async Task Chat_compact_can_leave_just_the_current_question_after_a_tied_boundary()
    {
        var id = await ConversationAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.AnalysisConversationMessages.Where(row => row.Chat.InteractionId == id).ToListAsync(Cancellation);
        foreach (var row in rows) row.CreatedAt = DateTimeOffset.UnixEpoch;
        await db.SaveChangesAsync(Cancellation);
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services => services.Configure<AnalysisOptions>(options =>
        {
            options.ChatRecentMessages = 1;
            options.ContextCharacters = 32_000;
            options.ChatCompactionPercent = 1;
        }));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await AssertCompactAsync(client, id, true);
        var ordered = rows.OrderBy(row => row.Id).ToArray();
        var query = db.ChatSummaries.AsNoTracking().Where(row => row.Chat.InteractionId == id).Select(row => row.ThroughMessageId);
        Assert.Equal(ordered[^2].Id, await query.SingleAsync(Cancellation));
        await AskAsync(client, id, "What now?");
        Assert.Equal(ordered[^1].Id, await query.SingleAsync(Cancellation));
        Assert.Equal(3, server.Calls);
        using var input = JsonDocument.Parse(server.Input!);
        Assert.Empty(input.RootElement.GetProperty("conversation").EnumerateArray());
        Assert.Equal("What now?", input.RootElement.GetProperty("question").GetString());
        Assert.Equal("Answer for local-a", input.RootElement.GetProperty("workingSummary").GetString());
    }

    [Fact]
    public async Task Chat_compact_refuses_a_pending_edit_after_the_protected_delete()
    {
        var id = await ConversationAsync();
        var gate = new SummaryDeleteGate();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(gate)));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await AssertCompactAsync(client, id, true);
        await AskAsync(client, id, "Another turn");

        await using var scope = host.Application.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var interaction = await db.Interactions.SingleAsync(row => row.Id == id, Cancellation);
        await BindAsync(scope.ServiceProvider, interaction.UserProfileId);
        var title = db.Entry(interaction).Property(row => row.Title);
        var original = title.OriginalValue;
        var previous = await db.ChatSummaries.AsNoTracking().SingleAsync(row => row.Chat.InteractionId == id, Cancellation);
        gate.Target = db;
        var pending = scope.ServiceProvider.GetRequiredService<Compact>().ExecuteAsync(id, Cancellation);
        try
        {
            await gate.Deleted.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
            interaction.Title = "Unrelated pending edit";
        }
        finally { gate.Release.TrySetResult(); }

        await Assert.ThrowsAsync<ConflictException>(() => pending);
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal("Unrelated pending edit", title.CurrentValue);
        Assert.Equal(original, title.OriginalValue);
        Assert.True(title.IsModified);
        Assert.Equal(EntityState.Modified, db.Entry(interaction).State);
        await using var fresh = fixture.CreateAsyncScope();
        var check = fresh.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(original, (await check.Interactions.SingleAsync(row => row.Id == id, Cancellation)).Title);
        var retained = await check.ChatSummaries.SingleAsync(row => row.Chat.InteractionId == id, Cancellation);
        Assert.Equal(previous.Version, retained.Version);
        Assert.Equal(previous.ThroughMessageId, retained.ThroughMessageId);
        await AssertCompactAsync(client, id, true);
    }

    private sealed class SummaryDeleteGate : DbCommandInterceptor
    {
        public AppDbContext? Target { get; set; }
        public TaskCompletionSource Deleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (Target is not null && eventData.Context == Target && command.Transaction is not null &&
                result == 1 && command.CommandText.Contains("DELETE FROM \"ChatSummaries\"", StringComparison.Ordinal))
            {
                Deleted.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Chat_compact_retains_stale_tracked_instance_on_rollback_then_updates_it_on_commit()
    {
        var id = await ConversationAsync();
        var failure = new FailSummaryCommit();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(failure)));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await AssertCompactAsync(client, id, true);
        await using var scope = host.Application.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var interaction = await db.Interactions.SingleAsync(row => row.Id == id, Cancellation);
        await BindAsync(scope.ServiceProvider, interaction.UserProfileId);
        var tracked = await db.ChatSummaries.SingleAsync(row => row.Chat.InteractionId == id, Cancellation);
        var first = tracked.Version;
        await AskAsync(client, id, "Second batch");
        await AssertCompactAsync(client, id, true);
        var versions = db.ChatSummaries.AsNoTracking().Where(row => row.Chat.InteractionId == id).Select(row => row.Version);
        var second = await versions.SingleAsync(Cancellation);
        Assert.NotEqual(first, second);
        var turn = await AskAsync(client, id, "Third batch");
        var scenario = scope.ServiceProvider.GetRequiredService<Compact>();
        failure.Target = db;
        await Assert.ThrowsAsync<FailedCommit>(() => scenario.ExecuteAsync(id, Cancellation));
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal(second, await versions.SingleAsync(Cancellation));
        Assert.Equal(first, tracked.Version);
        Assert.Equal(first, db.Entry(tracked).Property(row => row.Version).OriginalValue);
        Assert.Equal(EntityState.Unchanged, db.Entry(tracked).State);

        failure.Target = null;
        Assert.True(await scenario.ExecuteAsync(id, Cancellation));
        Assert.Same(tracked, await db.ChatSummaries.SingleAsync(row => row.Chat.InteractionId == id, Cancellation));
        Assert.NotEqual(second, tracked.Version);
        Assert.Equal(tracked.Version, await versions.SingleAsync(Cancellation));
        Assert.Equal(tracked.Version, db.Entry(tracked).Property(row => row.Version).OriginalValue);
        Assert.NotEqual(turn.Reply.Id, tracked.ThroughMessageId);
        Assert.False(db.ChangeTracker.HasChanges());
        var original = tracked.Content;
        tracked.Content = "Retained edit";
        await Assert.ThrowsAsync<ConflictException>(() => scenario.ExecuteAsync(id, Cancellation));
        Assert.Equal("Retained edit", tracked.Content);
        Assert.Equal(original, db.Entry(tracked).Property(row => row.Content).OriginalValue);
        Assert.Equal(EntityState.Modified, db.Entry(tracked).State);
        Assert.Equal(original, (await db.ChatSummaries.AsNoTracking().SingleAsync(row => row.Chat.InteractionId == id, Cancellation)).Content);
    }

    private sealed class FailSummaryCommit : DbTransactionInterceptor
    {
        public AppDbContext? Target { get; set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Target is not null && eventData.Context == Target &&
                Target.ChangeTracker.Entries<ChatSummary>().Any(entry => entry.State == EntityState.Added))
                throw new FailedCommit();
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chat_compact_falls_back_to_original_history_when_escaped_memory_displaces_context(bool automatic)
    {
        var id = await ConversationAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var interaction = await db.Interactions.SingleAsync(row => row.Id == id, Cancellation);
        interaction.Description = new string('я', 8000);
        interaction.UserThoughts = new string('ю', 4000);
        var newest = await db.AnalysisConversationMessages.Where(row => row.Chat.InteractionId == id)
            .OrderByDescending(row => row.CreatedAt).FirstAsync(Cancellation);
        if (!automatic) newest.Content = new string('a', 6000);
        await db.SaveChangesAsync(Cancellation);
        var memory = new string('ж', 2000);
        using var server = new TextServer { FirstAnswer = memory };
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<AnalysisOptions>(options => options.ChatCompactionPercent = automatic ? 80 : 100));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var messageId = Guid.NewGuid();
        using var tooLarge = await client.PostAsJsonAsync($"/interactions/{id}/messages",
            new { messageId, question = "Remember the day?" }, Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);
        Assert.Equal(0, server.Calls);
        interaction.UserThoughts = automatic ? new string('ю', 1000) : null;
        await db.SaveChangesAsync(Cancellation);
        if (!automatic) await AssertCompactAsync(client, id, true);
        using var retry = await client.PostAsJsonAsync($"/interactions/{id}/messages/{messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(2, server.Calls);
        Assert.InRange(server.Input!.Length, 52000, 64000);
        using var input = JsonDocument.Parse(server.Input);
        Assert.Equal(JsonValueKind.Null, input.RootElement.GetProperty("workingSummary").ValueKind);
        Assert.Equal("Remember the day?", input.RootElement.GetProperty("question").GetString());
        var history = input.RootElement.GetProperty("conversation");
        Assert.Equal(4, history.GetArrayLength());
        Assert.Contains("Monday", history[0].GetProperty("content").GetString());
        Assert.Equal(newest.Content, history[3].GetProperty("content").GetString());
        var saved = await db.ChatSummaries.AsNoTracking().SingleAsync(row => row.Chat.InteractionId == id, Cancellation);
        Assert.Equal(memory, saved.Content);
        Assert.Equal(6, await db.AnalysisConversationMessages.CountAsync(row => row.Chat.InteractionId == id, Cancellation));
        Assert.True(await db.AnalysisConversationMessages.AnyAsync(row => row.ReplyToMessageId == messageId, Cancellation));
    }

    public static bool SmokeEnabled => Environment.GetEnvironmentVariable("SOCIALTELEMETRY_COMPACTION_SMOKE") == "1";

    [Fact(SkipUnless = nameof(SmokeEnabled), Skip = "Requires an explicitly prepared local text model.")]
    public async Task Real_local_compaction_and_continuation()
    {
        var endpoint = Environment.GetEnvironmentVariable("SOCIALTELEMETRY_LOCAL_ENDPOINT");
        var model = Environment.GetEnvironmentVariable("SOCIALTELEMETRY_LOCAL_MODEL");
        Assert.NotNull(model);
        Assert.NotNull(endpoint);
        Assert.True(LocalAiOptions.IsLoopbackEndpoint(endpoint));
        var id = await ConversationAsync();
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
        await AssertCompactAsync(client, id, true);
        var turn = await AskAsync(client, id, "In one sentence, which day did we finally agree on?");
        Assert.False(string.IsNullOrWhiteSpace(turn.Reply.Content));
        Assert.Equal(model, turn.Reply.Model);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.ChatSummaries.AnyAsync(row => row.Chat.InteractionId == id && row.Model == model && row.Content != "", Cancellation));
        Assert.Equal(6, await db.AnalysisConversationMessages.CountAsync(row => row.Chat.InteractionId == id, Cancellation));
    }
}
