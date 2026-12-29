using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis;
using SocialTelemetry.Application.Features.Analysis.AnalyzeInteraction;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.People;
using SocialTelemetry.Infrastructure.AI;
using SocialTelemetry.Infrastructure.Persistence;
using SocialTelemetry.Infrastructure.Profiles;
using History = SocialTelemetry.Application.Features.Analysis.FollowUp.GetMessages;
using SendMessage = SocialTelemetry.Application.Features.Analysis.FollowUp.Send.Scenario;

namespace SocialTelemetry.Tests.Infrastructure.AI;

public abstract partial class LocalAiIntegrationTestsContract<TFixture>
{
    private async Task<Guid> AddAnalysisAsync(Seed seed)
    {
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var analysis = new InteractionAnalysis
        {
            Id = Guid.NewGuid(), InteractionId = seed.Interaction, Summary = "Original summary",
            Provider = "original", Model = "historical", CreatedAt = DateTimeOffset.UtcNow,
            SchemaVersion = AnalysisContract.SchemaVersion,
            ResultJson = JsonSerializer.Serialize(new InteractionAnalysisResult("Original summary")
                { LiteralMeaning = "Prior observation" }, AiContextBuilder.JsonOptions)
        };
        database.AddRange(analysis, new Domain.People.SuggestedProfileUpdate
        {
            Id = Guid.NewGuid(), InteractionAnalysisId = analysis.Id, PersonId = seed.Person, Field = "Notes",
            SuggestedValue = "Proposal", Status = SuggestionStatus.Pending, CreatedAt = analysis.CreatedAt
        });
        await database.SaveChangesAsync(Cancellation);
        return analysis.Id;
    }

