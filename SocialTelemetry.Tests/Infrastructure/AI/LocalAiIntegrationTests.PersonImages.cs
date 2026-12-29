using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Features.Analysis.FollowUp;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.People;
using SocialTelemetry.Infrastructure.AI;
using SocialTelemetry.Infrastructure.Persistence;
using History = SocialTelemetry.Application.Features.Analysis.FollowUp.GetMessages;

namespace SocialTelemetry.Tests.Infrastructure.AI;

public abstract partial class LocalAiIntegrationTestsContract<TFixture>
{
    private static readonly byte[] AdvisorPng = [137, 80, 78, 71, 13, 10, 26, 10, 42];

    private static async Task<Guid> UploadPersonAsync(HttpClient client, Guid person,
        AttachmentType type = AttachmentType.Image, byte[]? bytes = null, HttpStatusCode expected = HttpStatusCode.Created,
        string mimeType = "image/png")
    {
        using var form = new MultipartFormDataContent { { new StringContent(type.ToString()), "Type" } };
        var file = new ByteArrayContent(bytes ?? AdvisorPng);
        file.Headers.ContentType = new(mimeType);
        form.Add(file, "File", mimeType == "audio/wav" ? "clip.wav" : "image.png");
        using var response = await client.PostAsync($"/people/{person}/attachments", form, Cancellation);
        Assert.Equal(expected, response.StatusCode);
        if (expected != HttpStatusCode.Created) return Guid.Empty;
        var metadata = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.False(metadata.TryGetProperty("storageKey", out _));
        Assert.Equal(person, metadata.GetProperty("personId").GetGuid());
        return metadata.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Person_image_first_upload_retry_and_replay_preserve_separate_situation_links()
    {
        var seed = await SeedAsync();
        var path = AdvisorPath(seed.Person);
        using var server = new TextServer { FirstAnswer = $"See [situation:{seed.Interaction}]" };
        using var host = new LocalHost(fixture, server, services =>
            services.Configure<LocalAiOptions>(options => options.CompatibilityProfiles[0].Vision = AiCapabilitySupport.Unknown));
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var image = await UploadPersonAsync(client, seed.Person, AttachmentType.Screenshot);
        Assert.Empty((await client.GetFromJsonAsync<History.Result>(path, Cancellation))!.Messages);
        var request = new { messageId = Guid.NewGuid(), question = "Explain", interactionIds = new[] { seed.Interaction },
            attachmentIds = new[] { image } };
        using var refused = await client.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(0, server.Calls);
        var pending = Assert.Single((await client.GetFromJsonAsync<History.Result>(path, Cancellation))!.Messages);
        Assert.Equal("CapabilityMissing", pending.LastFailureCode);
        Assert.Equal(image, Assert.Single(pending.AttachmentIds!));
        await SelectAsync(client, "local-b");
        using var success = await client.PostAsJsonAsync($"{path}/{request.messageId}/retry", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, success.StatusCode);
        var turn = await success.Content.ReadFromJsonAsync<Turn>(Cancellation);
        Assert.Equal(seed.Interaction, Assert.Single(turn!.Reply.ReferencedInteractionIds!));
        Assert.Equal(image, Assert.Single(turn.Question.AttachmentIds!));
        Assert.Equal("returned-local-b", turn.Reply.Model);
        Assert.Equal(3, server.Parts.GetArrayLength());
        Assert.Equal($"Evidence ID: {image}", server.Parts[1].GetProperty("text").GetString());
        Assert.Equal($"data:image/png;base64,{Convert.ToBase64String(AdvisorPng)}",
            server.Parts[2].GetProperty("image_url").GetProperty("url").GetString());
        using var replay = await client.PostAsJsonAsync(path, request, Cancellation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(turn.Reply.Id, (await replay.Content.ReadFromJsonAsync<Turn>(Cancellation))!.Reply.Id);
        using var changed = await client.PostAsJsonAsync(path,
            new { request.messageId, request.question, request.interactionIds }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal(1, server.Calls);
        await AdvisorTurnAsync(client, seed.Person, "Text only");
        Assert.Equal(1, server.Parts.GetArrayLength());
    }

    [Fact]
    public async Task Person_image_invalid_upload_and_wrong_parent_or_status_do_not_create_questions()
    {
        var foreign = await SeedAsync();
        using var server = new TextServer();
        using var host = new LocalHost(fixture, server);
        using var previous = host.Client();
        var foreignImage = await UploadPersonAsync(previous, foreign.Person);
        var seed = await SeedAsync();
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        await UploadPersonAsync(client, foreign.Person, expected: HttpStatusCode.NotFound);
        await UploadPersonAsync(client, seed.Person, AttachmentType.Audio, expected: HttpStatusCode.BadRequest);
        await UploadPersonAsync(client, seed.Person, bytes: [1, 2], expected: HttpStatusCode.BadRequest);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Chats.AnyAsync(row => row.PersonId == seed.Person, Cancellation));
        var other = new Person { Id = Guid.NewGuid(), UserProfileId = seed.Owner, DisplayName = "Another" };
        db.People.Add(other);
        await db.SaveChangesAsync(Cancellation);
        var otherImage = await UploadPersonAsync(client, other.Id);
        var situation = await UploadAsync(client, seed.Interaction, AttachmentType.Image, AdvisorPng);
        foreach (var id in new[] { foreignImage, otherImage, situation, Guid.NewGuid() })
            await RefuseAsync(id, HttpStatusCode.BadRequest);
        Assert.False(await db.Chats.AnyAsync(row => row.PersonId == seed.Person, Cancellation));
        var own = await UploadPersonAsync(client, seed.Person);
        var stored = await db.InteractionAttachments.SingleAsync(row => row.Id == own, Cancellation);
        Assert.Null(stored.InteractionId);
        Assert.Equal(AttachmentStatus.Ready, stored.Status);
        stored.Status = AttachmentStatus.Deleting;
        await db.SaveChangesAsync(Cancellation);
        await RefuseAsync(own, HttpStatusCode.Conflict);
        Assert.False(await db.AnalysisConversationMessages.AnyAsync(row => row.ChatId == stored.ChatId, Cancellation));
        Assert.Equal(0, server.Calls);

        async Task RefuseAsync(Guid id, HttpStatusCode status)
        {
            using var response = await client.PostAsJsonAsync(AdvisorPath(seed.Person),
                new { messageId = Guid.NewGuid(), question = "Check", attachmentIds = new[] { id } }, Cancellation);
            Assert.Equal(status, response.StatusCode);
        }
    }

    [Fact]
    public async Task Person_image_changed_bytes_invalidate_late_reply()
    {
        var seed = await SeedAsync();
        using var server = new TextServer { Pause = true };
        using var host = new LocalHost(fixture, server);
        using var client = host.Client();
        await SelectAsync(client, "local-a");
        var image = await UploadPersonAsync(client, seed.Person);
        var replacement = await UploadPersonAsync(client, seed.Person, bytes: [.. AdvisorPng, 7]);
        var path = AdvisorPath(seed.Person);
        var pending = client.PostAsJsonAsync(path,
            new { messageId = Guid.NewGuid(), question = "Check", attachmentIds = new[] { image } }, Cancellation);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        try
        {
            await using var scope = fixture.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var key = await db.InteractionAttachments.Where(row => row.Id == replacement)
                .Select(row => row.StorageKey).SingleAsync(Cancellation);
            Assert.Equal(1, await db.InteractionAttachments.Where(row => row.Id == image)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.StorageKey, key), Cancellation));
        }
        finally { server.Continue.TrySetResult(); }
        using var stale = await pending;
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var unanswered = Assert.Single((await client.GetFromJsonAsync<History.Result>(path, Cancellation))!.Messages);
        Assert.True(unanswered.CanRetry);
        Assert.Equal("StaleContext", unanswered.LastFailureCode);
    }

    [Fact]
    public async Task Person_image_first_upload_and_first_question_share_one_chat()
    {
        var seed = await SeedAsync();
        using var server = new TextServer();
        using var writer = new LocalHost(fixture, server);
        using var uploader = new LocalHost(fixture, new TextServer());
        using var client = writer.Client();
        using var second = uploader.Client();
        await SelectAsync(client, "local-a");
        var upload = UploadPersonAsync(second, seed.Person);
        var send = AdvisorTurnAsync(client, seed.Person, "First");
        await Task.WhenAll(upload, send);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var chat = await db.Chats.SingleAsync(row => row.PersonId == seed.Person, Cancellation);
        var image = await upload;
        Assert.Equal(chat.Id, (await db.InteractionAttachments.SingleAsync(row => row.Id == image, Cancellation)).ChatId);
        Assert.Equal(2, await db.AnalysisConversationMessages.CountAsync(row => row.ChatId == chat.Id, Cancellation));
        Assert.Equal(1, server.Parts.GetArrayLength());
    }
}
