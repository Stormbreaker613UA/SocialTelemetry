using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.Profiles;
using SocialTelemetry.Application.Features.AiConnection;
using SocialTelemetry.Application.Features.AiSelection;
using SelectModel = SocialTelemetry.Application.Features.AiConnection.SelectModel.Scenario;

namespace SocialTelemetry.Infrastructure.AI;

public sealed class ProfileAiSelectionManagement(ProfileAiAccess access, LocalProfileOperation operation,
    LocalAiConfiguration local, LocalAiHttpClient localTransport, ChatGptConnection chatGpt) : IProfileAiSelection
{
    private const string ChatGptId = "chatgpt-plan";

    public async Task<IReadOnlyList<ProviderChoice>> ProvidersAsync(CancellationToken cancellationToken)
    {
        using var admission = await operation.EnterAsync(cancellationToken);
        return [new(ChatGptId, "ChatGPT", true, true), new(LocalAiConfiguration.ProviderId, "Local AI", local.Enabled, false)];
    }

    public async Task<SelectionState> ReadAsync(CancellationToken cancellationToken) => Map(await access.ReadAsync(cancellationToken));

    public async Task<LocalModelCatalog> LocalModelsAsync(CancellationToken cancellationToken)
    {
        var before = await access.ReadAsync(cancellationToken);
        using var admission = await operation.EnterAsync(cancellationToken);
        var models = await localTransport.ModelsAsync(admission.CancellationToken);
        var selected = before?.ProviderId == LocalAiConfiguration.ProviderId ? before.ModelId : null;
        return new(new ModelCatalog(models.Select(id => new ModelIdentity(id, id)
            { CapabilitySupport = local.Resolve(id) }).ToArray(), selected, models.Contains(selected, StringComparer.Ordinal)),
            local.CatalogMode.ToString());
    }

    public async Task<SelectionState> SelectAsync(SelectionInput input, CancellationToken cancellationToken)
    {
        var owner = operation.RequireOwner();
        using var admission = await operation.EnterAsync(cancellationToken, userMutation: true);
        cancellationToken = admission.CancellationToken;
        SelectModel.ValidateInput(input.ModelId);
        var before = await access.ReadAsync(cancellationToken);
        IReadOnlyList<string> models;
        if (input.ProviderId == LocalAiConfiguration.ProviderId)
        {
            if (input.ConnectionId is not null) throw new AiProviderException(AiFailure.NotConnected);
            models = await localTransport.ModelsAsync(cancellationToken);
        }
        else if (input.ProviderId == ChatGptId && input.ConnectionId is { } connectionId)
        {
            // This reads only an already exclusively owned credential; adoption remains explicit.
            var catalog = await chatGpt.GetOwnedModelsAsync(owner, connectionId, null, cancellationToken);
            models = catalog.Models.Select(model => model.Id).ToArray();
        }
        else throw new AiProviderException(AiFailure.NotConnected);
        SelectModel.ShouldChange(input.ModelId, null, models);
        if (before is { Enabled: true } && before.ProviderId == input.ProviderId &&
            before.ConnectionId == input.ConnectionId && before.ModelId == input.ModelId) return Map(before);
        return Map(await access.SelectAsync(before?.Generation ?? Guid.Empty, input.ProviderId, input.ConnectionId,
            input.ModelId, cancellationToken));
    }

    public async Task DisableAsync(CancellationToken cancellationToken)
    {
        var before = await access.ReadAsync(cancellationToken);
        await access.DisableAsync(before?.Generation ?? Guid.Empty, cancellationToken);
    }

    private static SelectionState Map(ProfileAiSelection? selection) => new(selection?.ProviderId,
        selection?.ConnectionId, selection?.ModelId, selection?.Enabled == true);
}