    private static async Task<Turn> AskAsync(HttpClient client, Guid id, string question)
    {
        using var response = await client.PostAsJsonAsync($"/interactions/{id}/messages", new { messageId = Guid.NewGuid(), question }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return Assert.IsType<Turn>(await response.Content.ReadFromJsonAsync<Turn>(Cancellation));
    }

    private static async Task<Guid> UploadAsync(HttpClient client, Guid interaction, AttachmentType type, byte[]? bytes = null)
    {
        using var form = new MultipartFormDataContent { { new StringContent(type.ToString()), "Type" } };
        if (bytes is null)
            form.Add(new StringContent("Selected note"), "TextContent");
        else
        {
            var audio = type == AttachmentType.Audio;
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new(audio ? "audio/wav" : "image/png");
            form.Add(file, "File", audio ? "clip.wav" : "capture.png");
        }
        using var response = await client.PostAsync($"/interactions/{interaction}/attachments", form, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("id").GetGuid();
    }

    private async Task<AttachmentTranscript> AddReviewedAudioAsync(HttpClient client, Guid interaction, bool stale = false)
    {
        byte[] audio = [1, 3, 5, 7];
        var id = await UploadAsync(client, interaction, AttachmentType.Audio, audio);
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var attachment = await database.InteractionAttachments.SingleAsync(row => row.Id == id, Cancellation);
        var transcript = new AttachmentTranscript
        {
            AttachmentId = id, Version = Guid.NewGuid(), SourceStorageKey = Assert.IsType<string>(attachment.StorageKey),
            SourceSha256 = Convert.ToHexString(SHA256.HashData(stale ? new byte[] { 0 } : audio)),
            GeneratedText = "Uncorrected speech", CorrectedText = "Reviewed speech",
            ReviewStatus = TranscriptReviewStatus.Reviewed, ReviewedAt = DateTimeOffset.UtcNow,
            Provider = "whisper.cpp", Model = "synthetic", TranscriptionVersion = "v1",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        database.AttachmentTranscripts.Add(transcript);
        await database.SaveChangesAsync(Cancellation);
        return transcript;
    }

    [Theory]
    [InlineData(AttachmentType.Image)]
    [InlineData(AttachmentType.Screenshot)]
    public async Task Chat_evidence_is_selected_per_question_after_analysis(AttachmentType type)
    {
        var seed = await SeedAsync();
        var analysis = await AddAnalysisAsync(seed);
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var id = seed.Interaction;
        var note = await UploadAsync(client, id, AttachmentType.Text);
        byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10, 42];
        var image = await UploadAsync(client, id, type, bytes);
        var transcript = await AddReviewedAudioAsync(client, id);
        using var response = await client.PostAsJsonAsync($"/interactions/{id}/messages",
            new { messageId = Guid.NewGuid(), question = "What changed?", attachmentIds = new[] { note, image, transcript.AttachmentId } }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var turn = await response.Content.ReadFromJsonAsync<Turn>(Cancellation);
        Assert.Equal(analysis, turn?.Reply.AnalysisId);
        Assert.Equal("What changed?", turn?.Question.Content);
        Assert.Contains("Selected note", server.Input);
        Assert.Contains("Reviewed speech", server.Input);
        Assert.DoesNotContain("Uncorrected speech", server.Input);
        Assert.DoesNotContain("Reviewed speech", server.Instructions);
        Assert.Equal(3, server.Parts.GetArrayLength());
        Assert.Equal($"Evidence ID: {image}", server.Parts[1].GetProperty("text").GetString());
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(bytes),
            server.Parts[2].GetProperty("image_url").GetProperty("url").GetString());

        await AskAsync(client, id, "Just text");
        Assert.Equal(1, server.Parts.GetArrayLength());
        Assert.DoesNotContain("Selected note", server.Input);
        Assert.DoesNotContain("Reviewed speech", server.Input);
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(transcript.Version, (await database.AttachmentTranscripts.SingleAsync(
            row => row.AttachmentId == transcript.AttachmentId, Cancellation)).Version);
        Assert.Equal(4, await database.AnalysisConversationMessages.CountAsync(row => row.Chat.InteractionId == id, Cancellation));
    }

    [Fact]
    public async Task Chat_evidence_rejects_invalid_selections_before_generation()
    {
        var foreign = await SeedAsync();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services =>
        {
            services.Configure<AnalysisOptions>(options =>
            {
                options.EvidenceCount = 2;
                options.ImageCount = 1;
            });
            services.Configure<LocalAiOptions>(options => options.CompatibilityProfiles[0].Vision = AiCapabilitySupport.Unknown);
        });
        using var client = host.Client();
        var foreignId = await UploadAsync(client, foreign.Interaction, AttachmentType.Text);
        var seed = await SeedAsync();
        using var current = host.Client();
        await SelectAsync(current, "local-a");
        var id = seed.Interaction;
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var other = new Interaction { Id = Guid.NewGuid(), UserProfileId = seed.Owner, Title = "Other situation" };
        database.Interactions.Add(other);
        var pending = new InteractionAttachment { Id = Guid.NewGuid(), InteractionId = id, Type = AttachmentType.Text,
            TextContent = "Pending note", Status = AttachmentStatus.Pending };
        database.InteractionAttachments.Add(pending);
        await database.SaveChangesAsync(Cancellation);
        var otherId = await UploadAsync(current, other.Id, AttachmentType.Text);
        var note = await UploadAsync(current, id, AttachmentType.Text);
        var audio = await AddReviewedAudioAsync(current, id, stale: true);
        var image = await UploadAsync(current, id, AttachmentType.Image, [137, 80, 78, 71, 13, 10, 26, 10]);
        await RefusedAsync(HttpStatusCode.BadRequest, note, foreignId);
        await RefusedAsync(HttpStatusCode.BadRequest, note, otherId);
        await RefusedAsync(HttpStatusCode.BadRequest, note, note);
        await RefusedAsync(HttpStatusCode.BadRequest, note, image, audio.AttachmentId);
        await RefusedAsync(HttpStatusCode.Conflict, pending.Id);
        await RefusedAsync(HttpStatusCode.Conflict, audio.AttachmentId);
        Assert.False(await database.AnalysisConversationMessages.AnyAsync(row => row.Chat.InteractionId == id, Cancellation));
        await RefusedAsync(HttpStatusCode.Conflict, image);
        Assert.Equal(0, server.Calls);
        var unanswered = await database.AnalysisConversationMessages.SingleAsync(row => row.Chat.InteractionId == id, Cancellation);
        Assert.Equal(nameof(AiFailure.CapabilityMissing), unanswered.LastFailureCode);
        await AskAsync(current, id, "No images requested");

        async Task RefusedAsync(HttpStatusCode expected, params Guid[] attachmentIds)
        {
            using var response = await current.PostAsJsonAsync($"/interactions/{id}/messages",
                new { messageId = Guid.NewGuid(), question = "Check", attachmentIds }, Cancellation);
            Assert.Equal(expected, response.StatusCode);
        }
    }

    [Theory]
    [InlineData("transcript")]
    [InlineData("model")]
    public async Task Chat_evidence_change_during_inference_retains_only_question(string change)
    {
        var id = (await SeedAsync()).Interaction;
        using var server = new TextServer { Pause = true };
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var transcript = await AddReviewedAudioAsync(client, id);
        var pending = client.PostAsJsonAsync($"/interactions/{id}/messages",
            new { messageId = Guid.NewGuid(), question = "Check", attachmentIds = new[] { transcript.AttachmentId } }, Cancellation);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        try
        {
            Assert.Contains("Reviewed speech", server.Input);
            if (change == "model") await SelectAsync(client, "local-b");
            else
            {
                using var edit = await client.PutAsJsonAsync($"/interactions/{id}/attachments/{transcript.AttachmentId}/transcript",
                    new { expectedVersion = transcript.Version, correctedText = "Later correction" }, Cancellation);
                Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
            }
        }
        finally { server.Continue.TrySetResult(); }
        using var response = await pending;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var retained = await database.AnalysisConversationMessages.SingleAsync(row => row.Chat.InteractionId == id, Cancellation);
        Assert.Equal("user", retained.Role);
        Assert.Equal("Check", retained.Content);
        if (change == "transcript")
        {
            using var retry = await client.PostAsJsonAsync($"/interactions/{id}/messages/{retained.Id}/retry", new { }, Cancellation);
            Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
            Assert.Equal(1, server.Calls);
        }
    }

    [Fact]
    public async Task FollowUp_continues_one_situation_before_and_across_two_analyses_with_per_reply_provenance()
    {
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        database.PersonFacts.Add(new PersonFact { PersonId = seed.Person, Value = "Confirmed detail" });
        var profile = await database.UserProfiles.SingleAsync(row => row.Id == seed.Owner, Cancellation);
        profile.AiInstructions = "Personal preference";
        await database.SaveChangesAsync(Cancellation);

        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<AnalysisOptions>(options => options.HistoryPageSize = 2));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var one = await AskAsync(client, seed.Interaction, "  First detail  ");
        Assert.Null(one.Question.AnalysisId);
        Assert.Null(one.Reply.AnalysisId);
        Assert.False(await database.InteractionAnalyses.AnyAsync(row => row.InteractionId == seed.Interaction, Cancellation));
        Assert.Equal("First detail", one.Question.Content);
        Assert.Null(one.Question.Provider);
        Assert.Null(one.Question.Model);
        Assert.Equal(LocalAiConfiguration.ProviderId, one.Reply.Provider);
        Assert.Equal("returned-local-a", one.Reply.Model);
        Assert.Null(one.Reply.InputTokens);
        Assert.Null(one.Reply.OutputTokens);
        Assert.Equal("Answer for local-a", one.Reply.Content);
        Assert.True(one.Question.CreatedAt < one.Reply.CreatedAt);
        Assert.DoesNotContain("Personal preference", server.Instructions);
        Assert.DoesNotContain("First detail", server.Instructions);
        Assert.Contains("Personal preference", server.Input);
        Assert.Contains("Confirmed detail", server.Input);
        Assert.DoesNotContain("Prior observation", server.Input);
        Assert.Contains("A participant thanked me", server.Input);
        var first = await AddAnalysisAsync(seed);
        var original = await database.InteractionAnalyses.AsNoTracking().SingleAsync(row => row.Id == first, Cancellation);

        await SelectAsync(client, "local-b");
        var two = await AskAsync(client, seed.Interaction, "New detail");
        Assert.Equal(first, two.Reply.AnalysisId);
        Assert.Contains("Prior observation", server.Input);
        Assert.Contains("historical", server.Input);
        Assert.Equal("returned-local-b", two.Reply.Model);
        Assert.Contains("First detail", server.Input);
        Assert.Contains("Answer for local-a", server.Input);
        Assert.Contains("New detail", server.Input);
        var newest = await client.GetFromJsonAsync<History.Result>($"/interactions/{seed.Interaction}/messages", Cancellation);
        Assert.NotNull(newest);
        Assert.True(newest.HasMore);
        Assert.Equal(new[] { two.Question, two.Reply }, newest.Messages);
        var older = await client.GetFromJsonAsync<History.Result>($"/interactions/{seed.Interaction}/messages?offset=2", Cancellation);
        Assert.NotNull(older);
        Assert.False(older.HasMore);
        Assert.Equal(new[] { one.Question, one.Reply }, older.Messages);

        var second = await AddAnalysisAsync(seed);
        var three = await AskAsync(client, seed.Interaction, "Third question");
        Assert.Equal(second, three.Reply.AnalysisId);
        Assert.DoesNotContain("First detail", server.Input);
        Assert.Contains("New detail", server.Input);
        Assert.Contains("Answer for local-b", server.Input);
        Assert.Equal(3, server.Calls);
        var persisted = await database.InteractionAnalyses.AsNoTracking().SingleAsync(row => row.Id == first, Cancellation);
        Assert.Equal(original.ResultJson, persisted.ResultJson);
        Assert.Equal(original.Model, persisted.Model);
        Assert.Equal(2, await database.InteractionAnalyses.CountAsync(row => row.InteractionId == seed.Interaction, Cancellation));
        Assert.Equal(2, await database.SuggestedProfileUpdates.CountAsync(row => row.PersonId == seed.Person &&
            row.Status == SuggestionStatus.Pending && row.AcceptedValue == null, Cancellation));
        Assert.Single(await database.PersonFacts.Where(row => row.PersonId == seed.Person).ToListAsync(Cancellation));
    }

