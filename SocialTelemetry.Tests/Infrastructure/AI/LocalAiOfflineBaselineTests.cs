using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Features.AiSelection;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.People;
using SocialTelemetry.Infrastructure.AI;
using SocialTelemetry.Infrastructure.Persistence;
using SocialTelemetry.Infrastructure.Transcription;
using SocialTelemetry.Tests.Features.People;
using AnalysisResponse = SocialTelemetry.Api.Features.Analysis.AnalyzeInteraction.Response;
using TranscriptResponse = SocialTelemetry.Api.Features.Interactions.TranscribeAttachment.Response;
using AttachmentResponse = SocialTelemetry.Api.Features.Interactions.AddAttachment.Response;

namespace SocialTelemetry.Tests.Infrastructure.AI;

// Opt-in only: actual portable Qwen and whisper processes, never a production DI switch.
public abstract class LocalAiOfflineBaselineTestsContract<TFixture>(TFixture fixture) : IClassFixture<TFixture>
    where TFixture : PeopleApiFixture
{
    public static bool BaselineEnabled => Environment.GetEnvironmentVariable("SOCIALTELEMETRY_LOCAL_BASELINE") == "1";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact(SkipUnless = nameof(BaselineEnabled), Skip = "Explicit real Qwen/Whisper offline baseline requires isolated prepared runtimes.")]
    public async Task Real_Qwen_text_image_and_reviewed_independent_Whisper_transcript_pass_product_schema()
    {
        var endpoint = Required("SOCIALTELEMETRY_LOCAL_ENDPOINT");
        var model = Required("SOCIALTELEMETRY_LOCAL_MODEL");
        Assert.True(LocalAiOptions.IsLoopbackEndpoint(endpoint));
        var owner = await fixture.CreateUserProfileAsync("Synthetic offline baseline");
        var person = Guid.NewGuid();
        await using (var scope = fixture.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            database.People.Add(new Person { Id = person, UserProfileId = owner, DisplayName = "Synthetic participant", Notes = "Only synthetic test data." });
            await database.SaveChangesAsync(Cancellation);
        }
        var testRoot = Path.GetFullPath(Path.Combine(fixture.AttachmentStorageDirectory, ".."));
        using var application = fixture.WithServices(services =>
        {
            services.Configure<LocalAiOptions>(options =>
            {
                options.Enabled = true; options.BaseUri = endpoint; options.InferenceTimeout = TimeSpan.FromMinutes(15);
                options.CompatibilityProfiles = [new() { ModelId = model, Text = AiCapabilitySupport.Supported,
                    Vision = AiCapabilitySupport.Supported, StructuredOutput = AiCapabilitySupport.Supported }];
            });
            services.Configure<WhisperCppOptions>(options =>
            {
                options.FfmpegExecutable = Required("SOCIALTELEMETRY_BASELINE_FFMPEG");
                options.WhisperExecutable = Required("SOCIALTELEMETRY_BASELINE_WHISPER");
                options.ModelFile = Required("SOCIALTELEMETRY_BASELINE_WHISPER_MODEL");
                options.ModelId = "large-v3-turbo-q5_0";
                options.TemporaryDirectory = Path.Combine(testRoot, "transcription-temp");
            });
            services.AddSingleton<IStartupFilter>(new Loopback());
        });
        using var client = application.CreateClient(new() { BaseAddress = new("http://127.0.0.1:5059"), AllowAutoRedirect = false });
        client.Timeout = TimeSpan.FromMinutes(20);
        fixture.ConfigureProfileClient(client);
        client.DefaultRequestHeaders.Add("X-SocialTelemetry-Local", "1");
        using (var selected = await client.PutAsJsonAsync("/ai-connection/selection", new SelectionInput(LocalAiConfiguration.ProviderId, model), Cancellation))
            Assert.Equal(HttpStatusCode.OK, selected.StatusCode);

        var textInteraction = await InteractionAsync(owner, person, "A participant thanked me for explaining a difficult topic. I was unsure how to reply.");
        var textResult = await AnalyzeAsync(client, textInteraction,
            "Give a cautious interpretation and a possible reply. Suggest a Notes update for the supplied participant if justified; it remains Pending, never a confirmed fact.");

        var imageInteraction = await InteractionAsync(owner, person, "The attached synthetic test picture has two coloured panels. Discuss only what is visible.");
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAIAAAABACAIAAABdtOgoAAAA10lEQVR4nO3RwQkAQRCEwMk/6bsg9lE0CP4VvO9uGu1/Rvsb4BMasIz2N8AnNGAa7W+AT2jAMtrfAJ/QgGm0vwE+oQHLaH8DfEIDptH+BviEBiyj/Q3wCQ2YRvsb4BMasIz2N8AnNGAa7W+AT2jAMtrfAJ/QgGm0vwE+oQHLaH8DfEIDptH+BviEBiyj/Q3wCQ2YRvsb4BMasIz2N8AnNGAa7W+AT2jAMtrfAJ/QgGm0vwE+oQHLaH8DfEIDptH+BviEBiyj/Q3wCQ2YRvsb4BMasMz5hCd+R0rh0lIma2cAAAAASUVORK5CYII=");
        await UploadAsync(client, imageInteraction, AttachmentType.Image, image, "synthetic-panels.png", "image/png");
        var imageResult = await AnalyzeAsync(client, imageInteraction, "Describe the visible colours in the test picture; distinguish visual observations from social interpretations.");
        var visualText = imageResult.Result.Summary + " " + string.Join(" ", imageResult.Result.ObservedFacts);
        Assert.True(visualText.Contains("red", StringComparison.OrdinalIgnoreCase) || visualText.Contains("blue", StringComparison.OrdinalIgnoreCase),
            "The synthetic image sample did not identify either expected panel colour; no universal vision quality claim.");

        var audioInteraction = await InteractionAsync(owner, person, "The attached audio is a synthetic multilingual test fixture. Do not guess speaker identity.");
        var audioBytes = await File.ReadAllBytesAsync(Required("SOCIALTELEMETRY_BASELINE_AUDIO"), Cancellation);
        var attachment = await UploadAsync(client, audioInteraction, AttachmentType.Audio, audioBytes, "synthetic-speech.wav", "audio/wav");
        var transcriptPath = $"/interactions/{audioInteraction}/attachments/{attachment}/transcript";
        var transcribePath = $"/interactions/{audioInteraction}/attachments/{attachment}/transcribe";
        TranscriptResponse transcript;
        using (var transcribed = await client.PostAsJsonAsync(transcribePath, new { }, Cancellation))
        {
            Assert.Equal(HttpStatusCode.Created, transcribed.StatusCode);
            transcript = (await transcribed.Content.ReadFromJsonAsync<TranscriptResponse>(Cancellation))!;
            Assert.False(string.IsNullOrWhiteSpace(transcript.GeneratedText));
            Assert.Equal("whisper-cpp", transcript.Provider);
            Assert.Equal("large-v3-turbo-q5_0", transcript.Model);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(audioBytes)), transcript.SourceSha256);
            Assert.False(transcript.Reused);
        }
        using (var review = await client.PutAsJsonAsync(transcriptPath, new { ExpectedVersion = transcript.Version, ConfirmReviewed = true }, Cancellation))
            Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        using (var reused = await client.PostAsJsonAsync(transcribePath, new { }, Cancellation))
        {
            Assert.Equal(HttpStatusCode.OK, reused.StatusCode);
            var saved = (await reused.Content.ReadFromJsonAsync<TranscriptResponse>(Cancellation))!;
            Assert.True(saved.Reused);
            Assert.Equal(transcript.GeneratedText, saved.GeneratedText);
            Assert.Equal(TranscriptReviewStatus.Reviewed, saved.ReviewStatus);
        }
        var audioResult = await AnalyzeAsync(client, audioInteraction, "Analyze the reviewed transcript cautiously. Treat its speaker as unknown unless the evidence establishes one.");
        var expectedSuggestions = textResult.Result.SuggestedProfileUpdates.Count + imageResult.Result.SuggestedProfileUpdates.Count + audioResult.Result.SuggestedProfileUpdates.Count;
        await using var verification = application.Services.CreateAsyncScope();
        var stored = verification.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(3, await stored.InteractionAnalyses.CountAsync(row => row.Interaction.UserProfileId == owner, Cancellation));
        Assert.Equal(expectedSuggestions, await stored.SuggestedProfileUpdates.CountAsync(row => row.PersonId == person, Cancellation));
        Assert.All(await stored.SuggestedProfileUpdates.Where(row => row.PersonId == person).ToArrayAsync(Cancellation),
            row => Assert.Equal(SuggestionStatus.Pending, row.Status));
        Assert.False(await stored.PersonFacts.AnyAsync(row => row.PersonId == person, Cancellation));
        Assert.True(expectedSuggestions > 0, "This sample did not exercise a real Pending suggestion; do not claim that baseline branch passed.");
    }

    private async Task<Guid> InteractionAsync(Guid owner, Guid person, string description)
    {
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var interaction = new Interaction { Id = Guid.NewGuid(), UserProfileId = owner, Title = "Synthetic offline test", Description = description, OccurredAt = DateTimeOffset.UtcNow };
        interaction.Participants.Add(new() { InteractionId = interaction.Id, PersonId = person });
        database.Interactions.Add(interaction);
        await database.SaveChangesAsync(Cancellation);
        return interaction.Id;
    }
    private static async Task<Guid> UploadAsync(HttpClient client, Guid interaction, AttachmentType type, byte[] bytes, string name, string mime)
    {
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(type.ToString()), "Type");
        var file = new ByteArrayContent(bytes); file.Headers.ContentType = new MediaTypeHeaderValue(mime);
        content.Add(file, "File", name);
        using var response = await client.PostAsync($"/interactions/{interaction}/attachments", content, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AttachmentResponse>(Cancellation))!.Id;
    }
    private static async Task<AnalysisResponse> AnalyzeAsync(HttpClient client, Guid interaction, string question)
    {
        using var response = await client.PostAsJsonAsync($"/interactions/{interaction}/analyze", new { UserQuestion = question }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<AnalysisResponse>(Cancellation))!;
        Assert.Equal(LocalAiConfiguration.ProviderId, result.Provider);
        Assert.Equal(Required("SOCIALTELEMETRY_LOCAL_MODEL"), result.RequestedModel);
        Assert.Equal("interaction-analysis-v2", result.SchemaVersion);
        Assert.Equal("analyze-interaction-v2", result.PromptVersion);
        return result;
    }
    private static string Required(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("Missing isolated baseline prerequisite: " + name);
    private sealed class Loopback : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        { app.Use(async (context, continuation) => { context.Connection.RemoteIpAddress = IPAddress.Loopback; await continuation(); }); next(app); };
    }
}

public sealed class LocalAiOfflineBaselineTests(PeopleApiFixture fixture) : LocalAiOfflineBaselineTestsContract<PeopleApiFixture>(fixture);
[Collection("SQLite")]
public sealed class SqliteLocalAiOfflineBaselineTests(SqliteApiFixture fixture) : LocalAiOfflineBaselineTestsContract<SqliteApiFixture>(fixture);
