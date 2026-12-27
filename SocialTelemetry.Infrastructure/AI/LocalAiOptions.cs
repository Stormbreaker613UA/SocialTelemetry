using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using SocialTelemetry.Application.Contracts.AI.Models;

namespace SocialTelemetry.Infrastructure.AI;

public enum LocalCatalogMode { Discovery, Configured }

public sealed class LocalModelCompatibility
{
    public string ModelId { get; set; } = "";
    public AiCapabilitySupport Text { get; set; }
    public AiCapabilitySupport Vision { get; set; }
    public AiCapabilitySupport StructuredOutput { get; set; }
    public int? ContextWindowTokens { get; set; }
    public bool IsValid() => LocalAiOptions.IsModelId(ModelId) && Enum.IsDefined(Text) &&
        Enum.IsDefined(Vision) && Enum.IsDefined(StructuredOutput) && ContextWindowTokens is null or > 0;
}

public sealed class LocalAiOptions
{
    public bool Enabled { get; set; }
    public string? BaseUri { get; set; }
    public LocalCatalogMode CatalogMode { get; set; }
    public List<string> ConfiguredModels { get; set; } = [];
    public List<LocalModelCompatibility> CompatibilityProfiles { get; set; } = [];
    [Range(1024, 8 * 1024 * 1024)] public int ResponseBytes { get; set; } = 2 * 1024 * 1024;
    [Range(1024, 64 * 1024 * 1024)] public int RequestBytes { get; set; } = 24 * 1024 * 1024;
    [Range(1, 10000)] public int CatalogCount { get; set; } = 1000;
    [Range(2, 128)] public int JsonDepth { get; set; } = 64;
    [Range(typeof(TimeSpan), "00:00:00.001", "00:10:00")]
    public TimeSpan CatalogTimeout { get; set; } = TimeSpan.FromSeconds(30);
    [Range(typeof(TimeSpan), "00:00:00.001", "01:00:00")]
    public TimeSpan InferenceTimeout { get; set; } = TimeSpan.FromMinutes(2);
    [Range(typeof(TimeSpan), "00:00:01", "01:00:00")]
    public TimeSpan PooledConnectionLifetime { get; set; } = TimeSpan.FromMinutes(5);

    public static bool IsModelId(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 200 &&
        !value.Any(char.IsControl);

    public bool IsValid() => Enum.IsDefined(CatalogMode) &&
        (!Enabled || IsLoopbackEndpoint(BaseUri)) &&
        ConfiguredModels is not null && ConfiguredModels.Count <= CatalogCount && ConfiguredModels.All(IsModelId) &&
        ConfiguredModels.Distinct(StringComparer.Ordinal).Count() == ConfiguredModels.Count &&
        (!Enabled || CatalogMode != LocalCatalogMode.Configured || ConfiguredModels.Count > 0) &&
        CompatibilityProfiles is not null && CompatibilityProfiles.All(profile => profile is not null && profile.IsValid()) &&
        CompatibilityProfiles.Select(profile => profile.ModelId).Distinct(StringComparer.Ordinal).Count() == CompatibilityProfiles.Count;

    public static bool IsLoopbackEndpoint(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) &&
        IPAddress.IsLoopback(address) && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    internal static void Bind(LocalAiOptions options, IConfiguration configuration)
    {
        try
        {
            configuration.GetSection("LocalAi").Bind(options, binder => binder.ErrorOnUnknownConfiguration = true);
            // Never inherit assertions by array position when an overlay changes a model ID.
            var profiles = new Dictionary<string, LocalModelCompatibility>(StringComparer.Ordinal);
            if (configuration is not IConfigurationRoot root) throw Invalid();
            foreach (var provider in Layers(root))
            {
                const string prefix = "LocalAi:CompatibilityProfiles";
                if (provider.TryGet(prefix, out var scalar) && !string.IsNullOrEmpty(scalar)) throw Invalid();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var index in provider.GetChildKeys([], prefix).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out _)) throw Invalid();
                    var path = prefix + ":" + index;
                    if (provider.TryGet(path, out var entry) && entry is not null) throw Invalid();
                    string[] fields = ["ModelId", "Text", "Vision", "StructuredOutput", "ContextWindowTokens"];
                    foreach (var field in provider.GetChildKeys([], path).Distinct(StringComparer.OrdinalIgnoreCase))
                        if (!fields.Contains(field, StringComparer.OrdinalIgnoreCase) || provider.GetChildKeys([], path + ":" + field).Any()) throw Invalid();
                    if (!provider.TryGet(path + ":ModelId", out var id) || !IsModelId(id) || !ids.Add(id!)) throw Invalid();
                    profiles.TryGetValue(id!, out var before);
                    var profile = new LocalModelCompatibility
                    {
                        ModelId = id!,
                        Text = Support(provider, path, "Text", before?.Text),
                        Vision = Support(provider, path, "Vision", before?.Vision),
                        StructuredOutput = Support(provider, path, "StructuredOutput", before?.StructuredOutput),
                        ContextWindowTokens = ReadContextWindow(provider, path, before?.ContextWindowTokens)
                    };
                    if (!profile.IsValid()) throw Invalid();
                    profiles[id!] = profile;
                }
            }
            options.CompatibilityProfiles = profiles.Values.ToList();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            throw Invalid();
        }
    }

    private static IEnumerable<IConfigurationProvider> Layers(IConfigurationRoot root)
    {
        foreach (var provider in root.Providers)
        {
            if (provider is not ChainedConfigurationProvider chained) yield return provider;
            else if (chained.Configuration is IConfigurationRoot source)
            {
                foreach (var layer in Layers(source)) yield return layer;
            }
            else throw Invalid();
        }
    }

    private static AiCapabilitySupport Support(IConfigurationProvider provider, string path, string field, AiCapabilitySupport? previous)
    {
        if (!provider.TryGet(path + ":" + field, out var value)) return previous ?? AiCapabilitySupport.Unknown;
        if (!Enum.TryParse<AiCapabilitySupport>(value, true, out var support) || !Enum.IsDefined(support)) throw Invalid();
        return support;
    }

    private static int? ReadContextWindow(IConfigurationProvider provider, string path, int? previous)
    {
        if (!provider.TryGet(path + ":ContextWindowTokens", out var value)) return previous;
        if (value is null) return null;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var tokens) || tokens <= 0)
            throw Invalid();
        return tokens;
    }

    private static OptionsValidationException Invalid() => new(Options.DefaultName, typeof(LocalAiOptions),
        ["Local AI configuration is invalid. Use a literal loopback endpoint and explicit exact model IDs with valid capability fields. ContextWindowTokens must be a positive integer when specified."]);
}