    [Fact]
    public async Task FollowUp_refuses_an_origin_from_another_situation_of_the_same_owner()
    {
        var seed = await SeedAsync();
        var origin = await AddAnalysisAsync(seed);
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var separate = new Interaction { Id = Guid.NewGuid(), UserProfileId = seed.Owner, Title = "Other",
            Participants = [new InteractionParticipant { PersonId = seed.Person }] };
        database.Interactions.Add(separate);
        await database.SaveChangesAsync(Cancellation);
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await AskAsync(client, seed.Interaction, "Private first situation");
        var turn = await AskAsync(client, separate.Id, "Separate");
        Assert.Null(turn.Reply.AnalysisId);
        Assert.DoesNotContain("Private first situation", server.Input);
        Assert.DoesNotContain("Prior observation", server.Input);
        database.AnalysisConversationMessages.Add(new() { ChatId = await SituationChatAsync(database, separate.Id),
            InteractionAnalysisId = origin, Role = "user", Content = "Wrong link" });
        await Assert.ThrowsAsync<NotFoundException>(() => database.SaveChangesAsync(Cancellation));
    }

    [Fact]
    public async Task FollowUp_analysis_move_checks_unloaded_messages_and_allows_a_consistent_joint_move()
    {
        var seed = await SeedAsync();
        var origin = await AddAnalysisAsync(seed);
        var (other, messageId) = await SeedChatLinkAsync(seed, origin);
        await using var scope = fixture.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, seed.Owner);
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var analysis = await database.InteractionAnalyses.SingleAsync(row => row.Id == origin, Cancellation);
        Assert.Empty(database.ChangeTracker.Entries<AnalysisConversationMessage>());
        analysis.InteractionId = other;
        await Assert.ThrowsAsync<NotFoundException>(() => database.SaveChangesAsync(Cancellation));
        Assert.Null(database.Database.CurrentTransaction);
        Assert.Equal(seed.Interaction, await database.InteractionAnalyses.AsNoTracking()
            .Where(row => row.Id == origin).Select(row => row.InteractionId).SingleAsync(Cancellation));
        var message = await database.AnalysisConversationMessages.SingleAsync(row => row.Id == messageId, Cancellation);
        Assert.Equal(seed.ChatId, message.ChatId);
        message.ChatId = await SituationChatAsync(database, other);
        await database.SaveChangesAsync(Cancellation);
        Assert.True(await database.AnalysisConversationMessages.AsNoTracking().AnyAsync(row =>
            row.Id == messageId && row.Chat.InteractionId == other && row.InteractionAnalysisId == origin &&
            row.InteractionAnalysis!.InteractionId == other, Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FollowUp_partial_message_update_uses_the_database_value_of_the_untouched_key(bool changeOrigin)
    {
        var seed = await SeedAsync();
        var origin = await AddAnalysisAsync(seed);
        var (other, messageId) = await SeedChatLinkAsync(seed, origin);
        var otherAnalysis = await AddAnalysisAsync(seed with { Interaction = other });
        await using var scope = fixture.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, seed.Owner);
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // The stub looks internally consistent, but only one of its two keys will reach SQL.
        var entry = database.Attach(new AnalysisConversationMessage
            { Id = messageId, ChatId = await SituationChatAsync(database, other), InteractionAnalysisId = otherAnalysis });
        if (changeOrigin) entry.Property(row => row.InteractionAnalysisId).IsModified = true;
        else entry.Property(row => row.ChatId).IsModified = true;
        await Assert.ThrowsAsync<NotFoundException>(() => database.SaveChangesAsync(Cancellation));
        Assert.Equal(EntityState.Modified, entry.State);
        Assert.Null(database.Database.CurrentTransaction);
        var stored = await database.AnalysisConversationMessages.AsNoTracking().SingleAsync(row => row.Id == messageId, Cancellation);
        Assert.Equal(seed.ChatId, stored.ChatId);
        Assert.Equal(origin, stored.InteractionAnalysisId);
        Assert.Equal("Original", stored.Content);
    }

    private async Task<(Guid Other, Guid MessageId)> SeedChatLinkAsync(Seed seed, Guid origin)
    {
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var other = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        database.Interactions.Add(new() { Id = other, UserProfileId = seed.Owner, Title = "Other",
            Participants = [new InteractionParticipant { PersonId = seed.Person }] });
        database.AnalysisConversationMessages.Add(new() { Id = messageId, ChatId = seed.ChatId,
            InteractionAnalysisId = origin, Role = "user", Content = "Original" });
        await database.SaveChangesAsync(Cancellation);
        return (other, messageId);
    }

    [Fact]
    public async Task FollowUp_pages_legacy_messages_with_equal_times_and_no_selected_provider()
    {
        var id = (await SeedAsync()).Interaction;
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var chatId = await SituationChatAsync(database, id);
        for (var index = 1; index <= 3; index++)
            database.AnalysisConversationMessages.Add(new()
            {
                Id = Guid.Parse($"00000000-0000-0000-0000-{index:D12}"),
                ChatId = chatId, Role = "assistant", Content = $"Old {index}", CreatedAt = DateTimeOffset.UnixEpoch
            });
        await database.SaveChangesAsync(Cancellation);
        using var host = fixture.WithServices(services => services.Configure<AnalysisOptions>(options => options.HistoryPageSize = 2));
        using var client = host.CreateClient();
        fixture.ConfigureProfileClient(client);
        var page = await client.GetFromJsonAsync<History.Result>($"/interactions/{id}/messages", Cancellation);
        Assert.NotNull(page);
        Assert.True(page.HasMore);
        Assert.Equal(new[] { "Old 2", "Old 3" }, page.Messages.Select(row => row.Content));
        Assert.All(page.Messages, row =>
        {
            Assert.Null(row.Provider);
            Assert.Null(row.Model);
            Assert.Null(row.InputTokens);
            Assert.Null(row.OutputTokens);
        });
        using var invalid = await client.GetAsync($"/interactions/{id}/messages?offset=-1", Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task FollowUp_rejects_foreign_missing_and_invalid_input_before_inference()
    {
        var foreign = (await SeedAsync()).Interaction;
        var seed = await SeedAsync();
        var owned = seed.Interaction;
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<AnalysisOptions>(options => options.QuestionCharacters = 8));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        foreach (var id in new[] { foreign, Guid.NewGuid() })
        {
            using var read = await client.GetAsync($"/interactions/{id}/messages", Cancellation);
            using var send = await client.PostAsJsonAsync($"/interactions/{id}/messages", new { messageId = Guid.NewGuid(), question = "Ask" }, Cancellation);
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, send.StatusCode);
        }
        foreach (var question in new[] { " ", "123456789" })
        {
            using var invalid = await client.PostAsJsonAsync($"/interactions/{owned}/messages", new { messageId = Guid.NewGuid(), question }, Cancellation);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var files = await client.PostAsJsonAsync($"/interactions/{owned}/messages",
            new { messageId = Guid.NewGuid(), question = "Ask", attachmentIds = new[] { Guid.NewGuid() } }, Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, files.StatusCode);
        using var query = await client.PostAsJsonAsync($"/interactions/{owned}/messages?question=Ask", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, query.StatusCode);

        await using var scope = host.Application.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<LocalProfileOperation>().Bind(new(seed.Owner, Guid.NewGuid()), Cancellation);
        await Assert.ThrowsAsync<LocalAccessException>(() =>
            services.GetRequiredService<SendMessage>().ExecuteAsync(owned, Guid.NewGuid(), "Ask", null, Cancellation));
        await Assert.ThrowsAsync<LocalAccessException>(() =>
            services.GetRequiredService<History.Scenario>().ExecuteAsync(owned, 0, Cancellation));
        Assert.Equal(0, server.Calls);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("owner")]
    [InlineData("fact")]
    [InlineData("analysis")]
    [InlineData("turn")]
    public async Task FollowUp_late_reply_cannot_overwrite_a_newer_context(string change)
    {
        var seed = await SeedAsync();
        var id = seed.Interaction;
        var other = await fixture.CreateUserProfileAsync("Other", select: false);
        using var delayed = new TextServer { Pause = true };
        using var host = new LocalHost(fixture, delayed);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var pending = client.PostAsJsonAsync($"/interactions/{id}/messages", new { messageId = Guid.NewGuid(), question = "Obsolete" }, Cancellation);
        await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Turn? winner = null;
        try
        {
            using var immediate = new TextServer();
            using var secondHost = new LocalHost(fixture, immediate);
            using var second = secondHost.Client();
            switch (change)
            {
                case "model": await SelectAsync(second, "local-b"); break;
                case "analysis": await AddAnalysisAsync(seed); break;
                case "owner": await fixture.SelectProfileAsync(other); break;
                case "fact":
                    database.PersonFacts.Add(new PersonFact { PersonId = seed.Person, Value = "New detail" });
                    await database.SaveChangesAsync(Cancellation);
                    break;
                case "turn": winner = await AskAsync(second, id, "Winner"); break;
            }
        }
        finally { delayed.Continue.TrySetResult(); }
        using var response = await pending;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var ids = await database.AnalysisConversationMessages.Where(row => row.Chat.InteractionId == id)
            .OrderBy(row => row.CreatedAt).Select(row => row.Id).ToListAsync(Cancellation);
        var original = await database.AnalysisConversationMessages.SingleAsync(row =>
            row.Chat.InteractionId == id && row.Content == "Obsolete" && row.Role == "user", Cancellation);
        if (winner is null) Assert.Equal(new[] { original.Id }, ids);
        else Assert.Equal(new[] { original.Id, winner.Question.Id, winner.Reply.Id }, ids);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("oversize")]
    [InlineData("cancel")]
    [InlineData("commit")]
    public async Task FollowUp_failure_keeps_only_question_without_queued_writes(string failure)
    {
        var seed = await SeedAsync();
        var id = seed.Interaction;
        using var server = new TextServer { Pause = failure == "cancel", Fail = failure == "provider" };
        var interceptor = new FailTurnCommit();
        using var host = new LocalHost(fixture, server, services =>
        {
            services.Configure<AnalysisOptions>(options => options.FollowUpReplyCharacters = failure == "oversize" ? 4 : 100);
            services.AddDbContext<AppDbContext>(builder => builder.AddInterceptors(interceptor));
        });
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await using var scope = host.Application.Services.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, seed.Owner);
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        server.Check = () => Assert.Null(database.Database.CurrentTransaction);
        if (failure == "commit") interceptor.Target = database;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var send = scope.ServiceProvider.GetRequiredService<SendMessage>().ExecuteAsync(id, Guid.NewGuid(), "Question", null, caller.Token);
        if (failure == "cancel")
        {
            await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
            caller.Cancel();
            server.Continue.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        }
        else if (failure == "commit") await Assert.ThrowsAsync<FailedCommit>(() => send);
        else
        {
            var error = await Assert.ThrowsAsync<AiProviderException>(() => send);
            Assert.Equal(failure == "provider" ? AiFailure.ProviderUnavailable : AiFailure.MalformedResponse, error.Failure);
        }
        Assert.Equal(1, server.Calls);
        Assert.Null(database.Database.CurrentTransaction);
        Assert.False(database.ChangeTracker.HasChanges());
        Assert.Empty(database.ChangeTracker.Entries<AnalysisConversationMessage>());
        var retained = await database.AnalysisConversationMessages.SingleAsync(row => row.Chat.InteractionId == id, Cancellation);
        Assert.Equal("user", retained.Role);
        Assert.Equal("Question", retained.Content);
    }

    [Fact]
    public async Task Chat_retry_after_timeout_reopens_saved_question_and_reuses_selection_with_current_model()
    {
        var id = (await SeedAsync()).Interaction;
        var path = $"/interactions/{id}/messages";
        var messageId = Guid.NewGuid();
        Guid note;
        using (var timeout = new TextServer { Timeout = true })
        using (var host = new LocalHost(fixture, timeout))
        using (var client = host.Client())
        {
            await SelectAsync(client, "local-a");
            note = await UploadAsync(client, id, AttachmentType.Text);
            using var failure = await client.PostAsJsonAsync(path,
                new { messageId, question = "Remember this", attachmentIds = new[] { note } }, Cancellation);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
            Assert.Equal(1, timeout.Calls);
        }

        using var server = new TextServer();
        using var reopened = new LocalHost(fixture, server);
        using var current = reopened.Client();
        var page = await current.GetFromJsonAsync<History.Result>(path, Cancellation);
        var question = Assert.Single(Assert.IsType<History.Result>(page).Messages);
        Assert.Equal(messageId, question.Id);
        Assert.True(question.CanRetry);
        Assert.Equal(nameof(AiFailure.ProviderUnavailable), question.LastFailureCode);
        using var changed = await current.PostAsJsonAsync(path, new { messageId, question = "Remember this" }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        await SelectAsync(current, "local-b");
        using var answer = await current.PostAsJsonAsync($"{path}/{messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, answer.StatusCode);
        var turn = Assert.IsType<Turn>(await answer.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(messageId, turn.Reply.ReplyToMessageId);
        Assert.Equal("returned-local-b", turn.Reply.Model);
        Assert.Equal(1, server.Calls);
        Assert.Contains("Selected note", server.Input);
        using var input = JsonDocument.Parse(Assert.IsType<string>(server.Input));
        Assert.Equal("Remember this", input.RootElement.GetProperty("question").GetString());
        Assert.Equal(0, input.RootElement.GetProperty("conversation").GetArrayLength());
        var saved = await current.GetFromJsonAsync<History.Result>(path, Cancellation);
        Assert.Equal(new[] { question with { CanRetry = false, LastFailureCode = null }, turn.Reply }, saved!.Messages);
    }

    [Theory]
    [InlineData(37, 0)]
    [InlineData(0, 12)]
    [InlineData(-1, 5)]
    public async Task Chat_usage_survives_reopening_and_replay_without_entering_the_prompt(int input, int output)
    {
        var id = (await SeedAsync()).Interaction;
        var path = $"/interactions/{id}/messages";
        Turn original;
        using (var server = new TextServer { Usage = (input, output) })
        using (var host = new LocalHost(fixture, server))
        using (var client = host.Client())
        {
            await SelectAsync(client, "local-a");
            original = await AskAsync(client, id, "First detail");
            Assert.Null(original.Question.InputTokens);
            Assert.Null(original.Question.OutputTokens);
            Assert.Equal(input < 0 ? null : input, original.Reply.InputTokens);
            Assert.Equal(output, original.Reply.OutputTokens);
            Assert.Equal(1, server.Calls);
        }

        using var next = new TextServer();
        using var reopened = new LocalHost(fixture, next);
        using var current = reopened.Client();
        var history = await current.GetFromJsonAsync<History.Result>(path, Cancellation);
        Assert.Equal(new[] { original.Question, original.Reply }, Assert.IsType<History.Result>(history).Messages);
        var request = new { messageId = original.Question.Id, question = original.Question.Content };
        using var replay = await current.PostAsJsonAsync(path, request, Cancellation);
        using var retry = await current.PostAsJsonAsync($"{path}/{request.messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(original, await replay.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(original, await retry.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(0, next.Calls);

        var later = await AskAsync(current, id, "Next detail");
        Assert.Null(later.Reply.InputTokens);
        Assert.Null(later.Reply.OutputTokens);
        Assert.Contains(original.Reply.Content, next.Input);
        Assert.DoesNotContain("inputTokens", next.Input, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("outputTokens", next.Input, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Chat_retry_lost_response_returns_original_without_provider_and_refuses_retargeting()
    {
        var seed = await SeedAsync();
        var path = $"/interactions/{seed.Interaction}/messages";
        var request = new { messageId = Guid.NewGuid(), question = "Lost response" };
        var gate = new CommitGate();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services => services.AddScoped<IFollowUpPersistence>(provider =>
            new AfterTurn(provider.GetRequiredService<AppDbContext>(), gate)));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var pending = client.PostAsJsonAsync(path, request, caller.Token);
        await gate.Committed.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        caller.Cancel();
        gate.Continue.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, server.Calls);

        using var otherServer = new TextServer();
        using var second = new LocalHost(fixture, otherServer);
        using var reopened = second.Client();
        using var disabled = await reopened.DeleteAsync("/ai-connection/selection", Cancellation);
        Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        using var replay = await reopened.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var turn = Assert.IsType<Turn>(await replay.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(request.messageId, turn.Question.Id);
        Assert.Equal(request.messageId, turn.Reply.ReplyToMessageId);
        Assert.Equal("returned-local-a", turn.Reply.Model);
        using var retry = await reopened.PostAsJsonAsync($"{path}/{request.messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(turn, await retry.Content.ReadFromJsonAsync<Turn>(Cancellation));
        using var conflict = await reopened.PostAsJsonAsync(path, new { request.messageId, question = "Changed" }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var otherId = Guid.NewGuid();
        database.Interactions.Add(new() { Id = otherId, UserProfileId = seed.Owner, Title = "Separate" });
        await database.SaveChangesAsync(Cancellation);
        using var wrong = await reopened.PostAsJsonAsync($"/interactions/{otherId}/messages/{request.messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        var foreign = await SeedAsync();
        using var otherOwner = second.Client();
        using var denied = await otherOwner.PostAsJsonAsync(
            $"/interactions/{foreign.Interaction}/messages/{request.messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(0, otherServer.Calls);
        Assert.Equal(2, await database.AnalysisConversationMessages.CountAsync(row => row.ChatId == seed.ChatId, Cancellation));
    }

    [Fact]
    public async Task Chat_retry_late_provider_failure_cannot_mark_a_committed_reply_as_failed()
    {
        var id = (await SeedAsync()).Interaction;
        var path = $"/interactions/{id}/messages";
        var request = new { messageId = Guid.NewGuid(), question = "Keep the winning reply" };
        using var slow = new TextServer { Pause = true, Fail = true };
        using var fast = new TextServer();
        using var first = new LocalHost(fixture, slow);
        using var second = new LocalHost(fixture, fast);
        using var client = first.Client();
        using var competing = second.Client();
        await SelectAsync(client, "local-a");

        var pending = client.PostAsJsonAsync(path, request, Cancellation);
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        Turn winner;
        try
        {
            using var success = await competing.PostAsJsonAsync(path, request, Cancellation);
            Assert.Equal(HttpStatusCode.Created, success.StatusCode);
            winner = Assert.IsType<Turn>(await success.Content.ReadFromJsonAsync<Turn>(Cancellation));
            Assert.False(pending.IsCompleted);
        }
        finally { slow.Continue.TrySetResult(); }
        using var failure = await pending;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);

        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await database.AnalysisConversationMessages.AsNoTracking()
            .Where(row => row.Chat.InteractionId == id).OrderBy(row => row.CreatedAt).ToListAsync(Cancellation);
        Assert.Equal(2, rows.Count);
        Assert.Equal(request.messageId, rows[0].Id);
        Assert.Equal(request.question, rows[0].Content);
        Assert.Equal("user", rows[0].Role);
        Assert.Null(rows[0].LastFailureCode);
        Assert.Equal(winner.Reply.Id, rows[1].Id);
        Assert.Equal(winner.Reply.Content, rows[1].Content);
        Assert.Equal("assistant", rows[1].Role);
        Assert.Equal(request.messageId, rows[1].ReplyToMessageId);

        var page = Assert.IsType<History.Result>(await client.GetFromJsonAsync<History.Result>(path, Cancellation));
        Assert.Equal(new[] { winner.Question, winner.Reply }, page.Messages);
        Assert.Null(page.Messages[0].LastFailureCode);
        Assert.False(page.Messages[0].CanRetry);
        Assert.Equal(request.messageId, page.Messages[1].ReplyToMessageId);
        using var replay = await client.PostAsJsonAsync($"{path}/{request.messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(winner, await replay.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(1, slow.Calls);
        Assert.Equal(1, fast.Calls);
    }

    [Fact]
    public async Task Chat_retry_two_hosts_return_one_committed_reply()
    {
        var id = (await SeedAsync()).Interaction;
        var path = $"/interactions/{id}/messages";
        var request = new { messageId = Guid.NewGuid(), question = "Only once in history" };
        using var slow = new TextServer { Pause = true };
        using var fast = new TextServer();
        using var first = new LocalHost(fixture, slow);
        using var second = new LocalHost(fixture, fast);
        using var client = first.Client();
        using var competing = second.Client();
        await SelectAsync(client, "local-a");
        var pending = client.PostAsJsonAsync(path, request, Cancellation);
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        Turn winner;
        try
        {
            using var success = await competing.PostAsJsonAsync(path, request, Cancellation);
            Assert.Equal(HttpStatusCode.Created, success.StatusCode);
            winner = Assert.IsType<Turn>(await success.Content.ReadFromJsonAsync<Turn>(Cancellation));
        }
        finally { slow.Continue.TrySetResult(); }
        using var replay = await pending;
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(winner, await replay.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(1, slow.Calls);
        Assert.Equal(1, fast.Calls);
        var page = await client.GetFromJsonAsync<History.Result>(path, Cancellation);
        Assert.Equal(new[] { winner.Question, winner.Reply }, page!.Messages);
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        database.AnalysisConversationMessages.Add(new() { Id = Guid.NewGuid(), ChatId = await SituationChatAsync(database, id),
            Role = "assistant", Content = "Duplicate", ReplyToMessageId = request.messageId });
        await Assert.ThrowsAsync<DbUpdateException>(() => database.SaveChangesAsync(Cancellation));
        Assert.Equal(2, await database.AnalysisConversationMessages.CountAsync(row => row.Chat.InteractionId == id, Cancellation));
    }

    [Fact]
    public async Task FollowUp_committed_turn_keeps_original_201_after_owner_switch()
    {
        var seed = await SeedAsync();
        var id = seed.Interaction;
        var other = await fixture.CreateUserProfileAsync("Other", select: false);
        using var server = new TextServer();
        var gate = new CommitGate();
        using var host = new LocalHost(fixture, server, services => services.AddScoped<IFollowUpPersistence>(provider =>
            new AfterTurn(provider.GetRequiredService<AppDbContext>(), gate)));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var pending = AskAsync(client, id, "Keep this turn");
        await gate.Committed.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        await using var scope = host.Application.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        try
        {
            Assert.Equal(2, await database.AnalysisConversationMessages.CountAsync(row => row.Chat.InteractionId == id, Cancellation));
            var selector = scope.ServiceProvider.GetRequiredService<LocalProfileSelectionService>();
            var current = await selector.GetAsync(Cancellation);
            await selector.SelectAsync(other, current.Version, Cancellation);
        }
        finally { gate.Continue.TrySetResult(); }
        var turn = await pending;
        Assert.Equal(id, turn.Reply.InteractionId);
        Assert.Equal("Keep this turn", turn.Question.Content);
        Assert.Equal(1, server.Calls);
        Assert.Equal(new[] { turn.Question.Id, turn.Reply.Id }, await database.AnalysisConversationMessages
            .Where(row => row.Chat.InteractionId == id).OrderBy(row => row.CreatedAt).Select(row => row.Id).ToListAsync(Cancellation));
    }

    private sealed class AfterTurn(AppDbContext database, CommitGate gate) : IFollowUpPersistence
    {
        private readonly FollowUpPersistence inner = new(database);

        public Task<IReadOnlyList<Message>> ReadNewestAsync(Guid owner, Guid interactionId, int offset, int take,
            int characterLimit, CancellationToken token, Guid? excludeQuestion = null) =>
            inner.ReadNewestAsync(owner, interactionId, offset, take, characterLimit, token, excludeQuestion);

        public Task<SavedQuestion> PrepareAsync(Guid owner, Guid interactionId, Guid messageId, QuestionInput? input,
            Func<CancellationToken, Task> validate, CancellationToken token) =>
            inner.PrepareAsync(owner, interactionId, messageId, input, validate, token);

        public Task RecordFailureAsync(Guid owner, Message question, AiFailure failure, CancellationToken token) =>
            inner.RecordFailureAsync(owner, question, failure, token);

        public Task<ConversationContext> SnapshotAsync(Func<CancellationToken, Task<ConversationContext>> build,
            CancellationToken token) => inner.SnapshotAsync(build, token);

        public async Task<Delivery> AppendAsync(Guid owner, SavedQuestion question, Message reply, Func<CancellationToken, Task> verify,
            Func<CancellationToken, Task<IAiExecutionLease>> acquire, CancellationToken token)
        {
            var result = await inner.AppendAsync(owner, question, reply, verify, acquire, token);
            Assert.Null(database.Database.CurrentTransaction);
            gate.Committed.TrySetResult();
            await gate.Continue.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
            Assert.True(token.IsCancellationRequested);
            return result;
        }
    }

    private sealed class FailedCommit : Exception;

    private sealed class FailTurnCommit : DbTransactionInterceptor
    {
        public AppDbContext? Target { get; set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context == Target && Target?.ChangeTracker.Entries<AnalysisConversationMessage>().Any(entry => entry.Entity.Role == "assistant") == true)
                throw new FailedCommit();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class TextServer : HttpMessageHandler
    {
        public string? FirstAnswer { get; init; }
        public (int Input, int Output)? Usage { get; init; }
        public int Calls { get; private set; }
        public bool Fail { get; init; }
        public bool Timeout { get; init; }
        public bool Pause { get; init; }
        public Action? Check { get; set; }
        public string? Instructions { get; private set; }
        public string? Input { get; private set; }
        public JsonElement Parts { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"local-a"},{"id":"local-b"}]}""") };
            Check?.Invoke();
            Calls++;
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var body = payload.RootElement;
            Assert.False(body.TryGetProperty("response_format", out _));
            var model = body.GetProperty("model").GetString();
            var messages = body.GetProperty("messages");
            Instructions = messages[0].GetProperty("content").GetString();
            Parts = messages[1].GetProperty("content").Clone();
            Input = Parts[0].GetProperty("text").GetString();
            Started.TrySetResult();
            if (Pause) await Continue.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
            if (Timeout) throw new TaskCanceledException();
            if (Fail) return new(HttpStatusCode.ServiceUnavailable);
            var answer = Calls == 1 && FirstAnswer is not null ? FirstAnswer : $"Answer for {model}";
            var choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = answer } } };
            var content = Usage is { } counts
                ? JsonContent.Create(new { model = $"returned-{model}", choices,
                    usage = new { prompt_tokens = counts.Input, completion_tokens = counts.Output } })
                : JsonContent.Create(new { model = $"returned-{model}", choices });
            return new(HttpStatusCode.OK) { Content = content };
        }
    }
}
