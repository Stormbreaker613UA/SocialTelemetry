using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.Storage;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.GeneralChats;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.Journal;
using SocialTelemetry.Infrastructure.Persistence;
using SocialTelemetry.Infrastructure.Profiles;
using SocialTelemetry.Tests.Features.People;
using Chats = SocialTelemetry.Application.Features.GeneralChats;
using Resolve = SocialTelemetry.Application.Features.ProfileAccess.Resolve.Scenario;

namespace SocialTelemetry.Tests.Features.GeneralChats;

public abstract class GeneralChatTestsContract<TFixture>(TFixture fixture) : IClassFixture<TFixture>
    where TFixture : PeopleApiFixture
{
    private const string Path = "/advisor/chats";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<ChatInfo> CreateAsync(string title)
    {
        using var response = await fixture.Client.PostAsJsonAsync(Path, new { title }, Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return Assert.IsType<ChatInfo>(await response.Content.ReadFromJsonAsync<ChatInfo>(Token));
    }

    private static async Task BindAsync(IServiceProvider services, Guid owner)
    {
        var selection = await services.GetRequiredService<LocalProfileSelectionService>().GetAsync(Token);
        await services.GetRequiredService<Resolve>().ExecuteAsync(owner, selection.Version, Token);
    }

    [Fact]
    public async Task General_chats_are_persistent_independent_bounded_and_stably_ordered()
    {
        var owner = await fixture.CreateUserProfileAsync();
        var first = await CreateAsync("  First  ");
        Assert.Equal("First", first.Title);
        var second = await CreateAsync("Second");
        var third = await CreateAsync("Third");
        Assert.NotEqual(first.Id, second.Id);
        using var host = fixture.WithServices(services => services.Configure<AnalysisOptions>(options =>
        {
            options.HistoryPageSize = 2;
            options.InteractionTitleCharacters = 8;
        }));
        using var client = host.CreateClient();
        fixture.ConfigureProfileClient(client);
        Assert.Equal(first, await client.GetFromJsonAsync<ChatInfo>($"{Path}/{first.Id}", Token));
        Assert.Equal(second, await client.GetFromJsonAsync<ChatInfo>($"{Path}/{second.Id}", Token));
        foreach (var title in new string?[] { null, "  ", "bad\0text", "123456789" })
        {
            using var invalid = await client.PostAsJsonAsync(Path, new { title }, Token);
            using var rename = await client.PatchAsJsonAsync($"{Path}/{first.Id}", new { title }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, rename.StatusCode);
        }
        using var negative = await client.GetAsync($"{Path}?offset=-1", Token);
        Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);
        using var renamed = await client.PatchAsJsonAsync($"{Path}/{first.Id}", new { title = "  Changed  " }, Token);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal(first with { Title = "Changed" }, await renamed.Content.ReadFromJsonAsync<ChatInfo>(Token));
        Assert.Equal(second, await fixture.Client.GetFromJsonAsync<ChatInfo>($"{Path}/{second.Id}", Token));

        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(3, await db.Chats.CountAsync(chat => chat.UserProfileId == owner, Token));
        Assert.False(await db.AnalysisConversationMessages.AnyAsync(message => message.Chat.UserProfileId == owner, Token));
        await db.Chats.Where(chat => chat.UserProfileId == owner)
            .ExecuteUpdateAsync(update => update.SetProperty(chat => chat.CreatedAt, third.CreatedAt), Token);
        var page = await client.GetFromJsonAsync<Chats.List.Page>(Path, Token);
        var next = await client.GetFromJsonAsync<Chats.List.Page>($"{Path}?offset=2", Token);
        Assert.True(page!.HasMore);
        Assert.Equal(2, page.Chats.Count);
        Assert.False(next!.HasMore);
        Assert.Single(next.Chats);
        var expected = new[] { first.Id, second.Id, third.Id }.OrderDescending();
        Assert.Equal(expected, page.Chats.Concat(next.Chats).Select(row => row.Id));
        Assert.Equal(page.Chats, (await client.GetFromJsonAsync<Chats.List.Page>(Path, Token))!.Chats);
    }

    [Fact]
    public async Task General_chats_refuse_foreign_missing_person_and_situation_roots_in_HTTP_and_application()
    {
        await fixture.CreateUserProfileAsync();
        var foreign = await CreateAsync("Private");
        var owner = await fixture.CreateUserProfileAsync();
        var person = await fixture.CreatePersonAsync(new() { UserProfileId = owner, DisplayName = "Contact" });
        await using var scope = fixture.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var contact = new Chat { Id = Guid.NewGuid(), PersonId = person };
        var situation = new Interaction { Id = Guid.NewGuid(), UserProfileId = owner, Title = "Situation" };
        db.AddRange(contact, situation);
        await db.SaveChangesAsync(Token);
        var situationChat = await db.Chats.SingleAsync(row => row.InteractionId == situation.Id, Token);
        Assert.Empty((await fixture.Client.GetFromJsonAsync<Chats.List.Page>(Path, Token))!.Chats);
        await BindAsync(services, owner);
        foreach (var id in new[] { foreign.Id, Guid.NewGuid(), contact.Id, situationChat.Id })
        {
            using var read = await fixture.Client.GetAsync($"{Path}/{id}", Token);
            using var rename = await fixture.Client.PatchAsJsonAsync($"{Path}/{id}", new { title = "Changed" }, Token);
            using var remove = await fixture.Client.DeleteAsync($"{Path}/{id}", Token);
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, rename.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, remove.StatusCode);
            Assert.DoesNotContain("Private", await read.Content.ReadAsStringAsync(Token));
            await Assert.ThrowsAsync<NotFoundException>(() => services.GetRequiredService<Chats.Get.Scenario>().ExecuteAsync(id, Token));
            await Assert.ThrowsAsync<NotFoundException>(() => services.GetRequiredService<Chats.Rename.Scenario>().ExecuteAsync(id, "Other", Token));
            await Assert.ThrowsAsync<NotFoundException>(() => services.GetRequiredService<Chats.Delete.Scenario>().ExecuteAsync(id, Token));
        }
        Assert.Equal("Private", (await db.Chats.AsNoTracking().SingleAsync(row => row.Id == foreign.Id, Token)).Title);
        Assert.True(await db.Chats.AnyAsync(row => row.Id == contact.Id && row.PersonId == person, Token));
        Assert.True(await db.Chats.AnyAsync(row => row.Id == situationChat.Id && row.InteractionId == situation.Id, Token));
    }

    [Fact]
    public async Task General_chats_refuse_pending_work_and_disabled_detection_without_discarding_edits()
    {
        var owner = await fixture.CreateUserProfileAsync();
        var chat = await CreateAsync("Original");
        await using var scope = fixture.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await BindAsync(services, owner);
        var db = services.GetRequiredService<AppDbContext>();
        var tracked = await db.Chats.SingleAsync(row => row.Id == chat.Id, Token);
        var rename = services.GetRequiredService<Chats.Rename.Scenario>();
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        await Assert.ThrowsAsync<ConflictException>(() => rename.ExecuteAsync(chat.Id, "Rejected", Token));
        Assert.False(db.ChangeTracker.AutoDetectChangesEnabled);
        db.ChangeTracker.AutoDetectChangesEnabled = true;
        tracked.Title = "Unsaved";
        await Assert.ThrowsAsync<ConflictException>(() => rename.ExecuteAsync(chat.Id, "Rejected", Token));
        await Assert.ThrowsAsync<ConflictException>(() => services.GetRequiredService<Chats.Delete.Scenario>().ExecuteAsync(chat.Id, Token));
        await Assert.ThrowsAsync<ConflictException>(() => services.GetRequiredService<Chats.Create.Scenario>().ExecuteAsync("Rejected", Token));
        Assert.Equal("Unsaved", tracked.Title);
        Assert.Equal("Original", db.Entry(tracked).Property(row => row.Title).OriginalValue);
        Assert.Equal(EntityState.Modified, db.Entry(tracked).State);
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal(chat, await services.GetRequiredService<Chats.Get.Scenario>().ExecuteAsync(chat.Id, Token));
        Assert.Equal(1, await db.Chats.CountAsync(row => row.UserProfileId == owner, Token));
    }

    [Fact]
    public Task General_chat_delete_has_one_winner_and_preserves_journal_and_shared_media() =>
        VerifyDeletionAsync(null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task General_chat_tracked_cascade_only_detaches_after_success(bool failBeforeCommit) =>
        VerifyDeletionAsync(failBeforeCommit);

    private async Task VerifyDeletionAsync(bool? failBeforeCommit)
    {
        var owner = await fixture.CreateUserProfileAsync();
        var chat = await CreateAsync("Remove");
        var keep = await CreateAsync("Keep");
        var fault = new DeleteFault();
        using var host = fixture.WithServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(fault)));
        using var second = host.CreateClient();
        fixture.ConfigureProfileClient(second);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IAttachmentStorage>();
        var privateKey = await StoreAsync(storage, 1);
        var sharedKey = await StoreAsync(storage, 2);
        var situation = new Interaction { Id = Guid.NewGuid(), UserProfileId = owner, Title = "Shared situation" };
        db.Interactions.Add(situation);
        await db.SaveChangesAsync(Token);
        var question = new AnalysisConversationMessage { Id = Guid.NewGuid(), ChatId = chat.Id, Role = "user",
            Content = "Question", CreatedAt = chat.CreatedAt };
        var answer = new AnalysisConversationMessage { Id = Guid.NewGuid(), ChatId = chat.Id, Role = "assistant",
            Content = "Answer", CreatedAt = chat.CreatedAt.AddSeconds(1), ReplyToMessageId = question.Id };
        db.AddRange(question, answer,
            new InteractionAttachment { Id = Guid.NewGuid(), ChatId = chat.Id, StorageKey = privateKey, Type = AttachmentType.Image },
            new InteractionAttachment { Id = Guid.NewGuid(), ChatId = chat.Id, StorageKey = sharedKey, Type = AttachmentType.Image },
            new InteractionAttachment { Id = Guid.NewGuid(), InteractionId = situation.Id, StorageKey = sharedKey, Type = AttachmentType.Image });
        await db.SaveChangesAsync(Token);
        var entry = new JournalEntry { Id = Guid.NewGuid(), UserProfileId = owner, Title = "Saved", Content = "Keep text",
            Sources = [new JournalSource { Kind = JournalSourceKind.Chat, SourceId = chat.Id, TitleSnapshot = chat.Title! }] };
        db.AddRange(entry, new ChatSummary { ChatId = chat.Id, Version = Guid.NewGuid(), Content = "Working",
            ThroughMessageId = answer.Id, ThroughCreatedAt = answer.CreatedAt });
        await db.SaveChangesAsync(Token);
        Assert.True(await db.ChatSummaries.AnyAsync(row => row.ChatId == chat.Id, Token));
        if (failBeforeCommit is bool fail)
        {
            await using var retained = host.Services.CreateAsyncScope();
            var services = retained.ServiceProvider;
            await BindAsync(services, owner);
            var current = services.GetRequiredService<AppDbContext>();
            var unrelated = await current.Chats.SingleAsync(row => row.Id == keep.Id, Token);
            var root = await current.Chats.SingleAsync(row => row.Id == chat.Id, Token);
            var summary = await current.ChatSummaries.SingleAsync(row => row.ChatId == chat.Id, Token);
            var messages = await current.AnalysisConversationMessages.Where(row => row.ChatId == chat.Id).ToListAsync(Token);
            var files = await current.InteractionAttachments.Where(row => row.ChatId == chat.Id).ToListAsync(Token);
            Assert.Equal(2, messages.Count);
            Assert.Equal(2, files.Count);
            var timing = current.ChangeTracker.CascadeDeleteTiming;
            var delete = services.GetRequiredService<Chats.Delete.Scenario>();
            if (fail)
            {
                fault.Target = chat.Id;
                await Assert.ThrowsAsync<DeleteFailedException>(() => delete.ExecuteAsync(chat.Id, Token));
                Assert.True(fault.SawDeletedRow);
            }
            else await delete.ExecuteAsync(chat.Id, Token);

            Assert.Null(current.Database.CurrentTransaction);
            Assert.Equal(timing, current.ChangeTracker.CascadeDeleteTiming);
            var expected = fail ? EntityState.Unchanged : EntityState.Detached;
            Assert.Equal(expected, current.Entry(root).State);
            Assert.Equal(expected, current.Entry(summary).State);
            Assert.All(messages, row => Assert.Equal(expected, current.Entry(row).State));
            Assert.All(files, row => Assert.Equal(expected, current.Entry(row).State));
            if (fail) Assert.Equal(question.Id, messages.Single(row => row.Id == answer.Id).ReplyToMessageId);
            Assert.Equal(EntityState.Unchanged, current.Entry(unrelated).State);
            Assert.False(current.ChangeTracker.HasChanges());
            unrelated.Title = "Separate save";
            await current.SaveChangesAsync(Token);
            keep = keep with { Title = unrelated.Title };
        }
        else
        {
            var url = $"{Path}/{chat.Id}";
            var results = await Task.WhenAll(fixture.Client.DeleteAsync(url, Token), second.DeleteAsync(url, Token));
            using var first = results[0];
            using var other = results[1];
            Assert.Contains(results, result => result.StatusCode == HttpStatusCode.NoContent);
            Assert.Contains(results, result => result.StatusCode == HttpStatusCode.NotFound);
        }

        var preserved = failBeforeCommit == true;
        Assert.Equal(preserved, await db.Chats.AnyAsync(row => row.Id == chat.Id, Token));
        Assert.Equal(preserved ? 2 : 0, await db.AnalysisConversationMessages.CountAsync(row => row.ChatId == chat.Id, Token));
        if (preserved) Assert.True(await db.AnalysisConversationMessages.AnyAsync(row =>
            row.Id == answer.Id && row.ReplyToMessageId == question.Id, Token));
        Assert.Equal(preserved, await db.ChatSummaries.AnyAsync(row => row.ChatId == chat.Id && row.ThroughMessageId == answer.Id, Token));
        Assert.Equal(preserved ? 2 : 0, await db.InteractionAttachments.CountAsync(row => row.ChatId == chat.Id, Token));
        Assert.True(await db.InteractionAttachments.AnyAsync(row => row.InteractionId == situation.Id && row.StorageKey == sharedKey, Token));
        Assert.Equal(preserved, await storage.ExistsAsync(privateKey, Token));
        Assert.True(await storage.ExistsAsync(sharedKey, Token));
        Assert.Equal(keep, await second.GetFromJsonAsync<ChatInfo>($"{Path}/{keep.Id}", Token));
        var saved = await db.JournalEntries.AsNoTracking().Include(row => row.Sources).SingleAsync(row => row.Id == entry.Id, Token);
        Assert.Equal("Keep text", saved.Content);
        Assert.Equal("Remove", Assert.Single(saved.Sources).TitleSnapshot);
    }

    private sealed class DeleteFailedException : Exception;

    private sealed class DeleteFault : DbTransactionInterceptor
    {
        public Guid? Target { get; set; }
        public bool SawDeletedRow { get; private set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Target is not Guid id || eventData.Context is not AppDbContext database) return result;
            Target = null;
            Assert.NotNull(database.Database.CurrentTransaction);
            Assert.False(await database.Chats.AnyAsync(chat => chat.Id == id, cancellationToken));
            SawDeletedRow = true;
            throw new DeleteFailedException();
        }
    }

    private static async Task<string> StoreAsync(IAttachmentStorage storage, byte value)
    {
        using var data = new MemoryStream([value]);
        var key = await storage.SaveAsync(data, "test.png", "image/png", Token);
        Assert.True(await storage.CompleteUploadAsync(key, Token));
        return key;
    }
}

public sealed class GeneralChatTests(PeopleApiFixture fixture) : GeneralChatTestsContract<PeopleApiFixture>(fixture);
public sealed class SqliteGeneralChatTests(SqliteApiFixture fixture) : GeneralChatTestsContract<SqliteApiFixture>(fixture);
