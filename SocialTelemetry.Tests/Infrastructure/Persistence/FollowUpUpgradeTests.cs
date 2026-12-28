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
                Assert.Equal(new[] { provenance, chat, retry, outcome, usage, compaction },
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
                    VALUES ({question}, {interaction}, 'user', 'Question', {timestamp}, '[]')
                    """, Cancellation);
                await previous.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "AnalysisConversationMessages" SET "ReplyToMessageId" = {question}, "InputTokens" = 7, "OutputTokens" = 0
                    WHERE "Id" = {reply}
                    """, Cancellation);
            }

            await using var upgraded = new AppDbContext(options.Options);
            await upgraded.Database.MigrateAsync(Cancellation);
            Assert.Empty(await upgraded.Database.GetPendingMigrationsAsync(Cancellation));
            Assert.False(upgraded.Database.HasPendingModelChanges());
            var retainedInteraction = await upgraded.Interactions.SingleAsync(Cancellation);
            Assert.Equal(interaction, retainedInteraction.Id);
            Assert.Equal("Earlier description", retainedInteraction.Description);
            Assert.Null(retainedInteraction.OutcomeSummary);
            Assert.Null(retainedInteraction.OutcomeConclusions);
            Assert.Null(retainedInteraction.OutcomeSavedAt);
            Assert.Null(retainedInteraction.OutcomeVersion);
            Assert.Equal(interaction, (await upgraded.Chats.SingleAsync(Cancellation)).Id);
            Assert.Empty(await upgraded.ChatSummaries.ToListAsync(Cancellation));
            var history = await upgraded.AnalysisConversationMessages.OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).ToListAsync(Cancellation);
            Assert.Equal(3, history.Count);
            Assert.All(history, row =>
            {
                Assert.Equal(interaction, row.InteractionId);
                Assert.Null(row.LastFailureCode);
            });
            var newer = history.Single(row => row.Id == reply);
            Assert.Equal("[]", history.Single(row => row.Id == question).SelectedAttachmentIdsJson);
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
