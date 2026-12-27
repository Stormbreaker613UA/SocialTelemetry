using System.Net;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Infrastructure.AI;
using SocialTelemetry.Application.Observability;

namespace SocialTelemetry.Tests.Infrastructure.AI;

public sealed class LocalAiProtocolTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("length", "length")]
    [InlineData("PRIVATE_FINISH", "other")]
    public async Task Incomplete_completion_logs_only_fixed_category_and_counts(string finish, string category)
    {
        var logger = new DiagnosticLogger();
        using var handler = new Handler((_, _) => Task.FromResult(Json(JsonSerializer.Serialize(new
        {
            model = "PRIVATE_MODEL_PATH", usage = new { prompt_tokens = 17, completion_tokens = 4096, total_tokens = 4113 },
            choices = new[] { new { finish_reason = finish, message = new { role = "assistant", content = "PRIVATE_CONTENT" } } }
        }))));
        var error = await Assert.ThrowsAsync<AiProviderException>(() => Client(handler, logger: logger)
            .GenerateAsync("PRIVATE_REQUEST_ID", new("PRIVATE_PROMPT", "PRIVATE_INPUT"), Cancellation));
        Assert.Equal(AiFailure.IncompleteResponse, error.Failure);
        var diagnostic = Assert.Single(logger.Messages);
        Assert.Contains("finish " + category, diagnostic);
        Assert.Contains("completion tokens 4096", diagnostic);
        Assert.DoesNotContain("PRIVATE", diagnostic);
    }

    [Fact]
    public async Task IO_failure_is_distinct_from_model_finish_and_never_logs_exception_content()
    {
        var logger = new DiagnosticLogger();
        using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new BrokenReadStream()) }));
        var error = await Assert.ThrowsAsync<AiProviderException>(() => Client(handler, logger: logger).ModelsAsync(Cancellation));
        Assert.Equal(AiFailure.IncompleteResponse, error.Failure);
        Assert.Contains("transport_io", Assert.Single(logger.Messages));
        Assert.DoesNotContain("PRIVATE", string.Join('\n', logger.Messages));
    }

    [Fact]
    public async Task Caller_cancellation_is_logged_as_cancellation_and_keeps_its_exception()
    {
        var logger = new DiagnosticLogger();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        using var handler = new Handler((_, token) =>
        {
            cancellation.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(handler, logger: logger).ModelsAsync(cancellation.Token));
        Assert.Contains("caller_cancelled", Assert.Single(logger.Messages));
    }

    [Theory]
    [InlineData("F:\\PRIVATE_MODELS\\model.gguf", false)]
    [InlineData("/home/PRIVATE_MODELS/model.gguf", false)]
    [InlineData("qwen3-vl-instruct-q6-k", true)]
    public void Opaque_catalog_ID_paths_do_not_enter_technical_trace_metadata(string model, bool visible)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SocialTelemetryTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        using var operation = SocialTelemetryTelemetry.StartAi(LocalAiConfiguration.ProviderId, model, false);
        operation.SetExecutionProvenance(LocalAiConfiguration.ProviderId, model);
        var activity = Assert.IsType<Activity>(operation.Activity);
        Assert.Equal(visible ? model : null, activity.GetTagItem("ai.requested_model"));
        Assert.Equal(visible ? model : null, activity.GetTagItem("ai.model"));
        Assert.DoesNotContain(activity.TagObjects, tag => tag.Value?.ToString()?.Contains("PRIVATE_MODELS") == true);
    }

    [Fact]
    public void Configured_catalog_obeys_the_same_count_budget_as_discovery()
    {
        var options = new LocalAiOptions { Enabled = true, BaseUri = "http://127.0.0.1/v1/",
            CatalogMode = LocalCatalogMode.Configured, CatalogCount = 1, ConfiguredModels = ["first", "second"] };
        Assert.False(options.IsValid());
        Assert.Throws<OptionsValidationException>(() => new LocalAiConfiguration(Options.Create(options)));
        options.ConfiguredModels.RemoveAt(1);
        Assert.True(options.IsValid());
    }

    [Theory]
    [InlineData("Vision", "Suppported")]
    [InlineData("Vision", "999")]
    [InlineData("UnverifiedCapability", "Supported")]
    public async Task Actual_host_startup_rejects_bad_overlay_on_shipped_configuration(string field, string value)
    {
        using var host = new HostBuilder().ConfigureAppConfiguration(settings => settings
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LocalAi:CompatibilityProfiles:0:ModelId"] = "private-config-identity",
                ["LocalAi:CompatibilityProfiles:0:" + field] = value
            })).ConfigureServices(services => services.AddOptions<LocalAiOptions>()
                .Configure<IConfiguration>(LocalAiOptions.Bind).Validate(options => options.IsValid()).ValidateOnStart()).Build();
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Cancellation));
        Assert.DoesNotContain("private-config-identity", error.Message);
        Assert.DoesNotContain(value, error.Message);
    }

    [Theory]
    [InlineData("http://localhost:8080/v1")]
    [InlineData("http://192.168.1.5/v1")]
    [InlineData("http://127.0.0.1@external.invalid/v1")]
    [InlineData("http://127.0.0.1/v1?key=secret")]
    [InlineData("http://127.0.0.1/v1#fragment")]
    [InlineData("file:///model.gguf")]
    public void Endpoint_is_literal_loopback_without_credential_or_redirect_target(string uri) =>
        Assert.False(new LocalAiOptions { Enabled = true, BaseUri = uri }.IsValid());

    [Theory]
    [InlineData("http://127.0.0.1:18080/v1")]
    [InlineData("https://[::1]:18080/v1")]
    public void Explicit_local_endpoint_is_supported(string uri) =>
        Assert.True(new LocalAiOptions { Enabled = true, BaseUri = uri }.IsValid());

    [Theory]
    [InlineData("Suppported")]
    [InlineData("999")]
    public void Real_layered_binding_rejects_malformed_enum_instead_of_dropping_a_profile(string invalid)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LocalAi:CompatibilityProfiles:0:ModelId"] = "first",
            ["LocalAi:CompatibilityProfiles:0:Vision"] = invalid
        }).Build();
        var error = Assert.Throws<OptionsValidationException>(() => LocalAiOptions.Bind(new(), configuration));
        Assert.DoesNotContain(invalid, error.Message);
    }

    [Fact]
    public void Partial_overlay_cannot_transfer_assertions_to_another_exact_model()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LocalAi:CompatibilityProfiles:0:ModelId"] = "old",
            ["LocalAi:CompatibilityProfiles:0:Vision"] = "Supported",
            ["LocalAi:CompatibilityProfiles:0:StructuredOutput"] = "Supported"
        }).AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LocalAi:CompatibilityProfiles:0:ModelId"] = "new",
            ["LocalAi:CompatibilityProfiles:0:Text"] = "Supported"
        }).Build();
        var options = new LocalAiOptions();
        LocalAiOptions.Bind(options, configuration);
        var snapshot = new LocalAiConfiguration(Options.Create(options));
        Assert.Equal(AiCapabilitySupport.Supported, snapshot.Resolve("new").Text);
        Assert.Equal(AiCapabilitySupport.Unknown, snapshot.Resolve("new").Vision);
        Assert.Equal(AiCapabilitySupport.Unknown, snapshot.Resolve("NEW").Text);
        Assert.True(snapshot.Resolve("old").Supports(AiCapability.StructuredOutput));
        options.CompatibilityProfiles.Single(profile => profile.ModelId == "new").Text = AiCapabilitySupport.Unsupported;
        Assert.True(snapshot.Resolve("new").Supports(AiCapability.Text));
    }

    [Fact]
    public void Working_window_follows_exact_model_across_reordered_configuration_layers()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LocalAi:CompatibilityProfiles:0:ModelId"] = "model",
            ["LocalAi:CompatibilityProfiles:0:ContextWindowTokens"] = "4096",
            ["LocalAi:CompatibilityProfiles:1:ModelId"] = "second",
            ["LocalAi:CompatibilityProfiles:1:ContextWindowTokens"] = "2048"
        }).AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LocalAi:CompatibilityProfiles:0:ModelId"] = "MODEL",
            ["LocalAi:CompatibilityProfiles:1:ModelId"] = "model",
            ["LocalAi:CompatibilityProfiles:1:Text"] = "Supported",
            ["LocalAi:CompatibilityProfiles:2:ModelId"] = "second",
            ["LocalAi:CompatibilityProfiles:2:ContextWindowTokens"] = "8192"
        }).Build();
        var options = new LocalAiOptions();
        LocalAiOptions.Bind(options, configuration);
        var snapshot = new LocalAiConfiguration(Options.Create(options));
        var binding = new AiExecutionBinding(Guid.NewGuid(), null, Guid.NewGuid())
            { ProviderId = LocalAiConfiguration.ProviderId, ModelId = "model" };

        var selected = snapshot.ResolveSelectedModel("model", binding);
        Assert.True(selected.Supports(AiCapability.Text));
        Assert.Equal(4096, selected.ContextWindowTokens);
        Assert.Equal(binding with { ConfigurationRevision = snapshot.Revision }, selected.Binding);
        Assert.Null(snapshot.ResolveSelectedModel("MODEL", binding with { ModelId = "MODEL" }).ContextWindowTokens);
        Assert.Equal(8192, snapshot.ResolveSelectedModel("second", binding with { ModelId = "second" }).ContextWindowTokens);
    }

    [Fact]
    public void Working_window_is_optional_and_changes_selection_revision_only_in_a_new_snapshot()
    {
        var binding = new AiExecutionBinding(Guid.NewGuid(), null, Guid.NewGuid())
            { ProviderId = LocalAiConfiguration.ProviderId, ModelId = "model" };
        var options = new LocalAiOptions();
        AiSelectedModel Select() => new LocalAiConfiguration(Options.Create(options)).ResolveSelectedModel("model", binding);

        Assert.Null(Select().ContextWindowTokens);
        var profile = new LocalModelCompatibility { ModelId = "model" };
        options.CompatibilityProfiles.Add(profile);
        var unspecified = Select();
        Assert.Null(unspecified.ContextWindowTokens);
        profile.ContextWindowTokens = 4096;
        var snapshot = new LocalAiConfiguration(Options.Create(options));
        var original = snapshot.ResolveSelectedModel("model", binding);
        Assert.NotEqual(unspecified.Binding, original.Binding);
        Assert.Equal(original.Binding, Select().Binding);

        profile.ContextWindowTokens = 8192;
        Assert.Equal(4096, snapshot.ResolveSelectedModel("model", binding).ContextWindowTokens);
        var changed = Select();
        Assert.Equal(8192, changed.ContextWindowTokens);
        Assert.NotEqual(original.Binding, changed.Binding);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    [InlineData("private-value")]
    public void Invalid_working_window_fails_binding_without_disclosing_model_or_value(string invalid)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LocalAi:CompatibilityProfiles:0:ModelId"] = "private-model",
            ["LocalAi:CompatibilityProfiles:0:ContextWindowTokens"] = invalid
        }).Build();
        var error = Assert.Throws<OptionsValidationException>(() => LocalAiOptions.Bind(new(), configuration));
        Assert.Contains("ContextWindowTokens", error.Message);
        Assert.DoesNotContain("private-model", error.Message);
        Assert.DoesNotContain(invalid, error.Message);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("field")]
    [InlineData("blank")]
    public void Invalid_profile_identity_or_shape_fails_closed(string problem)
    {
        var values = new Dictionary<string, string?> { ["LocalAi:CompatibilityProfiles:0:ModelId"] = "model" };
        if (problem == "duplicate") values["LocalAi:CompatibilityProfiles:1:ModelId"] = "model";
        if (problem == "field") values["LocalAi:CompatibilityProfiles:0:UnverifiedCapability"] = "Supported";
        if (problem == "blank") values["LocalAi:CompatibilityProfiles:0:ModelId"] = " ";
        Assert.Throws<OptionsValidationException>(() => LocalAiOptions.Bind(new(),
            new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
    }

    [Fact]
    public async Task Protocol_preserves_catalog_order_exact_model_image_bytes_and_schema()
    {
        string? payload = null;
        using var handler = new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get) return Json("""{"data":[{"id":"new-model"},{"id":"model"}]}""");
            payload = await request.Content!.ReadAsStringAsync(token);
            return Json("""{"model":"returned","choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"{\"value\":1}"}}]}""");
        });
        var client = Client(handler);
        Assert.Equal(new[] { "new-model", "model" }, await client.ModelsAsync(Cancellation));
        var evidence = Guid.NewGuid();
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        var result = await client.GenerateAsync("new-model", new("PRIVATE instructions", "PRIVATE input")
        {
            Images = [new(evidence, "image/png", new byte[] { 1, 2, 3 })],
            StructuredOutput = new("original-schema", schema)
        }, Cancellation);
        Assert.Equal("returned", result.ReturnedModel);
        Assert.Null(result.InputTokens);
        Assert.Null(result.OutputTokens);
        using var body = JsonDocument.Parse(Assert.IsType<string>(payload));
        Assert.Equal("new-model", body.RootElement.GetProperty("model").GetString());
        Assert.False(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(schema.GetRawText(), body.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema").GetRawText());
        var parts = body.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Contains(evidence.ToString(), parts[1].GetProperty("text").GetString());
        Assert.Equal("data:image/png;base64,AQID", parts[2].GetProperty("image_url").GetProperty("url").GetString());
        Assert.False(body.RootElement.TryGetProperty("reasoning_effort", out _));
    }

    [Theory]
    [InlineData("{\"choices\":[]}", AiFailure.MalformedResponse)]
    [InlineData("{\"choices\":[{\"finish_reason\":\"length\"}]}", AiFailure.IncompleteResponse)]
    [InlineData("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"partial\",\"refusal\":\"no\"}}]}", AiFailure.ProviderRejected)]
    [InlineData("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"partial\",\"tool_calls\":[{}]}}]}", AiFailure.MalformedResponse)]
    [InlineData("PRIVATE invalid body", AiFailure.MalformedResponse)]
    public async Task Invalid_or_incomplete_output_never_becomes_success(string body, AiFailure expected)
    {
        using var handler = new Handler((_, _) => Task.FromResult(Json(body)));
        var error = await Assert.ThrowsAsync<AiProviderException>(() => Client(handler).GenerateAsync("model", new("instructions", "input"), Cancellation));
        Assert.Equal(expected, error.Failure);
        Assert.DoesNotContain("PRIVATE", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Body_limit_applies_to_chunked_success_and_error_before_materialization(bool error)
    {
        using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(error ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
            { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 2048)))) }));
        var failure = await Assert.ThrowsAsync<AiProviderException>(() => Client(handler, 1024).ModelsAsync(Cancellation));
        Assert.Equal(AiFailure.MalformedResponse, failure.Failure);
    }

    [Fact]
    public async Task Configured_catalog_is_explicit_not_a_fallback_after_failed_discovery()
    {
        using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var failure = await Assert.ThrowsAsync<AiProviderException>(() => Client(handler).ModelsAsync(Cancellation));
        Assert.Equal(AiFailure.ProviderUnavailable, failure.Failure);
        var configuration = new LocalAiConfiguration(Options.Create(new LocalAiOptions
            { Enabled = true, BaseUri = "http://127.0.0.1/v1", CatalogMode = LocalCatalogMode.Configured, ConfiguredModels = ["my-model"] }));
        Assert.Equal("my-model", Assert.Single(await new LocalAiHttpClient(new HttpClient(handler), configuration).ModelsAsync(Cancellation)));
    }

    [Theory]
    [InlineData("""{"prompt_tokens":17,"completion_tokens":8,"total_tokens":25}""", 17, 8)]
    [InlineData("""{"prompt_tokens":0,"total_tokens":12}""", 0, null)]
    [InlineData("""{"completion_tokens":0}""", null, 0)]
    [InlineData("""{"prompt_tokens":-1,"completion_tokens":3}""", null, 3)]
    [InlineData("""{"prompt_tokens":1.5,"completion_tokens":2147483648}""", null, null)]
    [InlineData("""{"prompt_tokens":"17","completion_tokens":null}""", null, null)]
    [InlineData("[]", null, null)]
    public async Task Completion_preserves_only_reported_valid_token_counts(string usage, int? input, int? output)
    {
        using var handler = new Handler((_, _) => Task.FromResult(Json($$$"""
            {"model":"returned","usage":{{{usage}}},
             "choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"answer"}}]}
            """)));
        AiTextResponse result = await Client(handler).GenerateAsync("requested", new("instructions", "input"), Cancellation);

        Assert.Equal("answer", result.Text);
        Assert.Equal(LocalAiConfiguration.ProviderId, result.ProviderId);
        Assert.Equal("requested", result.RequestedModel);
        Assert.Equal("returned", result.Model);
        Assert.Equal(input, result.InputTokens);
        Assert.Equal(output, result.OutputTokens);
    }

    private static LocalAiHttpClient Client(HttpMessageHandler handler, int bytes = 2097152,
        ILogger<LocalAiHttpClient>? logger = null) => new(new HttpClient(handler),
        new LocalAiConfiguration(Options.Create(new LocalAiOptions { Enabled = true, BaseUri = "http://127.0.0.1/v1", ResponseBytes = bytes })), logger);
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
    private sealed class BrokenReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("PRIVATE_TRANSPORT_DETAIL"));
    }
    private sealed class DiagnosticLogger : ILogger<LocalAiHttpClient>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
