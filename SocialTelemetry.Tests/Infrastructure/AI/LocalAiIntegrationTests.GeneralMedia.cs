using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Contracts.Transcription;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Infrastructure.AI;
using SocialTelemetry.Infrastructure.Persistence;
using History = SocialTelemetry.Application.Features.Analysis.FollowUp.GetMessages;
using Transcript = SocialTelemetry.Api.Features.Interactions.GetTranscript.Response;

namespace SocialTelemetry.Tests.Infrastructure.AI;

public abstract partial class LocalAiIntegrationTestsContract<TFixture>
{
    private static async Task<Guid> UploadGeneralAsync(HttpClient client, Guid chat, AttachmentType type,
        HttpStatusCode expected = HttpStatusCode.Created)
    {
        var audio = type == AttachmentType.Audio;
        using var form = new MultipartFormDataContent { { new StringContent(type.ToString()), "Type" } };
        var file = new ByteArrayContent(audio ? AdvisorAudio : AdvisorPng);
        file.Headers.ContentType = new(audio ? "audio/wav" : "image/png");
        form.Add(file, "File", audio ? "clip.wav" : "shot.png");
        using var response = await client.PostAsync($"/advisor/chats/{chat}/attachments", form, Cancellation);
        Assert.Equal(expected, response.StatusCode);
        if (expected != HttpStatusCode.Created) return Guid.Empty;
        var metadata = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(chat, metadata.GetProperty("chatId").GetGuid());
        Assert.False(metadata.TryGetProperty("personId", out _));
        Assert.False(metadata.TryGetProperty("storageKey", out _));
        return metadata.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task General_media_retry_keeps_explicit_screenshot_and_verified_sources_separate()
    {
        var seed = await SeedAsync();
        using var server = new TextServer { FirstAnswer = $"See [source:person:{seed.Person}]" };
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<LocalAiOptions>(options => options.CompatibilityProfiles[0].Vision = AiCapabilitySupport.Unknown));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        var path = GeneralPath(chat);
        var image = await UploadGeneralAsync(client, chat, AttachmentType.Screenshot);
        var request = new { messageId = Guid.NewGuid(), question = $"Explain {seed.Person}", attachmentIds = new[] { image } };
        using var refused = await client.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(0, server.Calls);
        var pending = Assert.Single((await client.GetFromJsonAsync<History.Result>(path, Cancellation))!.Messages);
        Assert.Equal("CapabilityMissing", pending.LastFailureCode);
        Assert.Equal(image, Assert.Single(pending.AttachmentIds!));

        await SelectAsync(client, "local-b");
        using var retry = await client.PostAsJsonAsync($"{path}/{request.messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var turn = Assert.IsType<Turn>(await retry.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(chat, turn.Question.GeneralChatId);
        Assert.Equal(image, Assert.Single(turn.Question.AttachmentIds!));
        Assert.Equal(new MessageSource("person", seed.Person, "Synthetic participant", true), Assert.Single(turn.Reply.Sources!));
        Assert.Equal(3, server.Parts.GetArrayLength());
        Assert.Equal($"Evidence ID: {image}", server.Parts[1].GetProperty("text").GetString());
        Assert.Equal($"data:image/png;base64,{Convert.ToBase64String(AdvisorPng)}",
            server.Parts[2].GetProperty("image_url").GetProperty("url").GetString());

        using var reopened = host.Client();
        using var replay = await reopened.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var saved = Assert.IsType<Turn>(await replay.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(turn.Reply.Id, saved.Reply.Id);
        Assert.Equal(image, Assert.Single(saved.Question.AttachmentIds!));
        Assert.Equal(turn.Reply.Sources, saved.Reply.Sources);
        using var changed = await reopened.PostAsJsonAsync(path, new { request.messageId, request.question }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal(1, server.Calls);
        await GeneralTurnAsync(reopened, chat, "Text only");
        Assert.Single(server.Parts.EnumerateArray());
    }

    [Fact]
    public async Task General_media_review_is_explicit_and_late_transcript_change_requires_retry_without_more_speech_calls()
    {
        await SeedAsync();
        var speech = new AdvisorSpeech();
        using var server = new TextServer { Pause = true };
        using var host = new LocalHost(fixture, server, services => services.AddSingleton<ISpeechToTextClient>(speech));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        var path = GeneralPath(chat);
        var audio = await UploadGeneralAsync(client, chat, AttachmentType.Audio);
        var source = $"/advisor/chats/{chat}/attachments/{audio}";
        var request = new { messageId = Guid.NewGuid(), question = "Listen", attachmentIds = new[] { audio } };
        using var missing = await client.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Equal(0, speech.Calls);
        using var transcribe = await client.PostAsJsonAsync($"{source}/transcribe", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, transcribe.StatusCode);
        var transcript = $"{source}/transcript";
        var initial = await client.GetFromJsonAsync<Transcript>(transcript, Cancellation);
        Assert.Equal(TranscriptReviewStatus.Unreviewed, initial!.ReviewStatus);
        using var unreviewed = await client.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, unreviewed.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<History.Result>(path, Cancellation))!.Messages);
        Assert.Equal(0, server.Calls);
        var reviewed = await SaveReviewedAudioAsync(client, transcript, initial.Version);
        var pending = client.PostAsJsonAsync(path, request, Cancellation);
        try
        {
            await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
            using var change = await client.PutAsJsonAsync(transcript,
                new { expectedVersion = reviewed.Version, confirmReviewed = true }, Cancellation);
            Assert.Equal(HttpStatusCode.OK, change.StatusCode);
            var current = await client.GetFromJsonAsync<Transcript>(transcript, Cancellation);
            Assert.NotEqual(reviewed.Version, current!.Version);
            Assert.Equal(reviewed.EffectiveText, current.EffectiveText);
        }
        finally { server.Continue.TrySetResult(); }
        using var stale = await pending;
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var question = Assert.Single((await client.GetFromJsonAsync<History.Result>(path, Cancellation))!.Messages);
        Assert.Equal("StaleContext", question.LastFailureCode);
        Assert.True(question.CanRetry);
        using var retry = await client.PostAsJsonAsync($"{path}/{request.messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var turn = Assert.IsType<Turn>(await retry.Content.ReadFromJsonAsync<Turn>(Cancellation));
        Assert.Equal(audio, Assert.Single(turn.Question.AttachmentIds!));
        Assert.Equal(request.messageId, turn.Reply.ReplyToMessageId);
        Assert.Single(server.Parts.EnumerateArray());
        Assert.Contains("Reviewed words", server.Input);
        Assert.DoesNotContain("Initial speech", server.Input);
        Assert.DoesNotContain(Convert.ToBase64String(AdvisorAudio), server.Input);
        Assert.Equal(2, server.Calls);
        Assert.Equal(1, speech.Calls);
    }

    [Fact]
    public async Task General_media_rejects_foreign_other_chat_and_non_ready_files_before_question_or_inference()
    {
        await SeedAsync();
        var speech = new AdvisorSpeech();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services => services.AddSingleton<ISpeechToTextClient>(speech));
        using var previous = host.Client();
        var foreign = await CreateGeneralAsync(previous);
        var foreignImage = await UploadGeneralAsync(previous, foreign, AttachmentType.Image);
        var seed = await SeedAsync();
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var chat = await CreateGeneralAsync(client);
        var other = await CreateGeneralAsync(client);
        var audio = await UploadGeneralAsync(client, other, AttachmentType.Audio);
        var contactImage = await UploadPersonAsync(client, seed.Person);
        await UploadGeneralAsync(client, foreign, AttachmentType.Image, HttpStatusCode.NotFound);
        await UploadGeneralAsync(client, seed.ChatId, AttachmentType.Image, HttpStatusCode.NotFound);
        await UploadGeneralAsync(client, Guid.NewGuid(), AttachmentType.Image, HttpStatusCode.NotFound);
        var wrong = $"/advisor/chats/{chat}/attachments/{audio}";
        using var transcribe = await client.PostAsJsonAsync($"{wrong}/transcribe", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, transcribe.StatusCode);
        using var edit = await client.PutAsJsonAsync($"{wrong}/transcript", new { correctedText = "Wrong" }, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, edit.StatusCode);
        var path = GeneralPath(chat);
        foreach (var id in new[] { foreignImage, audio, contactImage })
        {
            using var refused = await client.PostAsJsonAsync(path,
                new { messageId = Guid.NewGuid(), question = "Check", attachmentIds = new[] { id } }, Cancellation);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        var image = await UploadGeneralAsync(client, chat, AttachmentType.Image);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var file = await db.InteractionAttachments.SingleAsync(row => row.Id == image, Cancellation);
        Assert.Equal(chat, file.ChatId);
        Assert.Null(file.InteractionId);
        Assert.Equal(AttachmentStatus.Ready, file.Status);
        file.Status = AttachmentStatus.Deleting;
        await db.SaveChangesAsync(Cancellation);
        using var deleting = await client.PostAsJsonAsync(path,
            new { messageId = Guid.NewGuid(), question = "Check", attachmentIds = new[] { image } }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, deleting.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<History.Result>(path, Cancellation))!.Messages);
        Assert.Equal(0, server.Calls);
        Assert.Equal(0, speech.Calls);
    }
}
