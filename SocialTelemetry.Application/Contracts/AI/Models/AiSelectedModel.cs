namespace SocialTelemetry.Application.Contracts.AI.Models;

public enum AiCapability
{
    Text,
    Vision,
    StructuredOutput
}

public sealed record AiSelectedModel(string ProviderId, string ModelId, AiModelCapabilities CapabilitySupport)
{
    public AiSelectedModel(string providerId, string modelId, IReadOnlyList<AiCapability> capabilities)
        : this(providerId, modelId, AiModelCapabilities.FromSupported(capabilities))
    {
    }

    public IReadOnlyList<AiCapability> Capabilities => CapabilitySupport.SupportedCapabilities;
    // Effective runtime window for this selection, not the advertised model capacity.
    public int? ContextWindowTokens { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public AiExecutionBinding? Binding { get; init; }
    public bool Supports(AiCapability capability) => CapabilitySupport.Supports(capability);
}

public sealed record AiExecutionBinding(Guid UserProfileId, Guid? ConnectionId, Guid SelectionGeneration)
{
    public string ProviderId { get; init; } = string.Empty;
    public string? ModelId { get; init; }
    public string? ConfigurationRevision { get; init; }
}
