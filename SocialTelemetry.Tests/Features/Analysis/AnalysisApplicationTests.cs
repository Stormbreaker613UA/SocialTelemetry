using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Contracts.Storage;
using SocialTelemetry.Application.Exceptions;
using SocialTelemetry.Application.Features.Analysis;
using SocialTelemetry.Application.Options;
using SocialTelemetry.Domain.Interactions;
using SocialTelemetry.Domain.People;
using SocialTelemetry.Infrastructure.Persistence;
using SocialTelemetry.Infrastructure.Profiles;
using SocialTelemetry.Application.Features.LocalAccess;
using SocialTelemetry.Tests.Features.People;
using AppAnalysis = SocialTelemetry.Application.Features.Analysis.AnalyzeInteraction;
using History = SocialTelemetry.Application.Features.Analysis.GetForInteraction;
using Detail = SocialTelemetry.Application.Features.Analysis.GetById;
using HistoryResponse = SocialTelemetry.Api.Features.Analysis.GetForInteraction.Response;
using DetailResponse = SocialTelemetry.Api.Features.Analysis.GetById.Response;
using ProposedUpdate = SocialTelemetry.Application.Contracts.AI.Models.SuggestedProfileUpdate;

namespace SocialTelemetry.Tests.Features.Analysis;

public abstract class AnalysisApplicationTestsContract<TFixture>(TFixture fixture) : IClassFixture<TFixture>
    where TFixture : PeopleApiFixture
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Saved_analysis_round_trips_typed_result_and_provenance_without_reanalysis()
    {
        var data = await SeedAsync();
        var observer = new CommitObserver();
        using var app = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(observer)));
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await BindAsync(services, data.Owner);
        var database = services.GetRequiredService<AppDbContext>();
        observer.Target = database;
        var provider = new ProbeProvider(database, observer);
        var created = await CreateScenario(services, provider).ExecuteAsync(new(data.InteractionId, "private-question", []), Cancellation);

        using var response = await fixture.Client.GetAsync($"/analyses/{created.Id}", Cancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync(Cancellation);
        Assert.DoesNotContain("private-question", body);
        Assert.DoesNotContain("resultJson", body);
        var detail = await response.Content.ReadFromJsonAsync<DetailResponse>(Cancellation);
        Assert.NotNull(detail);
        Assert.Equal(created.Id, detail.Id);
        Assert.Equal(data.InteractionId, detail.InteractionId);
        Assert.Equal(created.Provider, detail.Provider);
        Assert.Equal(created.Model, detail.Model);
        Assert.Equal(created.PromptVersion, detail.PromptVersion);
        Assert.Equal(created.SchemaVersion, detail.SchemaVersion);
        Assert.Equal(created.CreatedAt, detail.CreatedAt, TimeSpan.FromMilliseconds(1));
        Assert.Equal(created.Analysis.Summary, detail.Summary);
        Assert.Equal(JsonSerializer.Serialize(created.Analysis), JsonSerializer.Serialize(detail.Result));
        Assert.False(detail.HasNewerEvidence);
        var legacy = await fixture.Client.GetFromJsonAsync<DetailResponse>($"/analyses/{data.HistoricalId}", Cancellation);
        Assert.NotNull(legacy);
        Assert.Equal("Historical summary", legacy.Summary);
        Assert.Equal("legacy", legacy.SchemaVersion);
        Assert.Null(legacy.Result);
        Assert.Null(legacy.PromptVersion);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(2, await database.InteractionAnalyses.CountAsync(row => row.InteractionId == data.InteractionId, Cancellation));
        Assert.Equal(2, await database.SuggestedProfileUpdates.CountAsync(row => row.InteractionAnalysisId == created.Id, Cancellation));

        using var deletion = await fixture.Client.DeleteAsync($"/people/{data.PersonId}", Cancellation);
        Assert.Equal(HttpStatusCode.OK, deletion.StatusCode);
        Assert.False(await database.SuggestedProfileUpdates.AnyAsync(row => row.InteractionAnalysisId == created.Id, Cancellation));
        var historical = await fixture.Client.GetFromJsonAsync<DetailResponse>($"/analyses/{created.Id}", Cancellation);
        Assert.NotNull(historical);
        Assert.Equal(JsonSerializer.Serialize(created.Analysis), JsonSerializer.Serialize(historical.Result));
    }

    [Theory]
    [InlineData("null-fact")]
    [InlineData("confidence")]
    [InlineData("suggestion-field")]
    [InlineData("suggestion-value")]
    [InlineData("text-length")]
    [InlineData("unsupported-version")]
    public async Task Invalid_saved_result_returns_only_its_metadata_without_rewriting_history(string fault)
    {
        var data = await SeedAsync();
        var result = new InteractionAnalysisResult("Saved summary") { Tone = "private-marker" };
        result = fault switch
        {
            "null-fact" => result with { ObservedFacts = [null!] },
            "confidence" => result with { Interpretations = [new("Meaning", 1.01m, [data.InteractionId])] },
            "suggestion-field" => result with { SuggestedProfileUpdates = [new(data.PersonId, "UserProfileId", "value")] },
            "suggestion-value" => result with { SuggestedProfileUpdates = [new(data.PersonId, "Notes", " ")] },
            "text-length" => result with { Translation = new string('x', 4001) },
            "unsupported-version" => result,
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        var row = new InteractionAnalysis
        {
            Id = Guid.NewGuid(), InteractionId = data.InteractionId, CreatedAt = DateTimeOffset.UtcNow,
            Summary = result.Summary, Provider = "synthetic-provider", Model = "synthetic-model",
            SchemaVersion = fault == "unsupported-version" ? "unknown-version" : AppAnalysis.AnalysisContract.SchemaVersion,
            ResultJson = JsonSerializer.Serialize(result, AiContextBuilder.JsonOptions)
        };
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        database.Add(row);
        await database.SaveChangesAsync(Cancellation);
        var saved = database.InteractionAnalyses.AsNoTracking().Where(analysis => analysis.Id == row.Id)
            .Select(analysis => analysis.ResultJson);
        var before = await saved.SingleAsync(Cancellation);
        Assert.Contains("private-marker", before);

        using var response = await fixture.Client.GetAsync($"/analyses/{row.Id}", Cancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("private-marker", await response.Content.ReadAsStringAsync(Cancellation));
        var detail = await response.Content.ReadFromJsonAsync<DetailResponse>(Cancellation);
        Assert.NotNull(detail);
        Assert.Equal(row.Id, detail.Id);
        Assert.Equal(row.InteractionId, detail.InteractionId);
        Assert.Equal(row.Summary, detail.Summary);
        Assert.Equal(row.SchemaVersion, detail.SchemaVersion);
        Assert.Equal(row.Model, detail.Model);
        Assert.Equal(row.Provider, detail.Provider);
        Assert.Null(detail.Result);
        Assert.Equal(before, await saved.SingleAsync(Cancellation));
    }

    [Fact]
    public async Task History_pages_are_bounded_in_SQL_with_stable_ties_and_no_result_payloads()
    {
        var data = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var timestamp = DateTimeOffset.UtcNow.AddDays(1);
        var rows = Enumerable.Range(1, 3).Select(number => new InteractionAnalysis
        {
            Id = Guid.NewGuid(), InteractionId = data.InteractionId, CreatedAt = timestamp,
            Summary = $"Entry {number}", SchemaVersion = AppAnalysis.AnalysisContract.SchemaVersion,
            ResultJson = """{"summary":"private-incomplete"}"""
        }).ToArray();
        database.AddRange(rows);
        await database.SaveChangesAsync(Cancellation);
        var observer = new HistoryCommandObserver();
        using var app = fixture.WithServices(services =>
        {
            services.PostConfigure<AnalysisOptions>(options => options.HistoryPageSize = 2);
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(observer));
        });
        using var client = app.CreateClient();
        fixture.ConfigureProfileClient(client);
        var url = $"/interactions/{data.InteractionId}/analyses";
        var first = await client.GetFromJsonAsync<HistoryResponse>(url, Cancellation);
        Assert.NotNull(first);
        Assert.True(first.HasMore);
        Assert.NotNull(observer.Command);
        Assert.Contains("LIMIT", observer.Command);
        Assert.DoesNotContain("ResultJson", observer.Command);
        var second = await client.GetFromJsonAsync<HistoryResponse>(url + "?offset=2", Cancellation);
        Assert.NotNull(second);
        Assert.False(second.HasMore);
        var ids = rows.Select(row => row.Id).OrderDescending().Append(data.HistoricalId);
        Assert.Equal(ids, first.Analyses.Concat(second.Analyses).Select(row => row.Id));
        var pastEnd = await client.GetFromJsonAsync<HistoryResponse>(url + "?offset=4", Cancellation);
        Assert.NotNull(pastEnd);
        Assert.Empty(pastEnd.Analyses);
        using var invalid = await client.GetAsync(url + "?offset=-1", Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var incomplete = await client.GetFromJsonAsync<DetailResponse>($"/analyses/{rows[0].Id}", Cancellation);
        Assert.NotNull(incomplete);
        Assert.Null(incomplete.Result);
        Assert.Equal(rows[0].Summary, incomplete.Summary);
    }

    private sealed class HistoryCommandObserver : DbCommandInterceptor
    {
        public string? Command { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("InteractionAnalyses", StringComparison.Ordinal))
                Command = command.CommandText;
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task History_and_detail_require_admission_and_hide_foreign_and_missing_records()
    {
        var data = await SeedAsync();
        await using (var forged = fixture.CreateAsyncScope())
        {
            var services = forged.ServiceProvider;
            var list = services.GetRequiredService<History.Scenario>();
            var detail = services.GetRequiredService<Detail.Scenario>();
            await Assert.ThrowsAsync<LocalProfileAccessException>(() => list.ExecuteAsync(data.InteractionId, 0, Cancellation));
            var selected = await services.GetRequiredService<LocalProfileSelectionService>().GetAsync(Cancellation);
            services.GetRequiredService<LocalProfileOperation>().Bind(new(data.Owner, selected.Version), Cancellation);
            await Assert.ThrowsAsync<LocalAccessException>(() => detail.ExecuteAsync(data.HistoricalId, Cancellation));
            await Assert.ThrowsAsync<LocalAccessException>(() => list.ExecuteAsync(data.InteractionId, 0, Cancellation));
        }
        var other = await fixture.CreateUserProfileAsync();
        await using var scope = fixture.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, other);
        await Assert.ThrowsAsync<NotFoundException>(() => scope.ServiceProvider.GetRequiredService<Detail.Scenario>()
            .ExecuteAsync(data.HistoricalId, Cancellation));
        await Assert.ThrowsAsync<NotFoundException>(() => scope.ServiceProvider.GetRequiredService<History.Scenario>()
            .ExecuteAsync(data.InteractionId, 0, Cancellation));
        foreach (var path in new[] { $"/interactions/{data.InteractionId}/analyses", $"/interactions/{Guid.NewGuid()}/analyses",
                     $"/analyses/{data.HistoricalId}", $"/analyses/{Guid.NewGuid()}" })
        {
            using var response = await fixture.Client.GetAsync(path, Cancellation);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.DoesNotContain("Historical summary", await response.Content.ReadAsStringAsync(Cancellation));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Newer_evidence_only_counts_ready_attachments_or_later_reviewed_transcripts(bool transcript)
    {
        var data = await SeedAsync();
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var analysis = await database.InteractionAnalyses.SingleAsync(row => row.Id == data.HistoricalId, Cancellation);
        var audio = "ID3synthetic"u8.ToArray();
        var attachment = new InteractionAttachment
        {
            Id = Guid.NewGuid(), InteractionId = data.InteractionId, Type = transcript ? AttachmentType.Audio : AttachmentType.Text,
            CreatedAt = analysis.CreatedAt.AddMinutes(transcript ? -1 : 1), Status = transcript ? AttachmentStatus.Ready : AttachmentStatus.Pending,
            TextContent = transcript ? null : "new text"
        };
        if (transcript)
        {
            var storage = scope.ServiceProvider.GetRequiredService<IAttachmentStorage>();
            using var bytes = new MemoryStream(audio);
            attachment.MimeType = "audio/mpeg";
            attachment.StorageKey = await storage.SaveAsync(bytes, "synthetic.mp3", attachment.MimeType, Cancellation);
            Assert.True(await storage.CompleteUploadAsync(attachment.StorageKey, Cancellation));
        }
        database.Add(attachment);
        await database.SaveChangesAsync(Cancellation);
        var url = $"/analyses/{data.HistoricalId}";
        var before = await fixture.Client.GetFromJsonAsync<DetailResponse>(url, Cancellation);
        Assert.NotNull(before);
        Assert.False(before.HasNewerEvidence);
        if (transcript)
        {
            var reviewed = analysis.CreatedAt.AddMinutes(1);
            var review = new AttachmentTranscript
            {
                AttachmentId = attachment.Id, SourceStorageKey = Guid.NewGuid().ToString("N"), SourceSha256 = Convert.ToHexString(SHA256.HashData(audio)),
                CreatedAt = reviewed, UpdatedAt = reviewed, ReviewedAt = reviewed, ReviewStatus = TranscriptReviewStatus.Reviewed,
                Version = Guid.NewGuid(), CorrectedText = "reviewed"
            };
            database.Add(review);
            await database.SaveChangesAsync(Cancellation);
            var mismatched = await fixture.Client.GetFromJsonAsync<DetailResponse>(url, Cancellation);
            Assert.NotNull(mismatched);
            Assert.False(mismatched.HasNewerEvidence);
            Assert.NotNull(attachment.StorageKey);
            review.SourceStorageKey = attachment.StorageKey;
            review.Version = Guid.NewGuid();
        }
        else attachment.Status = AttachmentStatus.Ready;
        await database.SaveChangesAsync(Cancellation);
        var after = await fixture.Client.GetFromJsonAsync<DetailResponse>(url, Cancellation);
        Assert.NotNull(after);
        Assert.True(after.HasNewerEvidence);
        Assert.Null(after.Result);
        var page = await fixture.Client.GetFromJsonAsync<HistoryResponse>($"/interactions/{data.InteractionId}/analyses", Cancellation);
        Assert.NotNull(page);
        Assert.True(Assert.Single(page.Analyses).HasNewerEvidence);
    }

    [Fact]
    public async Task Direct_analysis_requires_bound_owner_and_rejects_foreign_context_before_provider()
    {
        var data = await SeedAsync();
        var other = await fixture.CreateUserProfileAsync();
        await using var scope = fixture.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = services.GetRequiredService<AppDbContext>();
        var provider = new ProbeProvider(database, new CommitObserver());
        var scenario = CreateScenario(services, provider);
        var unbound = await Assert.ThrowsAsync<LocalProfileAccessException>(() => scenario.ExecuteAsync(new(data.InteractionId, null, []), Cancellation));
        Assert.Equal(LocalProfileFailure.SelectionRequired, unbound.Failure);
        await BindAsync(services, other);
        await Assert.ThrowsAsync<NotFoundException>(() => scenario.ExecuteAsync(new(data.InteractionId, null, []), Cancellation));
        Assert.Equal(0, provider.Calls);
        Assert.Equal(0, provider.Leases);
        Assert.Null(database.Database.CurrentTransaction);
        Assert.Equal(1, await database.InteractionAnalyses.CountAsync(analysis => analysis.InteractionId == data.InteractionId, Cancellation));
    }

    [Theory]
    [InlineData("modified")]
    [InlineData("added")]
    [InlineData("deleted")]
    public async Task Direct_analysis_refuses_existing_caller_changes_before_snapshot_or_provider(string change)
    {
        var data = await SeedAsync();
        var observer = new CommitObserver();
        using var application = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(observer)));
        await using var scope = application.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await BindAsync(services, data.Owner);
        var database = services.GetRequiredService<AppDbContext>();
        observer.Target = database;
        var person = await database.People.SingleAsync(person => person.Id == data.PersonId, Cancellation);
        Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry pending;
        if (change == "added")
            pending = database.PersonFacts.Add(new PersonFact { Id = Guid.NewGuid(), PersonId = data.PersonId, Value = "Unsaved caller fact" });
        else if (change == "deleted")
            pending = database.People.Remove(person);
        else
        {
            person.Notes = "Unsaved caller notes";
            pending = database.Entry(person);
        }
        var provider = new ProbeProvider(database, observer);
        await Assert.ThrowsAsync<ConflictException>(() => CreateScenario(services, provider)
            .ExecuteAsync(new(data.InteractionId, null, []), Cancellation));
        Assert.Equal(0, provider.Calls);
        Assert.Equal(0, provider.Leases);
        Assert.False(observer.SnapshotCommitted);
        Assert.False(observer.FinalCommitted);
        Assert.Null(database.Database.CurrentTransaction);
        var expectedState = change switch
        {
            "added" => EntityState.Added,
            "deleted" => EntityState.Deleted,
            _ => EntityState.Modified
        };
        Assert.Equal(expectedState, pending.State);
        if (change == "modified") Assert.Equal("Unsaved caller notes", person.Notes);
        if (change == "added") Assert.Equal("Unsaved caller fact", Assert.IsType<PersonFact>(pending.Entity).Value);
        Assert.Equal("Original notes", database.Entry(person).Property(person => person.Notes).OriginalValue);
        await AssertHistoricalOnlyAsync(data);
        await using var checking = fixture.CreateAsyncScope();
        Assert.Equal("Original notes", await checking.ServiceProvider.GetRequiredService<AppDbContext>().People
            .Where(person => person.Id == data.PersonId).Select(person => person.Notes).SingleAsync(Cancellation));
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("inference")]
    [InlineData("lease")]
    public async Task Direct_analysis_refuses_caller_changes_introduced_during_awaited_work(string phase)
    {
        var data = await SeedAsync();
        var observer = new CommitObserver();
        using var application = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(observer)));
        await using var scope = application.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await BindAsync(services, data.Owner);
        var database = services.GetRequiredService<AppDbContext>();
        observer.Target = database;
        var person = await database.People.SingleAsync(person => person.Id == data.PersonId, Cancellation);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task PauseAsync()
        {
            entered.TrySetResult();
            await resume.Task.WaitAsync(deadline.Token);
        }
        var persistence = new BoundaryPersistence(services.GetRequiredService<IAnalysisPersistence>())
        {
            AfterBuild = phase == "snapshot" ? PauseAsync : null
        };
        var provider = new ProbeProvider(database, observer)
        {
            DuringInference = phase == "inference" ? PauseAsync : null,
            DuringLease = phase == "lease" ? PauseAsync : null
        };
        var execution = CreateScenario(services, provider, persistence).ExecuteAsync(new(data.InteractionId, null, []), deadline.Token);
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            Assert.Equal(phase != "inference", database.Database.CurrentTransaction is not null);
            person.Notes = "Unsupplied notes introduced while awaiting";
            resume.TrySetResult();
            await Assert.ThrowsAsync<ConflictException>(() => execution);
        }
        finally { resume.TrySetResult(); }
        Assert.Equal(phase == "snapshot" ? 0 : 1, provider.Calls);
        Assert.Equal(phase == "lease" ? 1 : 0, provider.Leases);
        Assert.Equal(provider.Leases, provider.DisposedLeases);
        Assert.False(observer.LeaseActive);
        Assert.False(observer.FinalCommitted);
        Assert.False(provider.ValidatedAfterSqlSave);
        Assert.Null(database.Database.CurrentTransaction);
        Assert.Equal(EntityState.Modified, database.Entry(person).State);
        Assert.Equal("Unsupplied notes introduced while awaiting", person.Notes);
        Assert.Equal("Original notes", database.Entry(person).Property(person => person.Notes).OriginalValue);
        Assert.DoesNotContain(database.ChangeTracker.Entries<InteractionAnalysis>(), entry => entry.State == EntityState.Added);
        Assert.DoesNotContain(database.ChangeTracker.Entries<SocialTelemetry.Domain.People.SuggestedProfileUpdate>(), entry => entry.State == EntityState.Added);
        await AssertHistoricalOnlyAsync(data);
        await using var checking = fixture.CreateAsyncScope();
        Assert.Equal("Original notes", await checking.ServiceProvider.GetRequiredService<AppDbContext>().People
            .Where(person => person.Id == data.PersonId).Select(person => person.Notes).SingleAsync(Cancellation));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("lease")]
    [InlineData("commit")]
    public async Task Direct_analysis_keeps_snapshot_inference_save_lease_commit_order_and_atomic_rollback(string failure)
    {
        var data = await SeedAsync();
        var observer = new CommitObserver { FailCommit = failure == "commit" };
        using var application = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(observer)));
        ProbeProvider provider;
        await using (var scope = application.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            await BindAsync(services, data.Owner);
            var database = services.GetRequiredService<AppDbContext>();
            observer.Target = database;
            provider = new ProbeProvider(database, observer) { FailLease = failure == "lease" };
            var scenario = CreateScenario(services, provider);
            if (failure == "lease")
            {
                var rejected = await Assert.ThrowsAsync<AiProviderException>(() => scenario.ExecuteAsync(new(data.InteractionId, null, []), Cancellation));
                Assert.Equal(AiFailure.ExecutionInvalidated, rejected.Failure);
            }
            else if (failure == "commit")
                await Assert.ThrowsAsync<SyntheticCommitFailure>(() => scenario.ExecuteAsync(new(data.InteractionId, null, []), Cancellation));
            else
            {
                var result = await scenario.ExecuteAsync(new(data.InteractionId, null, []), Cancellation);
                Assert.Equal("synthetic-provider", result.Provider);
                Assert.Equal(AppAnalysis.AnalysisContract.SchemaVersion, result.SchemaVersion);
                Assert.Equal(AppAnalysis.AnalysisContract.PromptVersion, result.PromptVersion);
            }
            Assert.True(observer.SnapshotCommitted);
            Assert.True(provider.ValidatedAfterSqlSave);
            Assert.Equal(1, provider.Leases);
            Assert.Equal(1, provider.DisposedLeases);
            Assert.Equal(failure == "none", provider.DisposedAfterCommit);
            Assert.Equal(failure == "none", observer.FinalCommitted);
            Assert.Null(database.Database.CurrentTransaction);
        }
        await using var verification = fixture.CreateAsyncScope();
        var stored = verification.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(failure == "none" ? 2 : 1, await stored.InteractionAnalyses.CountAsync(analysis => analysis.InteractionId == data.InteractionId, Cancellation));
        Assert.Equal(failure == "none" ? 2 : 0, await stored.SuggestedProfileUpdates.CountAsync(suggestion => suggestion.InteractionAnalysis.InteractionId == data.InteractionId, Cancellation));
        var historical = await stored.InteractionAnalyses.SingleAsync(analysis => analysis.Id == data.HistoricalId, Cancellation);
        Assert.Equal("Historical summary", historical.Summary);
        Assert.Null(historical.ResultJson);
        Assert.Equal("Original notes", await stored.People.Where(person => person.Id == data.PersonId).Select(person => person.Notes).SingleAsync(Cancellation));
        Assert.False(await stored.PersonFacts.AnyAsync(fact => fact.PersonId == data.PersonId, Cancellation));
    }

    [Fact]
    public async Task Direct_source_change_during_inference_rejects_before_lease_and_preserves_old_analysis()
    {
        var data = await SeedAsync();
        var observer = new CommitObserver();
        using var application = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(observer)));
        await using var scope = application.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await BindAsync(services, data.Owner);
        var database = services.GetRequiredService<AppDbContext>();
        observer.Target = database;
        var provider = new ProbeProvider(database, observer)
        {
            DuringInference = async () =>
            {
                await using var writer = fixture.CreateAsyncScope();
                var writing = writer.ServiceProvider.GetRequiredService<AppDbContext>();
                var interaction = await writing.Interactions.SingleAsync(interaction => interaction.Id == data.InteractionId, Cancellation);
                interaction.Description = "Changed during inference";
                await writing.SaveChangesAsync(Cancellation);
            }
        };
        var stale = await Assert.ThrowsAsync<AiProviderException>(() => CreateScenario(services, provider).ExecuteAsync(new(data.InteractionId, null, []), Cancellation));
        Assert.Equal(AiFailure.StaleContext, stale.Failure);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(0, provider.Leases);
        Assert.Null(database.Database.CurrentTransaction);
        Assert.Equal(1, await database.InteractionAnalyses.CountAsync(analysis => analysis.InteractionId == data.InteractionId, Cancellation));
        Assert.False(await database.SuggestedProfileUpdates.AnyAsync(suggestion => suggestion.InteractionAnalysis.InteractionId == data.InteractionId, Cancellation));
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("model")]
    [InlineData("inference")]
    public async Task Direct_profile_switch_cancels_original_operation_even_when_awaited_work_ignores_cancellation(string phase)
    {
        var data = await SeedAsync();
        var other = await fixture.CreateUserProfileAsync(select: false);
        var observer = new CommitObserver();
        using var application = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(observer)));
        await using var scope = application.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await BindAsync(services, data.Owner);
        var database = services.GetRequiredService<AppDbContext>();
        observer.Target = database;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task PauseAsync()
        {
            entered.TrySetResult();
            // Deliberately ignore the operation token, like a provider/context reader might.
            await resume.Task.WaitAsync(deadline.Token);
        }
        var persistence = new BoundaryPersistence(services.GetRequiredService<IAnalysisPersistence>())
        {
            AfterSnapshot = phase == "snapshot" ? PauseAsync : null
        };
        var provider = new ProbeProvider(database, observer)
        {
            DuringModel = phase == "model" ? PauseAsync : null,
            DuringInference = phase == "inference" ? PauseAsync : null
        };
        var execution = CreateScenario(services, provider, persistence).ExecuteAsync(new(data.InteractionId, null, []), Cancellation);
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            Assert.Null(database.Database.CurrentTransaction);
            await SwitchAsync(application.Services, other);
            Assert.False(Cancellation.IsCancellationRequested);
            Assert.True(services.GetRequiredService<LocalProfileOperation>().Lifetime.IsCancellationRequested);
            Assert.True(persistence.SnapshotToken.IsCancellationRequested);
            if (phase == "model") Assert.True(provider.ModelCancellation.IsCancellationRequested);
            if (phase == "inference") Assert.True(provider.InferenceCancellation.IsCancellationRequested);
            resume.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        }
        finally { resume.TrySetResult(); }
        Assert.Equal(phase == "inference" ? 1 : 0, provider.Calls);
        Assert.Equal(0, provider.Leases);
        Assert.Null(database.Database.CurrentTransaction);
        await AssertHistoricalOnlyAsync(data);
    }

    [Fact]
    public async Task Direct_commit_winner_returns_success_and_keeps_original_owner_after_later_profile_switch()
    {
        var data = await SeedAsync();
        var other = await fixture.CreateUserProfileAsync(select: false);
        var observer = new CommitObserver();
        using var application = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(observer)));
        await using var scope = application.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await BindAsync(services, data.Owner);
        var database = services.GetRequiredService<AppDbContext>();
        observer.Target = database;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistence = new BoundaryPersistence(services.GetRequiredService<IAnalysisPersistence>())
        {
            AfterCommit = async () =>
            {
                committed.TrySetResult();
                await resume.Task.WaitAsync(deadline.Token);
            }
        };
        var provider = new ProbeProvider(database, observer);
        var execution = CreateScenario(services, provider, persistence).ExecuteAsync(new(data.InteractionId, null, []), Cancellation);
        try
        {
            await committed.Task.WaitAsync(deadline.Token);
            Assert.True(observer.FinalCommitted);
            Assert.Equal(1, provider.DisposedLeases);
            Assert.Null(database.Database.CurrentTransaction);
            await SwitchAsync(application.Services, other);
            Assert.True(services.GetRequiredService<LocalProfileOperation>().Lifetime.IsCancellationRequested);
            resume.TrySetResult();
            var result = await execution;
            await using var verification = fixture.CreateAsyncScope();
            var stored = verification.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(data.Owner, await stored.InteractionAnalyses.Where(analysis => analysis.Id == result.Id)
                .Select(analysis => analysis.Interaction.UserProfileId).SingleAsync(Cancellation));
            Assert.Equal(2, await stored.SuggestedProfileUpdates.CountAsync(suggestion => suggestion.InteractionAnalysisId == result.Id && suggestion.Status == SuggestionStatus.Pending, Cancellation));
            Assert.Equal(2, await stored.InteractionAnalyses.CountAsync(analysis => analysis.InteractionId == data.InteractionId, Cancellation));
            Assert.False(await stored.PersonFacts.AnyAsync(fact => fact.PersonId == data.PersonId, Cancellation));
        }
        finally { resume.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Direct_caller_cancellation_and_execution_invalidation_keep_distinct_failure_mapping(bool invalidateExecution)
    {
        var data = await SeedAsync();
        var observer = new CommitObserver();
        using var application = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(observer)));
        await using var scope = application.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await BindAsync(services, data.Owner);
        var database = services.GetRequiredService<AppDbContext>();
        observer.Target = database;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        using var executionLifetime = new CancellationTokenSource();
        var provider = new ProbeProvider(database, observer)
        {
            LifetimeToken = executionLifetime.Token,
            DuringInference = () =>
            {
                if (invalidateExecution) executionLifetime.Cancel();
                else caller.Cancel();
                return Task.CompletedTask;
            }
        };
        var execution = CreateScenario(services, provider).ExecuteAsync(new(data.InteractionId, null, []), caller.Token);
        if (invalidateExecution)
        {
            var rejected = await Assert.ThrowsAsync<AiProviderException>(() => execution);
            Assert.Equal(AiFailure.ExecutionInvalidated, rejected.Failure);
            Assert.False(provider.InferenceCancellation.IsCancellationRequested);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
            Assert.True(provider.InferenceCancellation.IsCancellationRequested);
        }
        Assert.False(services.GetRequiredService<LocalProfileOperation>().Lifetime.IsCancellationRequested);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(0, provider.Leases);
        Assert.Null(database.Database.CurrentTransaction);
        await AssertHistoricalOnlyAsync(data);
    }

    [Theory]
    [InlineData("snapshot", "lock")]
    [InlineData("inference", "lock")]
    [InlineData("inference", "password")]
    [InlineData("inference", "recovery")]
    [InlineData("inference", "expiry")]
    [InlineData("commit", "lock")]
    public async Task Protected_direct_analysis_obeys_revocation_and_preserves_committed_winner(string phase, string revocation)
    {
        var data = await SeedAsync();
        var clock = new SocialTelemetry.Tests.Features.Profiles.LocalAccessClock();
        var observer = new CommitObserver();
        using var application = fixture.WithServices(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(observer));
        });
        using var client = application.CreateClient();
        const string password = "Synthetic-Protected9!";
        var login = "analysis-" + Guid.NewGuid().ToString("N");
        AccessChange enrolled;
        AccessChange signed;
        await using (var enrollment = application.Services.CreateAsyncScope())
        {
            await BindAsync(enrollment.ServiceProvider, data.Owner);
            var management = enrollment.ServiceProvider.GetRequiredService<ILocalAccessManagement>();
            enrolled = await management.EnableAsync(new(login, password), Cancellation);
        }
        await using (var signing = application.Services.CreateAsyncScope())
            signed = await signing.ServiceProvider.GetRequiredService<ILocalAccessManagement>()
                .SignInAsync(new(login, password, data.Owner, enrolled.Selection.Version, false), Cancellation);
        await using var active = application.Services.CreateAsyncScope();
        var services = active.ServiceProvider;
        services.GetRequiredService<LocalAccessRequest>().SetEvidence(signed.DeviceEvidence!);
        await BindAsync(services, data.Owner);
        var operation = services.GetRequiredService<LocalProfileOperation>();
        var database = services.GetRequiredService<AppDbContext>();
        observer.Target = database;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task PauseAsync() { entered.TrySetResult(); await resume.Task.WaitAsync(deadline.Token); }
        var persistence = new BoundaryPersistence(services.GetRequiredService<IAnalysisPersistence>())
        {
            AfterSnapshot = phase == "snapshot" ? PauseAsync : null,
            AfterCommit = phase == "commit" ? PauseAsync : null
        };
        var provider = new ProbeProvider(database, observer) { DuringInference = phase == "inference" ? PauseAsync : null };
        var execution = CreateScenario(services, provider, persistence).ExecuteAsync(new(data.InteractionId, null, []), Cancellation);
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            Assert.Null(database.Database.CurrentTransaction);
            if (revocation == "expiry")
            {
                await clock.FirstTimer.Task.WaitAsync(deadline.Token);
                var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = operation.Lifetime.Register(() => canceled.TrySetResult());
                clock.Advance(TimeSpan.FromMinutes(30));
                await canceled.Task.WaitAsync(deadline.Token);
            }
            else
            {
                await using var changing = application.Services.CreateAsyncScope();
                changing.ServiceProvider.GetRequiredService<LocalAccessRequest>().SetEvidence(signed.DeviceEvidence!);
                var management = changing.ServiceProvider.GetRequiredService<ILocalAccessManagement>();
                if (revocation == "recovery")
                    await management.RecoverAsync(new(login, enrolled.RecoveryCode!, "Synthetic-Replacement9!"), Cancellation);
                else if (revocation == "password")
                {
                    await BindAsync(changing.ServiceProvider, data.Owner);
                    await management.ChangePasswordAsync(new(password, "Synthetic-Replacement9!"), Cancellation);
                }
                else await management.LockAsync(data.Owner, Cancellation);
            }
            Assert.True(operation.Lifetime.IsCancellationRequested);
            if (phase == "inference") Assert.True(provider.InferenceCancellation.IsCancellationRequested);
            resume.TrySetResult();
            if (phase == "commit")
            {
                var result = await execution;
                await using var check = fixture.CreateAsyncScope();
                var stored = check.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.Equal(2, await stored.SuggestedProfileUpdates.CountAsync(row => row.InteractionAnalysisId == result.Id && row.Status == SuggestionStatus.Pending, Cancellation));
                Assert.False(await stored.PersonFacts.AnyAsync(row => row.PersonId == data.PersonId, Cancellation));
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
                Assert.Equal(phase == "snapshot" ? 0 : 1, provider.Calls);
                Assert.Equal(0, provider.Leases);
                await AssertHistoricalOnlyAsync(data);
            }
        }
        finally { resume.TrySetResult(); }
    }

    private async Task AssertHistoricalOnlyAsync(Seed data)
    {
        await using var verification = fixture.CreateAsyncScope();
        var stored = verification.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await stored.InteractionAnalyses.CountAsync(analysis => analysis.InteractionId == data.InteractionId, Cancellation));
        Assert.Equal("Historical summary", await stored.InteractionAnalyses.Where(analysis => analysis.Id == data.HistoricalId).Select(analysis => analysis.Summary).SingleAsync(Cancellation));
        Assert.False(await stored.SuggestedProfileUpdates.AnyAsync(suggestion => suggestion.InteractionAnalysis.InteractionId == data.InteractionId, Cancellation));
        Assert.False(await stored.PersonFacts.AnyAsync(fact => fact.PersonId == data.PersonId, Cancellation));
        Assert.Equal("Original notes", await stored.People.Where(person => person.Id == data.PersonId).Select(person => person.Notes).SingleAsync(Cancellation));
    }

    private static async Task SwitchAsync(IServiceProvider services, Guid owner)
    {
        await using var switching = services.CreateAsyncScope();
        var selector = switching.ServiceProvider.GetRequiredService<LocalProfileSelectionService>();
        var before = await selector.GetAsync(Cancellation);
        await selector.SelectAsync(owner, before.Version, Cancellation);
    }

    [Fact]
    public async Task Organization_and_metadata_during_inference_preserve_context_fingerprint_and_valid_analysis()
    {
        var data = await SeedAsync();
        var observer = new CommitObserver();
        using var application = fixture.WithServices(services => services.AddDbContext<AppDbContext>(options => options.AddInterceptors(observer)));
        await using var scope = application.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await BindAsync(services, data.Owner);
        var database = services.GetRequiredService<AppDbContext>(); observer.Target = database;
        var before = await services.GetRequiredService<AiContextBuilder>().BuildAsync(data.InteractionId, null, [], Cancellation);
        var provider = new ProbeProvider(database, observer)
        {
            DuringInference = async () =>
            {
                await using var writer = fixture.CreateAsyncScope();
                var writing = writer.ServiceProvider;
                await BindAsync(writing, data.Owner);
                await writing.GetRequiredService<SocialTelemetry.Application.Features.People.SetFavorite.Scenario>()
                    .ExecuteAsync(data.PersonId, true, Cancellation);
                var group = await writing.GetRequiredService<SocialTelemetry.Application.Features.PersonGroups.Create.Scenario>()
                    .ExecuteAsync("Not AI context", Cancellation);
                await writing.GetRequiredService<SocialTelemetry.Application.Features.PersonGroups.AddMember.Scenario>()
                    .ExecuteAsync(group.Id, data.PersonId, Cancellation);
                var people = writing.GetRequiredService<SocialTelemetry.Application.Features.People.IPeoplePersistence>();
                var person = await people.FindPersonAsync(data.Owner, data.PersonId, readOnly: false, Cancellation);
                Assert.NotNull(person);
                person.ArchivedAt = DateTimeOffset.UtcNow;
                await people.SavePersonAsync(person, Cancellation);
                var avatars = writing.GetRequiredService<SocialTelemetry.Application.Features.ProfileAvatars.ProfileAvatarService>();
                var avatar = await avatars.FindOwnerAsync(data.PersonId, Cancellation);
                await avatars.UploadAsync(avatar, [137, 80, 78, 71, 13, 10, 26, 10], "image/png", Cancellation);
                await writing.GetRequiredService<SocialTelemetry.Application.Features.People.AddExternalConnection.Scenario>()
                    .ExecuteAsync(new() { PersonId = data.PersonId, Platform = "Discord", ExternalUserId = Guid.NewGuid().ToString("N") }, Cancellation);
                await writing.GetRequiredService<SocialTelemetry.Application.Features.UserProfile.AddExternalConnection.Scenario>()
                    .ExecuteAsync(new() { Platform = "Discord", ExternalUserId = Guid.NewGuid().ToString("N") }, Cancellation);
                var after = await writing.GetRequiredService<AiContextBuilder>().BuildAsync(data.InteractionId, null, [], Cancellation);
                Assert.Equal(before.InputJson, after.InputJson);
                Assert.Equal(before.Fingerprint, after.Fingerprint);
            }
        };
        var result = await CreateScenario(services, provider).ExecuteAsync(new(data.InteractionId, null, []), Cancellation);
        Assert.Equal("synthetic-provider", result.Provider); Assert.Equal(1, provider.Calls); Assert.Equal(1, provider.Leases);
        Assert.Equal(2, await database.InteractionAnalyses.CountAsync(row => row.InteractionId == data.InteractionId, Cancellation));
        Assert.Equal(2, await database.SuggestedProfileUpdates.CountAsync(row => row.InteractionAnalysis.InteractionId == data.InteractionId, Cancellation));
    }

    private static AppAnalysis.Scenario CreateScenario(IServiceProvider services, IAiClient provider, IAnalysisPersistence? persistence = null) => new(
        persistence ?? services.GetRequiredService<IAnalysisPersistence>(), services.GetRequiredService<AiContextBuilder>(), provider,
        services.GetRequiredService<IOptions<AnalysisOptions>>().Value, services.GetRequiredService<LocalProfileOperation>());

    private static async Task BindAsync(IServiceProvider services, Guid owner)
    {
        var selector = services.GetRequiredService<LocalProfileSelectionService>();
        var selection = await selector.GetAsync(Cancellation);
        var binding = await selector.ResolveAsync(owner, selection.Version, Cancellation);
        await services.GetRequiredService<SocialTelemetry.Application.Features.ProfileAccess.Resolve.Scenario>()
            .ExecuteAsync(binding.UserProfileId, binding.SelectionVersion, Cancellation);
    }

    private async Task<Seed> SeedAsync()
    {
        var owner = await fixture.CreateUserProfileAsync();
        await using var scope = fixture.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var person = new Person { Id = Guid.NewGuid(), UserProfileId = owner, DisplayName = "Synthetic participant", Notes = "Original notes" };
        var interaction = new Interaction { Id = Guid.NewGuid(), UserProfileId = owner, Title = "Synthetic interaction",
            Description = "Synthetic evidence", OccurredAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow,
            Participants = [new InteractionParticipant { PersonId = person.Id }] };
        var historical = new InteractionAnalysis { Id = Guid.NewGuid(), InteractionId = interaction.Id, Summary = "Historical summary",
            Provider = "legacy", Model = "legacy", SchemaVersion = "legacy", CreatedAt = DateTimeOffset.UtcNow };
        database.AddRange(person, interaction, historical);
        await database.SaveChangesAsync(Cancellation);
        return new(owner, person.Id, interaction.Id, historical.Id);
    }

    private sealed record Seed(Guid Owner, Guid PersonId, Guid InteractionId, Guid HistoricalId);
    private sealed class SyntheticCommitFailure : Exception;

    private sealed class BoundaryPersistence(IAnalysisPersistence inner) : IAnalysisPersistence
    {
        public Func<Task>? AfterBuild { get; init; }
        public Func<Task>? AfterSnapshot { get; init; }
        public Func<Task>? AfterCommit { get; init; }
        public CancellationToken SnapshotToken { get; private set; }

        public async Task<BuiltAnalysisContext> SnapshotAsync(Func<CancellationToken, Task<BuiltAnalysisContext>> build, CancellationToken cancellationToken)
        {
            SnapshotToken = cancellationToken;
            var result = await inner.SnapshotAsync(async token =>
            {
                var built = await build(token);
                if (AfterBuild is not null) await AfterBuild();
                return built;
            }, cancellationToken);
            if (AfterSnapshot is not null) await AfterSnapshot();
            return result;
        }

        public async Task<InteractionAnalysis> CommitAsync(Guid owner, Func<CancellationToken, Task> verifyContext,
            Func<CancellationToken, Task<IAiExecutionLease>> acquireExecutionLease, Func<AnalysisMutation> create, CancellationToken cancellationToken)
        {
            var result = await inner.CommitAsync(owner, verifyContext, acquireExecutionLease, create, cancellationToken);
            if (AfterCommit is not null) await AfterCommit();
            return result;
        }
    }

    private sealed class CommitObserver : DbTransactionInterceptor
    {
        public AppDbContext? Target { get; set; }
        public bool FailCommit { get; init; }
        public bool SnapshotCommitted { get; private set; }
        public bool LeaseActive { get; set; }
        public bool LeaseValidated { get; set; }
        public bool FinalCommitted { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context == Target && LeaseActive)
            {
                Assert.True(LeaseValidated);
                if (FailCommit) throw new SyntheticCommitFailure();
            }
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Context == Target)
            {
                if (LeaseActive) FinalCommitted = true;
                else SnapshotCommitted = true;
            }
            return Task.CompletedTask;
        }
    }

    private sealed class ProbeProvider(AppDbContext database, CommitObserver observer) : IAiClient
    {
        public int Calls { get; private set; }
        public int Leases { get; private set; }
        public int DisposedLeases { get; private set; }
        public bool DisposedAfterCommit { get; private set; }
        public bool ValidatedAfterSqlSave { get; private set; }
        public bool FailLease { get; init; }
        public Func<Task>? DuringModel { get; init; }
        public Func<Task>? DuringInference { get; init; }
        public Func<Task>? DuringLease { get; init; }
        public CancellationToken ModelCancellation { get; private set; }
        public CancellationToken InferenceCancellation { get; private set; }
        public CancellationToken LifetimeToken { get; init; }
        private Guid interactionId;

        public async Task<AiSelectedModel> GetSelectedModelAsync(CancellationToken cancellationToken)
        {
            ModelCancellation = cancellationToken;
            if (DuringModel is not null) await DuringModel();
            return new AiSelectedModel("synthetic-provider", "synthetic-model", [AiCapability.Text, AiCapability.StructuredOutput]);
        }

        public async Task<AiTextResponse> GenerateTextAsync(AiTextRequest request, CancellationToken cancellationToken)
        {
            Assert.True(observer.SnapshotCommitted);
            Assert.Null(database.Database.CurrentTransaction);
            Assert.False(observer.LeaseActive);
            InferenceCancellation = cancellationToken;
            Calls++;
            var context = JsonSerializer.Deserialize<InteractionAnalysisContext>(request.Input, AiContextBuilder.JsonOptions)
                ?? throw new InvalidOperationException();
            interactionId = context.CurrentInteraction.Id;
            if (DuringInference is not null) await DuringInference();
            var person = Assert.Single(context.Participants).Id;
            var result = new InteractionAnalysisResult("Synthetic interpretation")
            {
                SuggestedProfileUpdates = [new ProposedUpdate(person, "Notes", "Proposed notes"), new ProposedUpdate(person, "Description", "Proposed description")]
            };
            return new(JsonSerializer.Serialize(result, AiContextBuilder.JsonOptions), "synthetic-provider", "synthetic-model", null)
            {
                LifetimeCancellationToken = LifetimeToken
            };
        }

        public Task ValidateExecutionAsync(AiTextResponse result, CancellationToken cancellationToken)
        {
            Assert.Null(database.Database.CurrentTransaction);
            return Task.CompletedTask;
        }

        public async Task<IAiExecutionLease> AcquireExecutionLeaseAsync(AiTextResponse result, CancellationToken cancellationToken)
        {
            Assert.NotNull(database.Database.CurrentTransaction);
            if (DuringLease is not null) await DuringLease();
            Leases++;
            observer.LeaseActive = true;
            return new Lease(this);
        }

        private sealed class Lease(ProbeProvider provider) : IAiExecutionLease
        {
            public async Task ValidateAsync(CancellationToken cancellationToken)
            {
                Assert.NotNull(provider.Database.Database.CurrentTransaction);
                var stored = provider.Database;
                Assert.True(await stored.InteractionAnalyses.AnyAsync(analysis => analysis.InteractionId == provider.interactionId && analysis.ResultJson != null, cancellationToken));
                Assert.Equal(2, await stored.SuggestedProfileUpdates.CountAsync(suggestion => suggestion.InteractionAnalysis.InteractionId == provider.interactionId && suggestion.Status == SuggestionStatus.Pending, cancellationToken));
                provider.ValidatedAfterSqlSave = true;
                provider.Observer.LeaseValidated = true;
                if (provider.FailLease) throw new AiProviderException(AiFailure.ExecutionInvalidated);
            }

            public void Dispose()
            {
                provider.DisposedLeases++;
                provider.DisposedAfterCommit = provider.Observer.FinalCommitted;
                provider.Observer.LeaseActive = false;
            }
        }

        private AppDbContext Database => database;
        private CommitObserver Observer => observer;
    }
}

public sealed class AnalysisApplicationTests(PeopleApiFixture fixture) : AnalysisApplicationTestsContract<PeopleApiFixture>(fixture);
public sealed class SqliteAnalysisApplicationTests(SqliteApiFixture fixture) : AnalysisApplicationTestsContract<SqliteApiFixture>(fixture);
