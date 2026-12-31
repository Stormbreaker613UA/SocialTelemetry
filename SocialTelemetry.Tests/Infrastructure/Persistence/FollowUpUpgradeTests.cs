using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.People;
using SocialTelemetry.Infrastructure.Persistence;
using SocialTelemetry.Tests.Features.People;

namespace SocialTelemetry.Tests.Infrastructure.Persistence;

public abstract class FollowUpUpgradeContract<TFixture>(TFixture fixture) : IClassFixture<TFixture>
    where TFixture : PeopleApiFixture
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FollowUp_upgrade_retains_historical_messages_and_facts_without_inventing_provenance()
    {
        var directory = Directory.CreateTempSubdirectory("SocialTelemetry.FollowUp.Upgrade.");
        var schema = "messages_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<AppDbContext>();
        await using var scope = fixture.CreateAsyncScope();
        var sqlite = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.IsSqlite();
        NpgsqlConnection? admin = null;
        try
        {
            if (sqlite)
                options.UseSqlite(new SqliteConnectionStringBuilder
                    { DataSource = Path.Combine(directory.FullName, "upgrade.db"), Pooling = false }.ToString());
            else
            {
                admin = new NpgsqlConnection(fixture.DisposablePostgresConnection);
                await admin.OpenAsync(Cancellation);
                await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin);
                await create.ExecuteNonQueryAsync(Cancellation);
                options.UseNpgsql(new NpgsqlConnectionStringBuilder(fixture.DisposablePostgresConnection)
                    { SearchPath = schema, Pooling = false }.ToString());
            }

            var owner = Guid.NewGuid();
            var person = Guid.NewGuid();
            var interaction = Guid.NewGuid();
            var analysis = Guid.NewGuid();
            var message = Guid.NewGuid();
            var question = Guid.NewGuid();
            var reply = Guid.NewGuid();
            var second = Guid.NewGuid();
            var attachment = Guid.NewGuid();
            var version = Guid.NewGuid();
            var selection = System.Text.Json.JsonSerializer.Serialize(new[] { attachment });
            await using (var previous = new AppDbContext(options.Options))
            {
                var baseline = previous.Database.GetMigrations().Single(id => id.EndsWith("_AddFavoritesAndGroups", StringComparison.Ordinal));
                await previous.GetService<IMigrator>().MigrateAsync(baseline, Cancellation);
                previous.UserProfiles.Add(new() { Id = owner, DisplayName = "Existing owner" });
                previous.People.Add(new Person { Id = person, UserProfileId = owner, DisplayName = "Existing person" });
                previous.PersonFacts.Add(new PersonFact { PersonId = person, Value = "Preserved" });
                await previous.SaveChangesAsync(Cancellation);
                object timestamp = sqlite ? DateTimeOffset.UnixEpoch.UtcTicks : DateTimeOffset.UnixEpoch;
                await previous.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "Interactions" ("Id", "UserProfileId", "Title", "Description", "OccurredAt", "CreatedAt")
                    VALUES ({interaction}, {owner}, {"Existing"}, {"Earlier description"}, {timestamp}, {timestamp})
                    """, Cancellation);
                previous.InteractionAnalyses.Add(new InteractionAnalysis { Id = analysis, InteractionId = interaction,
                    Summary = "Legacy", Model = "original", Provider = "original" });
                await previous.SaveChangesAsync(Cancellation);
                await previous.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "AnalysisConversationMessages" ("Id", "InteractionAnalysisId", "Role", "Content", "CreatedAt")
                    VALUES ({message}, {analysis}, {"assistant"}, {"Existing reply"}, {timestamp})
                    """, Cancellation);
                var provenance = sqlite ? "20261218175518_AddFollowUpProvenance" : "20261218175515_AddFollowUpProvenance";
                var chat = sqlite ? "20261219152006_InteractionChat" : "20261219152003_InteractionChat";
                var retry = sqlite ? "20261220231315_ChatRetry" : "20261220231311_ChatRetry";
                var outcome = sqlite ? "20261221014916_InteractionOutcome" : "20261221014912_InteractionOutcome";
                var usage = sqlite ? "20261227170213_ChatTokenUsage" : "20261227170210_ChatTokenUsage";
                var compaction = sqlite ? "20261227230939_ChatCompaction" : "20261227230937_ChatCompaction";
                var ownership = sqlite ? "20261228215531_ChatOwnershipAndJournal" : "20261228215528_ChatOwnershipAndJournal";
                var references = sqlite ? "20261229012525_MessageInteractionReferences" : "20261229012520_MessageInteractionReferences";
                var sources = sqlite ? "20261231182335_GeneralAnswerSources" : "20261231182331_GeneralAnswerSources";
                Assert.Equal(new[] { provenance, chat, retry, outcome, usage, compaction, ownership, references, sources },
                    await previous.Database.GetPendingMigrationsAsync(Cancellation));
                await previous.GetService<IMigrator>().MigrateAsync(provenance, Cancellation);
                var later = new InteractionAnalysis { Id = second, InteractionId = interaction, Summary = "Later" };
                previous.InteractionAnalyses.Add(later);
                await previous.SaveChangesAsync(Cancellation);
                await previous.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "AnalysisConversationMessages" ("Id", "InteractionAnalysisId", "Role", "Content", "CreatedAt", "Provider", "Model")
                    VALUES ({reply}, {second}, {"assistant"}, {"Later reply"}, {timestamp}, {"provider"}, {"model"})
                    """, Cancellation);
                await previous.GetService<IMigrator>().MigrateAsync(usage, Cancellation);
                await previous.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "AnalysisConversationMessages" ("Id", "InteractionId", "Role", "Content", "CreatedAt", "SelectedAttachmentIdsJson")
                    VALUES ({question}, {interaction}, 'user', 'Question', {timestamp}, {selection})
                    """, Cancellation);
                await previous.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "AnalysisConversationMessages" SET "ReplyToMessageId" = {question}, "InputTokens" = 7, "OutputTokens" = 0
                    WHERE "Id" = {reply}
                    """, Cancellation);
                await previous.GetService<IMigrator>().MigrateAsync(compaction, Cancellation);
                await previous.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "Interactions" SET "OutcomeSummary" = 'Approved', "OutcomeConclusions" = 'Decision',
                        "OutcomeVersion" = {version}, "OutcomeSavedAt" = {timestamp} WHERE "Id" = {interaction}
                    """, Cancellation);
                await previous.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "InteractionAttachments" ("Id", "InteractionId", "Type", "Status", "StorageKey", "CreatedAt")
                    VALUES ({attachment}, {interaction}, {(int)AttachmentType.Audio}, {(int)AttachmentStatus.Ready}, 'audio', {timestamp})
                    """, Cancellation);
                await previous.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "AttachmentTranscripts" ("AttachmentId", "CorrectedText", "ReviewStatus", "ReviewedAt", "Version",
                        "SourceStorageKey", "SourceSha256", "CreatedAt", "UpdatedAt")
                    VALUES ({attachment}, 'Reviewed', 1, {timestamp}, {version}, 'audio', {new string('a', 64)}, {timestamp}, {timestamp})
                    """, Cancellation);
                await previous.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "ChatSummaries" ("ChatId", "Version", "ThroughMessageId", "ThroughCreatedAt", "Content", "Provider", "Model", "UpdatedAt")
                    VALUES ({interaction}, {version}, {message}, {timestamp}, 'Working', 'provider', 'model', {timestamp})
                    """, Cancellation);
            }

            await using var upgraded = new AppDbContext(options.Options);
            await upgraded.Database.MigrateAsync(Cancellation);
            Assert.Empty(await upgraded.Database.GetPendingMigrationsAsync(Cancellation));
            Assert.False(upgraded.Database.HasPendingModelChanges());
            var retainedInteraction = await upgraded.Interactions.SingleAsync(Cancellation);
            Assert.Equal(interaction, retainedInteraction.Id);
            Assert.Equal("Earlier description", retainedInteraction.Description);
            Assert.Equal("Approved", retainedInteraction.OutcomeSummary);
            Assert.Equal("Decision", retainedInteraction.OutcomeConclusions);
            Assert.Equal(DateTimeOffset.UnixEpoch, retainedInteraction.OutcomeSavedAt);
            Assert.Equal(version, retainedInteraction.OutcomeVersion);
            var retainedChat = await upgraded.Chats.SingleAsync(Cancellation);
            Assert.Equal(interaction, retainedChat.Id);
            Assert.Equal(interaction, retainedChat.InteractionId);
            Assert.Equal(DateTimeOffset.UnixEpoch, retainedChat.CreatedAt);
            var summary = await upgraded.ChatSummaries.SingleAsync(Cancellation);
            Assert.Equal(interaction, summary.ChatId);
            Assert.Equal(message, summary.ThroughMessageId);
            Assert.Equal(version, summary.Version);
            Assert.Equal("Working", summary.Content);
            var audio = await upgraded.InteractionAttachments.SingleAsync(Cancellation);
            Assert.Equal(attachment, audio.Id);
            Assert.Equal(interaction, audio.InteractionId);
            Assert.Null(audio.ChatId);
            Assert.Equal(AttachmentStatus.Ready, audio.Status);
            Assert.Equal("audio", audio.StorageKey);
            var transcript = await upgraded.AttachmentTranscripts.SingleAsync(Cancellation);
            Assert.Equal(attachment, transcript.AttachmentId);
            Assert.Equal("Reviewed", transcript.CorrectedText);
            Assert.Equal(version, transcript.Version);
            var history = await upgraded.AnalysisConversationMessages.OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).ToListAsync(Cancellation);
            Assert.Equal(3, history.Count);
            Assert.All(history, row =>
            {
                Assert.Equal(interaction, row.ChatId);
                Assert.Null(row.ReferencedInteractionIdsJson);
                Assert.Null(row.GeneralSourcesJson);
                Assert.Null(row.LastFailureCode);
            });
            var newer = history.Single(row => row.Id == reply);
            Assert.Equal(selection, history.Single(row => row.Id == question).SelectedAttachmentIdsJson);
            Assert.Equal(question, newer.ReplyToMessageId);
            Assert.Null(newer.SelectedAttachmentIdsJson);
            Assert.Equal(7, newer.InputTokens);
            Assert.Equal(0, newer.OutputTokens);
            Assert.Equal(second, newer.InteractionAnalysisId);
            Assert.Equal("provider", newer.Provider);
            Assert.Equal("model", newer.Model);
            Assert.Equal("Later reply", newer.Content);
            var retained = history.Single(row => row.Id == message);
            Assert.Equal(message, retained.Id);
            Assert.Equal(analysis, retained.InteractionAnalysisId);
            Assert.Equal("Existing reply", retained.Content);
            Assert.Equal("assistant", retained.Role);
            Assert.Null(retained.ReplyToMessageId);
            Assert.Null(retained.SelectedAttachmentIdsJson);
            Assert.Null(retained.InputTokens);
            Assert.Null(retained.OutputTokens);
            Assert.Equal(DateTimeOffset.UnixEpoch, retained.CreatedAt);
            Assert.Null(retained.Model);
            Assert.Null(retained.Provider);
            var fact = await upgraded.PersonFacts.SingleAsync(Cancellation);
            Assert.Equal("Preserved", fact.Value);
            Assert.Equal(person, fact.PersonId);
        }
        finally
        {
            if (admin is not null)
            {
                await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
                await drop.ExecuteNonQueryAsync(CancellationToken.None);
                await admin.DisposeAsync();
            }
            directory.Delete(true);
        }
    }
}

public sealed class FollowUpUpgradeTests(PeopleApiFixture fixture) : FollowUpUpgradeContract<PeopleApiFixture>(fixture);
[Collection("SQLite")]
public sealed class SqliteFollowUpUpgradeTests(SqliteApiFixture fixture) : FollowUpUpgradeContract<SqliteApiFixture>(fixture);
