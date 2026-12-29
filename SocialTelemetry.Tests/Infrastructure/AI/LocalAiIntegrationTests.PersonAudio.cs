using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.Transcription;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using PutTranscript = SocialTelemetry.Application.Features.Interactions.PutTranscript;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.People;
using SocialTelemetry.Infrastructure.Persistence;
using History = SocialTelemetry.Application.Features.Analysis.FollowUp.GetMessages;
using Transcript = SocialTelemetry.Api.Features.Interactions.GetTranscript.Response;
using TranscriptionResult = SocialTelemetry.Api.Features.Interactions.TranscribeAttachment.Response;

namespace SocialTelemetry.Tests.Infrastructure.AI;

public abstract partial class LocalAiIntegrationTestsContract<TFixture>
{
    private static readonly byte[] AdvisorAudio = "RIFF1234WAVEsynthetic"u8.ToArray();

    [Theory]
    [InlineData("pending")]
    [InlineData("during-read")]
    [InlineData("disabled")]
    public async Task Person_audio_retained_confirmation_preserves_unsaved_text_and_review_state(string mode)
    {
        var seed = await SeedAsync();
        using var server = new TextServer();
        var gate = new TranscriptReadGate();
        using var host = new LocalHost(fixture, server, services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(gate)));
        using var client = host.Client();
        var audio = await UploadAdvisorAudioAsync(client, seed.Person);
        await using var scope = host.Application.Services.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, seed.Owner);
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var save = scope.ServiceProvider.GetRequiredService<PutTranscript.Scenario>();
        var created = await save.ExecuteAsync(new() { AttachmentId = audio, CorrectedText = "Original" },
            Cancellation, seed.Person);
        var tracked = created.Transcript;
        var version = tracked.Version;
        var text = database.Entry(tracked).Property(row => row.CorrectedText);
        var confirm = new PutTranscript.Input { AttachmentId = audio, ExpectedVersion = version, ConfirmReviewed = true };
        if (mode == "during-read") gate.Target = database;
        else if (mode == "disabled") database.ChangeTracker.AutoDetectChangesEnabled = false;
        else tracked.CorrectedText = "Unsaved";

        var attempt = save.ExecuteAsync(confirm, Cancellation, seed.Person);
        if (mode == "during-read")
        {
            try
            {
                await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
                tracked.CorrectedText = "Unsaved";
            }
            finally { gate.Release.TrySetResult(); }
        }
        await Assert.ThrowsAsync<ConflictException>(() => attempt);
        Assert.Null(database.Database.CurrentTransaction);
        Assert.Equal(mode != "disabled", database.ChangeTracker.AutoDetectChangesEnabled);
        Assert.Equal("Original", text.OriginalValue);
        Assert.Equal(mode == "disabled" ? "Original" : "Unsaved", text.CurrentValue);
        Assert.Equal(mode != "disabled", text.IsModified);
        Assert.Equal(version, tracked.Version);
        Assert.Equal(TranscriptReviewStatus.Unreviewed, tracked.ReviewStatus);

        await using var fresh = fixture.CreateAsyncScope();
        var stored = await fresh.ServiceProvider.GetRequiredService<AppDbContext>().AttachmentTranscripts
            .AsNoTracking().SingleAsync(row => row.AttachmentId == audio, Cancellation);
        Assert.Equal("Original", stored.CorrectedText);
        Assert.Equal(version, stored.Version);
        Assert.Equal(TranscriptReviewStatus.Unreviewed, stored.ReviewStatus);
        Assert.Null(stored.ReviewedAt);
    }

    [Fact]
    public async Task Person_audio_retained_clean_confirmation_uses_latest_durable_edit_and_version()
    {
        var seed = await SeedAsync();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        var audio = await UploadAdvisorAudioAsync(client, seed.Person);
        await using var retained = fixture.CreateAsyncScope();
        await BindAsync(retained.ServiceProvider, seed.Owner);
        var database = retained.ServiceProvider.GetRequiredService<AppDbContext>();
        var save = retained.ServiceProvider.GetRequiredService<PutTranscript.Scenario>();
        var first = await save.ExecuteAsync(new() { AttachmentId = audio, CorrectedText = "Original" },
            Cancellation, seed.Person);
        var tracked = first.Transcript;
        var version = tracked.Version;
        await using var writer = fixture.CreateAsyncScope();
        await BindAsync(writer.ServiceProvider, seed.Owner);
        var edit = await writer.ServiceProvider.GetRequiredService<PutTranscript.Scenario>().ExecuteAsync(new()
        {
            AttachmentId = audio, ExpectedVersion = version, CorrectedText = "Revised"
        }, Cancellation, seed.Person);
        Assert.Equal(TranscriptReviewStatus.Unreviewed, edit.Transcript.ReviewStatus);
        Assert.NotEqual(version, edit.Transcript.Version);
        Assert.Equal("Original", tracked.CorrectedText);
        await Assert.ThrowsAsync<ConflictException>(() => save.ExecuteAsync(new()
        {
            AttachmentId = audio, ExpectedVersion = version, ConfirmReviewed = true
        }, Cancellation, seed.Person));
        Assert.Null(database.Database.CurrentTransaction);
        var confirmed = await save.ExecuteAsync(new()
        {
            AttachmentId = audio, ExpectedVersion = edit.Transcript.Version, ConfirmReviewed = true
        }, Cancellation, seed.Person);
        Assert.Same(tracked, confirmed.Transcript);
        Assert.Equal("Revised", tracked.CorrectedText);
        Assert.Equal("Revised", database.Entry(tracked).Property(row => row.CorrectedText).OriginalValue);
        Assert.False(database.ChangeTracker.HasChanges());
        var stored = await database.AttachmentTranscripts.AsNoTracking().SingleAsync(row => row.AttachmentId == audio, Cancellation);
        Assert.Equal("Revised", stored.CorrectedText);
        Assert.Equal(TranscriptReviewStatus.Reviewed, stored.ReviewStatus);
        Assert.NotNull(stored.ReviewedAt);
        Assert.NotEqual(edit.Transcript.Version, stored.Version);
        Assert.Equal(tracked.Version, stored.Version);
    }

    private sealed class TranscriptReadGate : DbCommandInterceptor
    {
        public AppDbContext? Target { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Target is not null && eventData.Context == Target && command.Transaction is not null &&
                command.CommandText.Contains(nameof(AttachmentTranscript.CorrectedText), StringComparison.Ordinal))
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class AdvisorSpeech : ISpeechToTextClient
    {
        public int Calls { get; private set; }

        public async Task<SpeechToTextResult> TranscribeAsync(Stream audio, CancellationToken cancellationToken)
        {
            Calls++;
            using var copy = new MemoryStream();
            await audio.CopyToAsync(copy, cancellationToken);
            Assert.Equal(AdvisorAudio, copy.ToArray());
            return new SpeechToTextResult("Initial speech", "fake", "synthetic", "v1");
        }
    }

    private static Task<Guid> UploadAdvisorAudioAsync(HttpClient client, Guid person) =>
        UploadPersonAsync(client, person, AttachmentType.Audio, AdvisorAudio, mimeType: "audio/wav");

    private static async Task<Transcript> SaveReviewedAudioAsync(HttpClient client, string path, Guid? version = null)
    {
        using var edit = await client.PutAsJsonAsync(path,
            new { expectedVersion = version, correctedText = "Reviewed words" }, Cancellation);
        Assert.Equal(version.HasValue ? HttpStatusCode.OK : HttpStatusCode.Created, edit.StatusCode);
        var changed = await edit.Content.ReadFromJsonAsync<Transcript>(Cancellation);
        Assert.Equal(TranscriptReviewStatus.Unreviewed, changed!.ReviewStatus);
        using var review = await client.PutAsJsonAsync(path,
            new { expectedVersion = changed.Version, confirmReviewed = true }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        var current = await client.GetFromJsonAsync<Transcript>(path, Cancellation);
        Assert.Equal(TranscriptReviewStatus.Reviewed, current!.ReviewStatus);
        Assert.Equal("Reviewed words", current.EffectiveText);
        return current;
    }

    [Fact]
    public async Task Person_audio_explicit_transcription_review_retry_and_replay_use_only_normalized_evidence()
    {
        var seed = await SeedAsync();
        var speech = new AdvisorSpeech();
        var messageId = Guid.NewGuid();
        var path = AdvisorPath(seed.Person);
        Guid audio;
        using (var timeout = new TextServer { Timeout = true })
        using (var host = new LocalHost(fixture, timeout, services => services.AddSingleton<ISpeechToTextClient>(speech)))
        using (var client = host.Client())
        {
            await SelectAsync(client, "local-a");
            audio = await UploadAdvisorAudioAsync(client, seed.Person);
            var source = $"/people/{seed.Person}/attachments/{audio}";
            var request = new { messageId, question = "Listen", attachmentIds = new[] { audio } };
            using var missing = await client.PostAsJsonAsync(path, request, Cancellation);
            Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
            Assert.Equal(0, speech.Calls);
            using var transcription = await client.PostAsJsonAsync($"{source}/transcribe", new { }, Cancellation);
            Assert.Equal(HttpStatusCode.Created, transcription.StatusCode);
            var generated = await transcription.Content.ReadFromJsonAsync<TranscriptionResult>(Cancellation);
            Assert.Equal(TranscriptReviewStatus.Unreviewed, generated!.ReviewStatus);
            using var unreviewed = await client.PostAsJsonAsync(path, request, Cancellation);
            Assert.Equal(HttpStatusCode.Conflict, unreviewed.StatusCode);
            Assert.Empty((await client.GetFromJsonAsync<History.Result>(path, Cancellation))!.Messages);
            var reviewed = await SaveReviewedAudioAsync(client, $"{source}/transcript", generated.Version);
            Assert.Equal("Initial speech", reviewed.GeneratedText);
            using var reused = await client.PostAsJsonAsync($"{source}/transcribe", new { }, Cancellation);
            Assert.Equal(HttpStatusCode.OK, reused.StatusCode);
            var stored = await reused.Content.ReadFromJsonAsync<TranscriptionResult>(Cancellation);
            Assert.True(stored!.Reused);
            Assert.Equal(reviewed.Version, stored.Version);
            using var failure = await client.PostAsJsonAsync(path, request, Cancellation);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
            Assert.Equal(1, timeout.Calls);
        }

        using var server = new TextServer();
        using var reopened = new LocalHost(fixture, server, services => services.AddSingleton<ISpeechToTextClient>(speech));
        using var current = reopened.Client();
        using var retry = await current.PostAsJsonAsync($"{path}/{messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var turn = await retry.Content.ReadFromJsonAsync<Turn>(Cancellation);
        Assert.Equal(audio, Assert.Single(turn!.Question.AttachmentIds!));
        Assert.Equal(messageId, turn.Reply.ReplyToMessageId);
        Assert.Single(server.Parts.EnumerateArray());
        Assert.Contains("Reviewed words", server.Input);
        Assert.DoesNotContain("Initial speech", server.Input);
        Assert.DoesNotContain(Convert.ToBase64String(AdvisorAudio), server.Input);
        Assert.DoesNotContain("Reviewed words", server.Instructions);
        using var replay = await current.PostAsJsonAsync($"{path}/{messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(turn.Reply.Id, (await replay.Content.ReadFromJsonAsync<Turn>(Cancellation))!.Reply.Id);
        Assert.Equal(1, server.Calls);
        Assert.Equal(1, speech.Calls);
    }

    [Fact]
    public async Task Person_audio_wrong_owner_chat_status_and_stale_digest_refuse_before_generation()
    {
        var foreign = await SeedAsync();
        var speech = new AdvisorSpeech();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server, services => services.AddSingleton<ISpeechToTextClient>(speech));
        using var previous = host.Client();
        var foreignAudio = await UploadAdvisorAudioAsync(previous, foreign.Person);
        await SaveReviewedAudioAsync(previous, $"/people/{foreign.Person}/attachments/{foreignAudio}/transcript");
        var seed = await SeedAsync();
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await UploadPersonAsync(client, seed.Person, AttachmentType.Audio, AdvisorPng, HttpStatusCode.BadRequest, "audio/wav");
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Chats.AnyAsync(row => row.PersonId == seed.Person, Cancellation));
        var other = new Person { Id = Guid.NewGuid(), UserProfileId = seed.Owner, DisplayName = "Other" };
        db.People.Add(other);
        await db.SaveChangesAsync(Cancellation);
        var otherAudio = await UploadAdvisorAudioAsync(client, other.Id);
        var situation = await UploadAsync(client, seed.Interaction, AttachmentType.Audio, AdvisorAudio);
        foreach (var id in new[] { foreignAudio, otherAudio, situation })
        {
            var source = $"/people/{seed.Person}/attachments/{id}";
            using var read = await client.GetAsync($"{source}/transcript", Cancellation);
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
            using var write = await client.PutAsJsonAsync($"{source}/transcript", new { correctedText = "Other" }, Cancellation);
            Assert.Equal(HttpStatusCode.NotFound, write.StatusCode);
            using var speechRequest = await client.PostAsJsonAsync($"{source}/transcribe", new { }, Cancellation);
            Assert.Equal(HttpStatusCode.NotFound, speechRequest.StatusCode);
            await RefuseAsync(id, HttpStatusCode.BadRequest);
        }
        var own = await UploadAdvisorAudioAsync(client, seed.Person);
        await SaveReviewedAudioAsync(client, $"/people/{seed.Person}/attachments/{own}/transcript");
        var transcript = await db.AttachmentTranscripts.SingleAsync(row => row.AttachmentId == own, Cancellation);
        transcript.SourceSha256 = new string('0', 64);
        await db.SaveChangesAsync(Cancellation);
        await RefuseAsync(own, HttpStatusCode.Conflict);
        var file = await db.InteractionAttachments.SingleAsync(row => row.Id == own, Cancellation);
        file.Status = AttachmentStatus.Deleting;
        await db.SaveChangesAsync(Cancellation);
        await RefuseAsync(own, HttpStatusCode.Conflict);
        using var unavailable = await client.GetAsync($"/people/{seed.Person}/attachments/{own}/transcript", Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
        Assert.Equal(0, speech.Calls);
        Assert.Equal(0, server.Calls);
        Assert.Empty((await client.GetFromJsonAsync<History.Result>(AdvisorPath(seed.Person), Cancellation))!.Messages);

        async Task RefuseAsync(Guid id, HttpStatusCode expected)
        {
            using var rejected = await client.PostAsJsonAsync(AdvisorPath(seed.Person),
                new { messageId = Guid.NewGuid(), question = "Check", attachmentIds = new[] { id } }, Cancellation);
            Assert.Equal(expected, rejected.StatusCode);
        }
    }

    [Fact]
    public async Task Person_audio_review_version_change_blocks_late_reply()
    {
        var seed = await SeedAsync();
        using var server = new TextServer { Pause = true };
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var audio = await UploadAdvisorAudioAsync(client, seed.Person);
        var path = $"/people/{seed.Person}/attachments/{audio}/transcript";
        var reviewed = await SaveReviewedAudioAsync(client, path);
        var pending = client.PostAsJsonAsync(AdvisorPath(seed.Person),
            new { messageId = Guid.NewGuid(), question = "Check", attachmentIds = new[] { audio } }, Cancellation);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        try
        {
            using var change = await client.PutAsJsonAsync(path,
                new { expectedVersion = reviewed.Version, confirmReviewed = true }, Cancellation);
            Assert.Equal(HttpStatusCode.OK, change.StatusCode);
            var changed = await change.Content.ReadFromJsonAsync<Transcript>(Cancellation);
            Assert.NotEqual(reviewed.Version, changed!.Version);
            Assert.Equal(reviewed.EffectiveText, changed.EffectiveText);
        }
        finally { server.Continue.TrySetResult(); }
        using var stale = await pending;
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var question = Assert.Single((await client.GetFromJsonAsync<History.Result>(AdvisorPath(seed.Person), Cancellation))!.Messages);
        Assert.Equal("StaleContext", question.LastFailureCode);
        Assert.True(question.CanRetry);
    }
}
