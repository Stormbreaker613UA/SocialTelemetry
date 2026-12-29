using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.Storage;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.People;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.Journal;
using SocialTelemetry.Infrastructure.Persistence;

namespace SocialTelemetry.Tests.Infrastructure.AI;

public abstract partial class LocalAiIntegrationTestsContract<TFixture>
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chat_foundation_analysis_source_checks_pending_owner_of_effective_situation(bool moveAnalysis)
    {
        var foreign = await SeedAsync();
        var own = await SeedAsync();
        var target = new Interaction { Id = Guid.NewGuid(), UserProfileId = own.Owner, Title = "Target" };
        var originalId = moveAnalysis ? own.Interaction : target.Id;
        var analysis = new InteractionAnalysis { Id = Guid.NewGuid(), InteractionId = originalId, Summary = "Original" };
        await using (var setup = fixture.CreateAsyncScope())
        {
            var writer = setup.ServiceProvider.GetRequiredService<AppDbContext>();
            writer.AddRange(target, analysis);
            await writer.SaveChangesAsync(Cancellation);
            // Isolate the source guard from the separate prohibition on transferring an existing chat.
            writer.Remove(await writer.Chats.SingleAsync(row => row.InteractionId == target.Id, Cancellation));
            await writer.SaveChangesAsync(Cancellation);
        }

        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var destination = await db.Interactions.SingleAsync(row => row.Id == target.Id, Cancellation);
        destination.UserProfileId = foreign.Owner;
        var stub = db.Attach(new InteractionAnalysis { Id = analysis.Id, InteractionId = own.Interaction });
        if (moveAnalysis) stub.Entity.InteractionId = target.Id;
        stub.Entity.Summary = "Changed";
        var note = new JournalEntry
        {
            Id = Guid.NewGuid(), UserProfileId = own.Owner, Content = "Note",
            Sources = [new JournalSource { Kind = JournalSourceKind.Analysis, SourceId = analysis.Id, TitleSnapshot = "Earlier" }]
        };
        db.Add(note);
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        Assert.Equal(moveAnalysis, stub.Property(row => row.InteractionId).IsModified);
        Assert.Null(db.Database.CurrentTransaction);

        await using var check = fixture.CreateAsyncScope();
        var stored = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await stored.Interactions.AnyAsync(row => row.Id == target.Id && row.UserProfileId == own.Owner, Cancellation));
        Assert.True(await stored.InteractionAnalyses.AnyAsync(row => row.Id == analysis.Id &&
            row.InteractionId == originalId && row.Summary == "Original", Cancellation));
        Assert.False(await stored.JournalEntries.AnyAsync(row => row.Id == note.Id, Cancellation));
        Assert.False(await stored.Set<JournalSource>().AnyAsync(row => row.JournalEntryId == note.Id, Cancellation));
    }

    [Fact]
    public async Task Chat_foundation_empty_chat_key_cannot_target_another_profile()
    {
        var foreign = await SeedAsync();
        var own = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await BindAsync(scope.ServiceProvider, own.Owner);
        var empty = new Chat { UserProfileId = own.Owner };
        db.Add(empty);
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        db.Entry(empty).State = EntityState.Detached;

        // Simulate an existing zero-key parent outside the EF write guard.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Chats" ("Id", "UserProfileId", "CreatedAt")
            SELECT {Guid.Empty}, {foreign.Owner}, "CreatedAt" FROM "Chats" WHERE "Id" = {foreign.ChatId}
            """, Cancellation);
        Assert.True(await db.OwnedChats(foreign.Owner).AnyAsync(row => row.Id == Guid.Empty, Cancellation));
        var message = ChatRow(own.ChatId, "user", "Original", 1);
        var file = new InteractionAttachment { Id = Guid.NewGuid(), ChatId = own.ChatId, TextContent = "Original" };
        db.AddRange(message, file);
        await db.SaveChangesAsync(Cancellation);
        db.Entry(message).State = EntityState.Detached;
        db.Entry(file).State = EntityState.Detached;

        object[] invalid = [ChatRow(Guid.Empty, "user", "New", 2),
            new InteractionAttachment { Id = Guid.NewGuid(), ChatId = Guid.Empty, TextContent = "New" }];
        foreach (var child in invalid)
        {
            db.Add(child);
            await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
            db.Entry(child).State = EntityState.Detached;
        }
        var stub = db.Attach(new AnalysisConversationMessage { Id = message.Id });
        stub.Property(row => row.ChatId).IsModified = true;
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        stub.Property(row => row.ChatId).IsModified = false;
        stub.Entity.Content = "Edited";
        await db.SaveChangesAsync(Cancellation);
        var attachment = db.Attach(new InteractionAttachment { Id = file.Id });
        attachment.Entity.ChatId = Guid.Empty;
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        Assert.Null(db.Database.CurrentTransaction);
        Assert.False(await db.AnalysisConversationMessages.AnyAsync(row => row.ChatId == Guid.Empty, Cancellation));
        Assert.False(await db.InteractionAttachments.AnyAsync(row => row.ChatId == Guid.Empty, Cancellation));
        Assert.True(await db.AnalysisConversationMessages.AnyAsync(row => row.Id == message.Id &&
            row.ChatId == own.ChatId && row.Content == "Edited", Cancellation));
        Assert.True(await db.InteractionAttachments.AnyAsync(row => row.Id == file.Id && row.ChatId == own.ChatId, Cancellation));
    }

    [Fact]
    public async Task Chat_foundation_partial_summary_uses_durable_timestamp_and_version()
    {
        var seed = await SeedAsync();
        var first = ChatRow(seed.ChatId, "user", "First", 1);
        var tied = ChatRow(seed.ChatId, "assistant", "Tied", 1);
        var later = ChatRow(seed.ChatId, "user", "Later", 2);
        var version = Guid.NewGuid();
        await using (var setup = fixture.CreateAsyncScope())
        {
            var writer = setup.ServiceProvider.GetRequiredService<AppDbContext>();
            writer.AddRange(first, tied, later, new ChatSummary { ChatId = seed.ChatId, Version = version,
                ThroughMessageId = first.Id, ThroughCreatedAt = first.CreatedAt });
            await writer.SaveChangesAsync(Cancellation);
        }
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await BindAsync(scope.ServiceProvider, seed.Owner);
        var stub = db.Attach(new ChatSummary { ChatId = seed.ChatId, Version = version, ThroughCreatedAt = later.CreatedAt });
        stub.Entity.ThroughMessageId = later.Id;
        stub.Entity.Version = Guid.NewGuid();
        await Assert.ThrowsAsync<ConflictException>(() => db.SaveChangesAsync(Cancellation));
        Assert.False(stub.Property(row => row.ThroughCreatedAt).IsModified);
        Assert.Null(db.Database.CurrentTransaction);
        var stored = await db.ChatSummaries.AsNoTracking().SingleAsync(row => row.ChatId == seed.ChatId, Cancellation);
        Assert.Equal((first.Id, first.CreatedAt, version), (stored.ThroughMessageId, stored.ThroughCreatedAt, stored.Version));

        stub.Entity.ThroughMessageId = tied.Id;
        await db.SaveChangesAsync(Cancellation);
        stored = await db.ChatSummaries.AsNoTracking().SingleAsync(row => row.ChatId == seed.ChatId, Cancellation);
        Assert.Equal((tied.Id, tied.CreatedAt, stub.Entity.Version), (stored.ThroughMessageId, stored.ThroughCreatedAt, stored.Version));
    }

    [Fact]
    public async Task Chat_foundation_partial_message_cannot_fake_summary_parent()
    {
        var seed = await SeedAsync();
        var other = new Chat { Id = Guid.NewGuid(), UserProfileId = seed.Owner };
        var message = ChatRow(other.Id, "user", "Original", 1);
        await using (var setup = fixture.CreateAsyncScope())
        {
            var writer = setup.ServiceProvider.GetRequiredService<AppDbContext>();
            writer.AddRange(other, message);
            await writer.SaveChangesAsync(Cancellation);
        }
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await BindAsync(scope.ServiceProvider, seed.Owner);
        var stub = db.Attach(new AnalysisConversationMessage
            { Id = message.Id, ChatId = seed.ChatId, CreatedAt = message.CreatedAt });
        stub.Entity.Content = "Changed";
        db.Add(new ChatSummary { ChatId = seed.ChatId, ThroughMessageId = message.Id, ThroughCreatedAt = message.CreatedAt });
        await Assert.ThrowsAsync<ConflictException>(() => db.SaveChangesAsync(Cancellation));
        Assert.False(stub.Property(row => row.ChatId).IsModified);
        Assert.Null(db.Database.CurrentTransaction);
        Assert.False(await db.ChatSummaries.AnyAsync(row => row.ChatId == seed.ChatId, Cancellation));
        Assert.True(await db.AnalysisConversationMessages.AnyAsync(row => row.Id == message.Id &&
            row.ChatId == other.Id && row.Content == "Original", Cancellation));
    }

    [Fact]
    public async Task Chat_foundation_checks_new_parent_of_a_moving_message_or_analysis_source()
    {
        var foreign = await SeedAsync();
        var own = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var message = ChatRow(own.ChatId, "user", "Earlier", 1);
        var analysis = new InteractionAnalysis { Id = Guid.NewGuid(), InteractionId = own.Interaction, Summary = "Earlier" };
        db.AddRange(message, analysis);
        await db.SaveChangesAsync(Cancellation);

        var note = new JournalEntry { Id = Guid.NewGuid(), UserProfileId = own.Owner };
        db.Add(note);
        var link = new JournalSource { Entry = note, Kind = JournalSourceKind.Message, SourceId = message.Id };
        db.Add(link);
        message.ChatId = foreign.ChatId;
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        Assert.Null(db.Database.CurrentTransaction);
        db.Entry(link).State = EntityState.Detached;
        message.ChatId = own.ChatId;
        db.Add(new JournalSource { Entry = note, Kind = JournalSourceKind.Analysis, SourceId = analysis.Id });
        analysis.InteractionId = foreign.Interaction;
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        Assert.Null(db.Database.CurrentTransaction);
        Assert.False(await db.JournalEntries.AnyAsync(row => row.Id == note.Id, Cancellation));
        Assert.True(await db.AnalysisConversationMessages.AnyAsync(row => row.Id == message.Id && row.ChatId == own.ChatId, Cancellation));
        Assert.True(await db.InteractionAnalyses.AnyAsync(row => row.Id == analysis.Id && row.InteractionId == own.Interaction, Cancellation));
    }

    [Fact]
    public async Task Chat_foundation_source_only_link_cannot_follow_a_contact_across_profiles_in_one_save()
    {
        var foreign = await SeedAsync();
        var own = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var person = await db.People.SingleAsync(row => row.Id == own.Person, Cancellation);
        JournalEntry Note() => new()
        {
            Id = Guid.NewGuid(), UserProfileId = own.Owner, Content = "Text",
            Sources = [new JournalSource { Kind = JournalSourceKind.Person, SourceId = person.Id, TitleSnapshot = "Contact" }]
        };
        var earlier = Note();
        db.Add(earlier);
        await db.SaveChangesAsync(Cancellation);
        var pending = Note();
        db.Add(pending);
        person.UserProfileId = foreign.Owner;
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        Assert.Null(db.Database.CurrentTransaction);
        Assert.True(await db.People.AnyAsync(row => row.Id == person.Id && row.UserProfileId == own.Owner, Cancellation));
        Assert.False(await db.JournalEntries.AnyAsync(row => row.Id == pending.Id, Cancellation));
        Assert.False(await db.Set<JournalSource>().AnyAsync(row => row.JournalEntryId == pending.Id, Cancellation));
        await using var cleanup = fixture.CreateAsyncScope();
        var writer = cleanup.ServiceProvider.GetRequiredService<AppDbContext>();
        writer.Remove(await writer.People.SingleAsync(row => row.Id == person.Id, Cancellation));
        await writer.SaveChangesAsync(Cancellation);
        var retained = await writer.JournalEntries.Include(row => row.Sources).SingleAsync(row => row.Id == earlier.Id, Cancellation);
        Assert.Equal("Text", retained.Content);
        Assert.Equal("Contact", Assert.Single(retained.Sources).TitleSnapshot);
        Assert.False(await writer.JournalSourceAvailableAsync(own.Owner, JournalSourceKind.Person, person.Id, Cancellation));
    }

    [Fact]
    public async Task Chat_foundation_keeps_person_general_and_situation_graphs_separate()
    {
        var seed = await SeedAsync();
        var origin = await AddAnalysisAsync(seed);
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await BindAsync(scope.ServiceProvider, seed.Owner);
        var personChat = new Chat { Id = Guid.NewGuid(), PersonId = seed.Person };
        var general = new Chat { Id = Guid.NewGuid(), UserProfileId = seed.Owner, Title = "General" };
        var other = new Chat { Id = Guid.NewGuid(), UserProfileId = seed.Owner, Title = "Another" };
        db.AddRange(personChat, general, other);
        var question = ChatRow(personChat.Id, "user", "Synthetic question", 1);
        var reply = ChatRow(personChat.Id, "assistant", "Synthetic reply", 2);
        reply.ReplyToMessageId = question.Id;
        reply.Provider = "synthetic";
        reply.Model = "sample";
        reply.OutputTokens = 0;
        db.AddRange(question, reply, new ChatSummary
        {
            ChatId = personChat.Id, Version = Guid.NewGuid(), Content = "Technical",
            ThroughMessageId = reply.Id, ThroughCreatedAt = reply.CreatedAt
        });
        await db.SaveChangesAsync(Cancellation);
        Assert.Equal(4, await db.OwnedChats(seed.Owner).CountAsync(Cancellation));
        Assert.False(await db.OwnedChats(Guid.NewGuid()).AnyAsync(Cancellation));

        var wrong = ChatRow(general.Id, "assistant", "Wrong parent", 3);
        wrong.ReplyToMessageId = question.Id;
        db.Add(wrong);
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        wrong.ReplyToMessageId = null;
        wrong.InteractionAnalysisId = origin;
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        db.Entry(wrong).State = EntityState.Detached;
        var invalid = new ChatSummary
        {
            ChatId = general.Id, ThroughMessageId = reply.Id, ThroughCreatedAt = reply.CreatedAt
        };
        db.Add(invalid);
        await Assert.ThrowsAsync<ConflictException>(() => db.SaveChangesAsync(Cancellation));
        db.Entry(invalid).State = EntityState.Detached;
        Assert.Null(db.Database.CurrentTransaction);
        Assert.False(await db.AnalysisConversationMessages.AnyAsync(row => row.ChatId == general.Id, Cancellation));
        Assert.Equal(0, (await db.AnalysisConversationMessages.AsNoTracking()
            .SingleAsync(row => row.Id == reply.Id, Cancellation)).OutputTokens);
    }

    [Fact]
    public async Task Chat_foundation_database_checks_single_parent_and_unique_conversations()
    {
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var chat = new Chat { Id = Guid.NewGuid(), PersonId = seed.Person };
        db.Add(chat);
        await db.SaveChangesAsync(Cancellation);
        object[] invalid =
        [
            new Chat { Id = Guid.NewGuid() },
            new Chat { Id = Guid.NewGuid(), PersonId = seed.Person },
            new Chat { Id = Guid.NewGuid(), InteractionId = seed.Interaction },
            new InteractionAttachment { Id = Guid.NewGuid() },
            new InteractionAttachment { Id = Guid.NewGuid(), InteractionId = seed.Interaction, ChatId = chat.Id }
        ];
        foreach (var row in invalid)
        {
            await using var attempt = fixture.CreateAsyncScope();
            var current = attempt.ServiceProvider.GetRequiredService<AppDbContext>();
            current.Add(row);
            await Assert.ThrowsAsync<DbUpdateException>(() => current.SaveChangesAsync(Cancellation));
            Assert.Null(current.Database.CurrentTransaction);
        }
        // Exercise the database check directly, independently of tracked-parent protection.
        var affected = db.Chats.Where(row => row.Id == chat.Id);
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
            affected.ExecuteUpdateAsync(update => update.SetProperty(row => row.UserProfileId, seed.Owner), Cancellation));
        Assert.Null((await affected.AsNoTracking().SingleAsync(Cancellation)).UserProfileId);
    }

    [Fact]
    public async Task Chat_foundation_preserves_journal_text_and_shared_media_when_removing_person()
    {
        var seed = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await BindAsync(scope.ServiceProvider, seed.Owner);
        var storage = scope.ServiceProvider.GetRequiredService<IAttachmentStorage>();
        async Task<string> SaveFileAsync()
        {
            using var data = new MemoryStream([1, 2, 3]);
            var key = await storage.SaveAsync(data, "sample.png", "image/png", Cancellation);
            Assert.True(await storage.CompleteUploadAsync(key, Cancellation));
            return key;
        }
        var shared = await SaveFileAsync();
        var unique = await SaveFileAsync();
        var chat = new Chat { Id = Guid.NewGuid(), PersonId = seed.Person };
        var message = ChatRow(chat.Id, "user", "Private", 1);
        var audio = new InteractionAttachment { Id = Guid.NewGuid(), ChatId = chat.Id, Type = AttachmentType.Audio, StorageKey = unique };
        db.AddRange(chat, message, audio,
            new AttachmentTranscript { AttachmentId = audio.Id, SourceStorageKey = unique, GeneratedText = "Synthetic" },
            new InteractionAttachment { Id = Guid.NewGuid(), ChatId = chat.Id, Type = AttachmentType.Image, StorageKey = shared },
            new InteractionAttachment { Id = Guid.NewGuid(), InteractionId = seed.Interaction, Type = AttachmentType.Image, StorageKey = shared },
            new ChatSummary { ChatId = chat.Id, ThroughMessageId = message.Id, ThroughCreatedAt = message.CreatedAt, Content = "Memory" });
        await db.SaveChangesAsync(Cancellation);
        var entry = new JournalEntry
        {
            Id = Guid.NewGuid(), UserProfileId = seed.Owner, PersonId = seed.Person, Title = "Note", Content = "Retain this",
            Sources = [new JournalSource { Kind = JournalSourceKind.Message, SourceId = message.Id, TitleSnapshot = "Earlier chat" }]
        };
        db.Add(entry);
        await db.SaveChangesAsync(Cancellation);
        Assert.True(await db.JournalSourceAvailableAsync(seed.Owner, JournalSourceKind.Message, message.Id, Cancellation));
        Assert.False(await db.JournalSourceAvailableAsync(Guid.NewGuid(), JournalSourceKind.Message, message.Id, Cancellation));

        await using var writer = fixture.CreateAsyncScope();
        await BindAsync(writer.ServiceProvider, seed.Owner);
        var current = writer.ServiceProvider.GetRequiredService<AppDbContext>();
        var person = await current.People.SingleAsync(row => row.Id == seed.Person, Cancellation);
        await writer.ServiceProvider.GetRequiredService<IPeoplePersistence>().DeletePersonAsync(person, Cancellation);
        await using var fresh = fixture.CreateAsyncScope();
        var check = fresh.ServiceProvider.GetRequiredService<AppDbContext>();
        var note = await check.JournalEntries.Include(row => row.Sources).SingleAsync(row => row.Id == entry.Id, Cancellation);
        Assert.Null(note.PersonId);
        Assert.Equal("Retain this", note.Content);
        Assert.Equal("Earlier chat", Assert.Single(note.Sources).TitleSnapshot);
        Assert.False(await check.JournalSourceAvailableAsync(seed.Owner, JournalSourceKind.Message, message.Id, Cancellation));
        Assert.False(await check.Chats.AnyAsync(row => row.Id == chat.Id, Cancellation));
        Assert.False(await check.ChatSummaries.AnyAsync(row => row.ChatId == chat.Id, Cancellation));
        Assert.False(await check.AnalysisConversationMessages.AnyAsync(row => row.Id == message.Id, Cancellation));
        Assert.False(await check.AttachmentTranscripts.AnyAsync(row => row.AttachmentId == audio.Id, Cancellation));
        Assert.True(await check.Chats.AnyAsync(row => row.Id == seed.ChatId, Cancellation));
        Assert.True(await storage.ExistsAsync(shared, Cancellation));
        Assert.False(await storage.ExistsAsync(unique, Cancellation));
    }

    [Fact]
    public async Task Chat_foundation_refuses_a_contact_moved_during_journal_save()
    {
        var foreign = await SeedAsync();
        var own = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var person = await db.People.SingleAsync(row => row.Id == own.Person, Cancellation);
        person.UserProfileId = foreign.Owner;
        db.JournalEntries.Add(new() { Id = Guid.NewGuid(), UserProfileId = own.Owner, PersonId = person.Id });
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        Assert.Null(db.Database.CurrentTransaction);
        Assert.False(await db.JournalEntries.AnyAsync(row => row.PersonId == person.Id, Cancellation));
        Assert.True(await db.People.AnyAsync(row => row.Id == person.Id && row.UserProfileId == own.Owner, Cancellation));
    }

    [Fact]
    public async Task Chat_foundation_rejects_foreign_sources_and_durable_parent_substitution()
    {
        var foreign = await SeedAsync();
        var own = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, own.Owner);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var entry = new JournalEntry { Id = Guid.NewGuid(), UserProfileId = own.Owner, PersonId = foreign.Person };
        db.Add(entry);
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        entry.PersonId = own.Person;
        var source = new JournalSource { Kind = JournalSourceKind.Interaction, SourceId = foreign.Interaction, Entry = entry };
        db.Add(source);
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        db.Entry(source).State = EntityState.Detached;
        db.Entry(entry).State = EntityState.Detached;
        var forged = db.Attach(new AnalysisConversationMessage { Id = Guid.NewGuid(), ChatId = own.ChatId });
        await using (var other = fixture.CreateAsyncScope())
        {
            var writer = other.ServiceProvider.GetRequiredService<AppDbContext>();
            var stored = ChatRow(foreign.ChatId, "user", "Original", 1);
            stored.Id = forged.Entity.Id;
            writer.Add(stored);
            await writer.SaveChangesAsync(Cancellation);
        }
        forged.Entity.Content = "Forbidden";
        await Assert.ThrowsAsync<NotFoundException>(() => db.SaveChangesAsync(Cancellation));
        Assert.Equal(EntityState.Modified, forged.State);
        Assert.Null(db.Database.CurrentTransaction);
        Assert.False(await db.JournalEntries.AnyAsync(row => row.Id == entry.Id, Cancellation));
        Assert.Equal("Original", (await db.AnalysisConversationMessages.AsNoTracking()
            .SingleAsync(row => row.Id == forged.Entity.Id, Cancellation)).Content);
    }
}
