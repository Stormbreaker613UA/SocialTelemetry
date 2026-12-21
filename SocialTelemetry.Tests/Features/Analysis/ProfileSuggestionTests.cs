using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.ProfileSuggestions;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.People;
using SocialTelemetry.Infrastructure.Persistence;
using SocialTelemetry.Infrastructure.Profiles;
using SocialTelemetry.Tests.Features.People;
using Pending = SocialTelemetry.Application.Features.ProfileSuggestions.GetPending;
using Review = SocialTelemetry.Application.Features.ProfileSuggestions.Review.Scenario;
using Resolve = SocialTelemetry.Application.Features.ProfileAccess.Resolve.Scenario;

namespace SocialTelemetry.Tests.Features.Analysis;

public abstract class ProfileSuggestionTestsContract<TFixture>(TFixture fixture) : IClassFixture<TFixture>
    where TFixture : PeopleApiFixture
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private sealed record Seed(Guid Owner, Guid Person, Guid Interaction, Guid Analysis, Guid Suggestion)
    {
        public string List => $"/analyses/{Analysis}/suggestions";
        public string Route => $"{List}/{Suggestion}";
    }

    private async Task<Seed> SeedAsync(string field = "Notes")
    {
        var owner = await fixture.CreateUserProfileAsync();
        var data = new Seed(owner, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.UtcNow.AddDays(-1);
        database.AddRange(
            new Person { Id = data.Person, UserProfileId = owner, DisplayName = "Target", Description = "Description before",
                Notes = "Notes before", HowWeMet = "How before", UpdatedAt = now },
            new Interaction { Id = data.Interaction, UserProfileId = owner, Title = "Source", Description = "Private input",
                Participants = [new InteractionParticipant { PersonId = data.Person }], CreatedAt = now, OccurredAt = now },
            new InteractionAnalysis { Id = data.Analysis, InteractionId = data.Interaction, Summary = "Source summary",
                Provider = "synthetic", Model = "model", SchemaVersion = "version", PromptVersion = "prompt",
                ResultJson = """{"private":"not an API payload"}""", CreatedAt = now },
            new SuggestedProfileUpdate { Id = data.Suggestion, InteractionAnalysisId = data.Analysis, PersonId = data.Person,
                Field = field, SuggestedValue = "Original proposal", CreatedAt = now });
        await database.SaveChangesAsync(Cancellation);
        return data;
    }

    [Theory]
    [InlineData("Description", "accept", null)]
    [InlineData("HowWeMet", "accept", "  Edited text  ")]
    [InlineData("Notes", "accept", "My notes")]
    [InlineData("Notes", "reject", null)]
    public async Task Review_requires_explicit_choice_and_preserves_original_and_source(string field, string action, string? edit)
    {
        var data = await SeedAsync(field);
        using var listing = await fixture.Client.GetAsync(data.List, Cancellation);
        Assert.Equal(HttpStatusCode.OK, listing.StatusCode);
        Assert.True(listing.Headers.CacheControl?.NoStore);
        var body = await listing.Content.ReadAsStringAsync(Cancellation);
        Assert.DoesNotContain("Private input", body);
        Assert.DoesNotContain("not an API payload", body);
        var page = await listing.Content.ReadFromJsonAsync<Pending.Result>(Cancellation);
        Assert.NotNull(page);
        var pending = Assert.Single(page.Suggestions);
        Assert.Equal(data.Suggestion, pending.Id);
        Assert.Equal(data.Person, pending.PersonId);
        Assert.Equal("Target", pending.DisplayName);
        Assert.Equal(field, pending.Field);
        Assert.Equal(SuggestionStatus.Pending, pending.Status);
        Assert.Equal("Original proposal", pending.SuggestedValue);
        Assert.Equal(data.Analysis, pending.AnalysisId);
        Assert.Equal(data.Interaction, pending.InteractionId);
        Assert.Equal("Source summary", pending.Summary);
        Assert.Equal("synthetic", pending.Provider);
        Assert.Equal("model", pending.Model);
        Assert.Equal("version", pending.SchemaVersion);
        Assert.Equal("prompt", pending.PromptVersion);
        Assert.Equal(pending.AnalysisCreatedAt, pending.CreatedAt);

        using var response = edit is null
            ? await fixture.Client.PostAsJsonAsync($"{data.Route}/{action}", new { }, Cancellation)
            : await fixture.Client.PostAsJsonAsync($"{data.Route}/{action}", new { EditedValue = edit }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reviewed = await response.Content.ReadFromJsonAsync<ReviewedSuggestion>(Cancellation);
        Assert.NotNull(reviewed);
        var accepted = action == "accept" ? edit ?? pending.SuggestedValue : null;
        Assert.Equal(accepted, reviewed.AcceptedValue);
        Assert.Equal(pending.SuggestedValue, reviewed.SuggestedValue);
        Assert.Equal(data.Suggestion, reviewed.Id);
        Assert.Equal(action == "accept" ? SuggestionStatus.Accepted : SuggestionStatus.Rejected, reviewed.Status);
        using var replay = await fixture.Client.PostAsJsonAsync($"{data.Route}/accept", new { EditedValue = "Overwrite" }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        var remaining = await fixture.Client.GetFromJsonAsync<Pending.Result>(data.List, Cancellation);
        Assert.NotNull(remaining);
        Assert.Empty(remaining.Suggestions);
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await database.SuggestedProfileUpdates.SingleAsync(s => s.Id == data.Suggestion, Cancellation);
        var person = await database.People.SingleAsync(p => p.Id == data.Person, Cancellation);
        Assert.Equal(pending.SuggestedValue, row.SuggestedValue);
        Assert.Equal(pending.CreatedAt, row.CreatedAt);
        Assert.Equal(accepted, row.AcceptedValue);
        Assert.Equal(reviewed.Status, row.Status);
        Assert.NotNull(row.ReviewedAt);
        Assert.Equal(reviewed.ReviewedAt, row.ReviewedAt.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(accepted is null ? pending.CreatedAt : row.ReviewedAt.Value, person.UpdatedAt);
        Assert.Equal(field == "Description" ? accepted : "Description before", person.Description);
        Assert.Equal(field == "HowWeMet" ? accepted : "How before", person.HowWeMet);
        Assert.Equal(field == "Notes" && accepted is not null ? accepted : "Notes before", person.Notes);
        Assert.False(await database.PersonFacts.AnyAsync(fact => fact.PersonId == data.Person, Cancellation));
        Assert.Single(await database.InteractionAnalyses.Where(a => a.InteractionId == data.Interaction).ToListAsync(Cancellation));
    }

    [Fact]
    public async Task Pending_is_bounded_ordered_and_disappears_with_its_actual_parents()
    {
        var data = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await database.SuggestedProfileUpdates.SingleAsync(s => s.Id == data.Suggestion, Cancellation);
        var second = new SuggestedProfileUpdate { Id = Guid.NewGuid(), PersonId = data.Person, InteractionAnalysisId = data.Analysis,
            Field = "Description", SuggestedValue = "Another", CreatedAt = row.CreatedAt };
        database.Add(second);
        await database.SaveChangesAsync(Cancellation);
        using var host = fixture.WithServices(services => services.PostConfigure<AnalysisOptions>(options => options.HistoryPageSize = 1));
        using var client = host.CreateClient();
        fixture.ConfigureProfileClient(client);
        var firstPage = await client.GetFromJsonAsync<Pending.Result>(data.List, Cancellation);
        var secondPage = await client.GetFromJsonAsync<Pending.Result>(data.List + "?offset=1", Cancellation);
        Assert.NotNull(firstPage);
        Assert.NotNull(secondPage);
        Assert.True(firstPage.HasMore);
        Assert.False(secondPage.HasMore);
        Assert.Equal(new[] { row.Id, second.Id }.Order(), new[] { Assert.Single(firstPage.Suggestions).Id, Assert.Single(secondPage.Suggestions).Id });
        using var badOffset = await client.GetAsync(data.List + "?offset=-1", Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, badOffset.StatusCode);
        using var deletion = await client.DeleteAsync($"/people/{data.Person}", Cancellation);
        Assert.Equal(HttpStatusCode.OK, deletion.StatusCode);
        var empty = await client.GetFromJsonAsync<Pending.Result>(data.List, Cancellation);
        Assert.NotNull(empty);
        Assert.Empty(empty.Suggestions);
        using var missing = await client.PostAsJsonAsync(data.Route + "/accept", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var removeSource = await client.DeleteAsync($"/interactions/{data.Interaction}", Cancellation);
        Assert.True(removeSource.IsSuccessStatusCode);
        using var gone = await client.GetAsync(data.List, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task Review_rejects_unusable_edits_and_non_profile_fields_without_mutation()
    {
        var data = await SeedAsync();
        foreach (var edit in new[] { null, "  ", new string('x', 4001) })
        {
            using var response = await fixture.Client.PostAsJsonAsync(data.Route + "/accept", new { EditedValue = edit }, Cancellation);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        await AssertPendingAsync(data);
        var invalid = await SeedAsync("UserProfileId");
        foreach (var action in new[] { "accept", "reject" })
        {
            using var denied = await fixture.Client.PostAsJsonAsync($"{invalid.Route}/{action}", new { }, Cancellation);
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        }
        await AssertPendingAsync(invalid);
    }

    private async Task AssertPendingAsync(Seed data)
    {
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await database.SuggestedProfileUpdates.SingleAsync(row => row.Id == data.Suggestion, Cancellation);
        Assert.Equal(SuggestionStatus.Pending, saved.Status);
        Assert.Equal("Original proposal", saved.SuggestedValue);
        Assert.Null(saved.ReviewedAt);
        Assert.Null(saved.AcceptedValue);
        Assert.Equal("Notes before", await database.People.Where(row => row.Id == data.Person).Select(row => row.Notes).SingleAsync(Cancellation));
    }

    [Fact]
    public async Task Both_owners_and_the_exact_analysis_are_required_even_for_legacy_cross_links()
    {
        var first = await SeedAsync();
        var second = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var foreign = await fixture.Client.GetAsync(first.List, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var wrongParent = await fixture.Client.PostAsJsonAsync($"{second.List}/{first.Suggestion}/accept", new { }, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, wrongParent.StatusCode);
        Assert.Equal(1, await database.SuggestedProfileUpdates.Where(row => row.Id == first.Suggestion)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.PersonId, second.Person), Cancellation));

        foreach (var owner in new[] { first.Owner, second.Owner })
        {
            await fixture.SelectProfileAsync(owner);
            using var list = await fixture.Client.GetAsync(first.List, Cancellation);
            if (owner == first.Owner)
            {
                Assert.Equal(HttpStatusCode.OK, list.StatusCode);
                var page = await list.Content.ReadFromJsonAsync<Pending.Result>(Cancellation);
                Assert.NotNull(page);
                Assert.Empty(page.Suggestions);
            }
            else Assert.Equal(HttpStatusCode.NotFound, list.StatusCode);
            foreach (var action in new[] { "accept", "reject" })
            {
                using var response = await fixture.Client.PostAsJsonAsync($"{first.Route}/{action}", new { }, Cancellation);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                Assert.DoesNotContain("Original proposal", await response.Content.ReadAsStringAsync(Cancellation));
            }
        }
        await AssertPendingAsync(first);
        await AssertPendingAsync(second);
    }

    private static async Task AdmitAsync(IServiceProvider services, Guid owner)
    {
        var selected = await services.GetRequiredService<LocalProfileSelectionService>().GetAsync(Cancellation);
        await services.GetRequiredService<Resolve>().ExecuteAsync(owner, selected.Version, Cancellation);
    }

    [Fact]
    public async Task Direct_calls_refuse_unverified_binding_and_preserve_unrelated_pending_work()
    {
        var data = await SeedAsync();
        await using var fake = fixture.CreateAsyncScope();
        var services = fake.ServiceProvider;
        var selected = await services.GetRequiredService<LocalProfileSelectionService>().GetAsync(Cancellation);
        services.GetRequiredService<LocalProfileOperation>().Bind(new(data.Owner, selected.Version), Cancellation);
        await Assert.ThrowsAsync<LocalAccessException>(() => services.GetRequiredService<Pending.Scenario>()
            .ExecuteAsync(data.Analysis, 0, Cancellation));
        await Assert.ThrowsAsync<LocalAccessException>(() => services.GetRequiredService<Review>()
            .AcceptAsync(data.Analysis, data.Suggestion, null, Cancellation));

        await using var scope = fixture.CreateAsyncScope();
        await AdmitAsync(scope.ServiceProvider, data.Owner);
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var person = await database.People.SingleAsync(row => row.Id == data.Person, Cancellation);
        person.Notes = "Unsaved";
        await Assert.ThrowsAsync<ConflictException>(() => scope.ServiceProvider.GetRequiredService<Review>()
            .RejectAsync(data.Analysis, data.Suggestion, Cancellation));
        Assert.Equal("Unsaved", person.Notes);
        Assert.True(database.ChangeTracker.HasChanges());
        await AssertPendingAsync(data);
    }

    [Theory]
    [InlineData("accept", true)]
    [InlineData("accept", false)]
    [InlineData("reject", true)]
    [InlineData("reject", false)]
    public async Task Disabled_change_detection_refuses_review_before_reload_or_transaction(string action, bool edit)
    {
        var data = await SeedAsync();
        var gate = new ReviewGate();
        using var host = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(gate)));
        await using var scope = host.Services.CreateAsyncScope();
        await AdmitAsync(scope.ServiceProvider, data.Owner);
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var review = scope.ServiceProvider.GetRequiredService<Review>();
        var person = await database.People.SingleAsync(row => row.Id == data.Person, Cancellation);
        var notes = database.Entry(person).Property(row => row.Notes);
        database.ChangeTracker.AutoDetectChangesEnabled = false;
        if (edit) person.Notes = "Unsaved";
        gate.Target = database;
        gate.Release.TrySetResult();

        await Assert.ThrowsAsync<ConflictException>(() => action == "accept"
            ? review.AcceptAsync(data.Analysis, data.Suggestion, "Edited proposal", Cancellation)
            : review.RejectAsync(data.Analysis, data.Suggestion, Cancellation));

        Assert.False(gate.Starting.Task.IsCompleted);
        Assert.Null(database.Database.CurrentTransaction);
        Assert.False(database.ChangeTracker.AutoDetectChangesEnabled);
        Assert.Same(person, Assert.Single(database.People.Local));
        Assert.Equal(edit ? "Unsaved" : "Notes before", notes.CurrentValue);
        Assert.Equal("Notes before", notes.OriginalValue);
        Assert.False(notes.IsModified);
        await AssertPendingAsync(data);
    }

    [Fact]
    public async Task Failed_commit_rolls_back_both_changes_and_does_not_queue_a_retry()
    {
        var data = await SeedAsync();
        var gate = new ReviewGate { FailCommit = true };
        using var host = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(gate)));
        await using var scope = host.Services.CreateAsyncScope();
        await AdmitAsync(scope.ServiceProvider, data.Owner);
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        gate.Target = database;
        await Assert.ThrowsAsync<SyntheticFailure>(() => scope.ServiceProvider.GetRequiredService<Review>()
            .AcceptAsync(data.Analysis, data.Suggestion, "edited", Cancellation));
        Assert.Null(database.Database.CurrentTransaction);
        Assert.False(database.ChangeTracker.HasChanges());
        Assert.Equal("Notes before", Assert.Single(database.People.Local).Notes);
        Assert.Equal(SuggestionStatus.Pending, Assert.Single(database.SuggestedProfileUpdates.Local).Status);
        await AssertPendingAsync(data);
    }

    [Fact]
    public async Task Waiting_second_host_with_tracked_pending_cannot_replace_a_committed_review()
    {
        var data = await SeedAsync();
        var winner = new ReviewGate();
        var waiter = new ReviewGate();
        using var hostA = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(winner)));
        using var hostB = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(waiter)));
        await using var first = hostA.Services.CreateAsyncScope();
        await using var second = hostB.Services.CreateAsyncScope();
        await AdmitAsync(first.ServiceProvider, data.Owner);
        await AdmitAsync(second.ServiceProvider, data.Owner);
        winner.Target = first.ServiceProvider.GetRequiredService<AppDbContext>();
        waiter.Target = second.ServiceProvider.GetRequiredService<AppDbContext>();
        var stale = await waiter.Target.SuggestedProfileUpdates.Include(row => row.Person)
            .SingleAsync(row => row.Id == data.Suggestion, Cancellation);
        Assert.Equal(SuggestionStatus.Pending, stale.Status);
        var accept = first.ServiceProvider.GetRequiredService<Review>().AcceptAsync(data.Analysis, data.Suggestion, "Winner", Cancellation);
        await winner.AtCommit.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        // SQLite can block synchronously when beginning the second writer transaction.
        var reject = Task.Run(() => second.ServiceProvider.GetRequiredService<Review>()
            .RejectAsync(data.Analysis, data.Suggestion, Cancellation), Cancellation);
        try { await waiter.Starting.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation); }
        finally { winner.Release.TrySetResult(); waiter.Release.TrySetResult(); }
        Assert.Equal(SuggestionStatus.Accepted, (await accept).Status);
        await Assert.ThrowsAsync<ConflictException>(() => reject);
        Assert.Equal(SuggestionStatus.Accepted, stale.Status);
        Assert.Equal("Winner", stale.Person.Notes);
        await using var verify = fixture.CreateAsyncScope();
        var saved = await verify.ServiceProvider.GetRequiredService<AppDbContext>().SuggestedProfileUpdates
            .Include(row => row.Person).SingleAsync(row => row.Id == data.Suggestion, Cancellation);
        Assert.Equal("Winner", saved.AcceptedValue);
        Assert.Equal(saved.AcceptedValue, saved.Person.Notes);
        Assert.Equal(SuggestionStatus.Accepted, saved.Status);
    }

    [Theory]
    [InlineData("accept", SuggestionStatus.Accepted)]
    [InlineData("reject", SuggestionStatus.Rejected)]
    public async Task Committed_review_is_delivered_after_owner_switch(string action, SuggestionStatus expected)
    {
        var data = await SeedAsync();
        var other = await fixture.CreateUserProfileAsync(select: false);
        var gate = new ReviewGate { PauseAfterCommit = true };
        using var host = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(gate)));
        using var client = host.CreateClient();
        fixture.ConfigureProfileClient(client);
        var pendingResponse = client.PostAsJsonAsync($"{data.Route}/{action}", new { }, Cancellation);
        await gate.AtCommit.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var decision = await database.SuggestedProfileUpdates.AsNoTracking()
                .SingleAsync(row => row.Id == data.Suggestion, Cancellation);
            Assert.Equal(expected, decision.Status);
            var selector = scope.ServiceProvider.GetRequiredService<LocalProfileSelectionService>();
            var selection = await selector.GetAsync(Cancellation);
            await selector.SelectAsync(other, selection.Version, Cancellation);
            Assert.True(gate.CommitToken.IsCancellationRequested);
        }
        finally { gate.Release.TrySetResult(); }
        using var response = await pendingResponse;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<ReviewedSuggestion>(Cancellation);
        Assert.NotNull(result);
        Assert.Equal(expected, result.Status);
        Assert.Equal(data.Suggestion, result.Id);
        Assert.Equal(data.Person, result.PersonId);
    }

    private sealed class SyntheticFailure : Exception;

    private sealed class ReviewGate : DbTransactionInterceptor
    {
        public AppDbContext? Target { get; set; }
        public bool FailCommit { get; init; }
        public bool PauseAfterCommit { get; init; }
        public CancellationToken CommitToken { get; private set; }
        public TaskCompletionSource Starting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AtCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (Target is not null && eventData.Context == Target) Starting.TrySetResult();
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Target is null || eventData.Context != Target ||
                !Target.SuggestedProfileUpdates.Local.Any(row => row.Status != SuggestionStatus.Pending)) return result;
            if (FailCommit) throw new SyntheticFailure();
            AtCommit.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            return result;
        }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!PauseAfterCommit || eventData.Context is not AppDbContext database ||
                !database.SuggestedProfileUpdates.Local.Any(row => row.Status != SuggestionStatus.Pending)) return;
            CommitToken = cancellationToken;
            AtCommit.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        }
    }
}

public sealed class ProfileSuggestionTests(PeopleApiFixture fixture) : ProfileSuggestionTestsContract<PeopleApiFixture>(fixture);
public sealed class SqliteProfileSuggestionTests(SqliteApiFixture fixture) : ProfileSuggestionTestsContract<SqliteApiFixture>(fixture);
