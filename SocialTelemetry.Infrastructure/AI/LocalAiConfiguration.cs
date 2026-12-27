using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.AI.Models;

namespace SocialTelemetry.Infrastructure.AI;

// A startup snapshot, not a hot-reload or persistent settings system.
public sealed class LocalAiConfiguration
{
    public const string ProviderId = "local-openai-compatible";
    private readonly IReadOnlyDictionary<string, AiModelCapabilities> capabilities;
    private readonly IReadOnlyDictionary<string, int?> contextWindows;
    public bool Enabled { get; }
    public Uri? BaseUri { get; }
    public LocalCatalogMode CatalogMode { get; }
    public IReadOnlyList<string> ConfiguredModels { get; }
    public string Revision { get; }
    public int ResponseBytes { get; }
    public int RequestBytes { get; }
    public int CatalogCount { get; }
    public int JsonDepth { get; }
    public TimeSpan CatalogTimeout { get; }
    public TimeSpan InferenceTimeout { get; }

    public LocalAiConfiguration(IOptions<LocalAiOptions> source)
    {
        var options = source.Value;
        if (!options.IsValid()) throw new OptionsValidationException(Options.DefaultName, typeof(LocalAiOptions), ["Local AI configuration is invalid."]);
        Enabled = options.Enabled;
        BaseUri = Enabled ? new Uri(options.BaseUri!.TrimEnd('/') + "/") : null;
        CatalogMode = options.CatalogMode;
        ConfiguredModels = Array.AsReadOnly(options.ConfiguredModels.ToArray());
        capabilities = options.CompatibilityProfiles.ToDictionary(profile => profile.ModelId,
            profile => new AiModelCapabilities(profile.Text, profile.Vision, profile.StructuredOutput), StringComparer.Ordinal);
        contextWindows = options.CompatibilityProfiles.Where(profile => profile.ContextWindowTokens.HasValue)
            .ToDictionary(profile => profile.ModelId, profile => profile.ContextWindowTokens, StringComparer.Ordinal);
        Revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { Enabled, Endpoint = BaseUri?.AbsoluteUri, CatalogMode, ConfiguredModels, Capabilities = capabilities })));
        // Keep the original revision for configurations without an explicit working window.
        if (contextWindows.Count > 0)
            Revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                { Revision, ContextWindows = contextWindows })));
        ResponseBytes = options.ResponseBytes;
        RequestBytes = options.RequestBytes;
        CatalogCount = options.CatalogCount;
        JsonDepth = options.JsonDepth;
        CatalogTimeout = options.CatalogTimeout;
        InferenceTimeout = options.InferenceTimeout;
    }

    public void RequireEnabled()
    {
        if (!Enabled) throw new AiProviderException(AiFailure.NotConnected);
    }

    public AiModelCapabilities Resolve(string model) => capabilities.TryGetValue(model, out var support) ? support : new();

    internal AiSelectedModel ResolveSelectedModel(string model, AiExecutionBinding binding) =>
        new(ProviderId, model, Resolve(model))
        {
            ContextWindowTokens = contextWindows.GetValueOrDefault(model),
            Binding = binding with { ConfigurationRevision = Revision }
        };
}
