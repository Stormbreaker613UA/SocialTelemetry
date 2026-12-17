using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.AI.Models;

namespace SocialTelemetry.Infrastructure.AI;

public sealed class SelectedAiClient(ProfileAiAccess access, ChatGptPlanAiClient chatGpt, LocalAiClient local) : IAiClient
{
    public async Task<AiSelectedModel> GetSelectedModelAsync(CancellationToken cancellationToken)
    {
        var captured = await access.CaptureAsync(cancellationToken);
        return await Adapter(captured.Provider).GetSelectedModelAsync(cancellationToken);
    }
    public async Task<AiTextResponse> GenerateTextAsync(AiTextRequest request, CancellationToken cancellationToken)
    {
        var selected = request.SelectedModel ?? await GetSelectedModelAsync(cancellationToken);
        return await Adapter(selected.ProviderId).GenerateTextAsync(request with { SelectedModel = selected }, cancellationToken);
    }
    public Task ValidateExecutionAsync(AiTextResponse result, CancellationToken cancellationToken) =>
        Adapter(result.ProviderId).ValidateExecutionAsync(result, cancellationToken);
    public Task<IAiExecutionLease> AcquireExecutionLeaseAsync(AiTextResponse result, CancellationToken cancellationToken) =>
        Adapter(result.ProviderId).AcquireExecutionLeaseAsync(result, cancellationToken);

    private IAiClient Adapter(string provider) => provider switch
    {
        "chatgpt-plan" => chatGpt,
        LocalAiConfiguration.ProviderId => local,
        _ => throw new AiProviderException(AiFailure.NotConnected)
    };
}
