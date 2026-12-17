using SocialTelemetry.Application.Features.AiConnection;

namespace SocialTelemetry.Application.Features.AiSelection;

public sealed record ProviderChoice(string Id, string DisplayName, bool Configured, bool RequiresConnection);
public sealed record SelectionState(string? ProviderId, Guid? ConnectionId, string? ModelId, bool Enabled);
public sealed record SelectionInput(string ProviderId, string ModelId, Guid? ConnectionId = null);
public sealed record LocalModelCatalog(ModelCatalog Catalog, string Source);

public interface IProfileAiSelection
{
    Task<IReadOnlyList<ProviderChoice>> ProvidersAsync(CancellationToken cancellationToken);
    Task<SelectionState> ReadAsync(CancellationToken cancellationToken);
    Task<LocalModelCatalog> LocalModelsAsync(CancellationToken cancellationToken);
    Task<SelectionState> SelectAsync(SelectionInput input, CancellationToken cancellationToken);
    Task DisableAsync(CancellationToken cancellationToken);
}
