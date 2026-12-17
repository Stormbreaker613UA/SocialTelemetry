using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.AI.Models;
using SocialTelemetry.Application.Features.AiConnection;

namespace SocialTelemetry.Infrastructure.AI;

public sealed class LocalAiClient(ProfileAiAccess access, LocalAiConfiguration configuration, LocalAiHttpClient transport) : IAiClient
{
    public async Task<AiSelectedModel> GetSelectedModelAsync(CancellationToken cancellationToken)
    {
        configuration.RequireEnabled();
        var captured = await access.CaptureAsync(cancellationToken);
        if (captured.Provider != LocalAiConfiguration.ProviderId) throw Invalidated();
        return new(captured.Provider, captured.Model, configuration.Resolve(captured.Model))
            { Binding = captured.Binding with { ConfigurationRevision = configuration.Revision } };
    }

    public async Task<AiTextResponse> GenerateTextAsync(AiTextRequest request, CancellationToken cancellationToken)
    {
        var selected = await GetSelectedModelAsync(cancellationToken);
        if (request.SelectedModel is { } expected &&
            (expected.Binding != selected.Binding || expected.ProviderId != selected.ProviderId || expected.ModelId != selected.ModelId)) throw Invalidated();
        var support = configuration.Resolve(selected.ModelId);
        if (!support.Supports(AiCapability.Text) || request.Images.Count > 0 && !support.Supports(AiCapability.Vision) ||
            request.StructuredOutput is not null && !support.Supports(AiCapability.StructuredOutput))
            throw new AiProviderException(AiFailure.CapabilityMissing);
        var captured = await access.CaptureAsync(cancellationToken);
        if (captured.Binding != selected.Binding! with { ConfigurationRevision = null }) throw Invalidated();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, captured.Lifetime);
        try
        {
            var models = await transport.ModelsAsync(lifetime.Token);
            if (!models.Contains(selected.ModelId, StringComparer.Ordinal)) throw new AiProviderException(AiFailure.ModelUnavailable);
            lifetime.Token.ThrowIfCancellationRequested();
            var generated = await transport.GenerateAsync(selected.ModelId, request, lifetime.Token);
            var result = new AiTextResponse(generated.Text, selected.ProviderId, selected.ModelId, generated.ReturnedModel)
            {
                Binding = selected.Binding, ExecutionId = Guid.NewGuid(), LifetimeCancellationToken = captured.Lifetime
            };
            await ValidateExecutionAsync(result, cancellationToken);
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && captured.Lifetime.IsCancellationRequested)
        { throw Invalidated(); }
    }

    public async Task ValidateExecutionAsync(AiTextResponse result, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var binding = result.Binding ?? throw Invalidated();
        if (result.ProviderId != LocalAiConfiguration.ProviderId || binding.ProviderId != result.ProviderId ||
            binding.ModelId != result.RequestedModel || binding.ConnectionId is not null ||
            binding.ConfigurationRevision != configuration.Revision || result.LifetimeCancellationToken.IsCancellationRequested) throw Invalidated();
        configuration.RequireEnabled();
        await access.ValidateAsync(binding, cancellationToken);
    }

    public async Task<IAiExecutionLease> AcquireExecutionLeaseAsync(AiTextResponse result, CancellationToken cancellationToken)
    {
        await access.ProtectAsync(result.Binding ?? throw Invalidated(), cancellationToken);
        await ValidateExecutionAsync(result, cancellationToken);
        // The caller retains the SQL selector/profile protection through commit. No local
        // credential exists, so there is no synthetic OAuth/file lease to acquire.
        return new Lease(this, result);
    }

    private sealed class Lease(LocalAiClient client, AiTextResponse result) : IAiExecutionLease
    {
        private bool disposed;
        public Task ValidateAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return client.ValidateExecutionAsync(result, cancellationToken);
        }
        public void Dispose() => disposed = true;
    }
    private static AiProviderException Invalidated() => new(AiFailure.ExecutionInvalidated);
}
