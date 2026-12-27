using System.Net;
using System.Text;
using System.Text.Json;
using SocialTelemetry.Application.Contracts.AI;
using SocialTelemetry.Application.Contracts.AI.Models;

namespace SocialTelemetry.Infrastructure.AI;

public sealed class LocalAiHttpClient(HttpClient httpClient, LocalAiConfiguration configuration,
    ILogger<LocalAiHttpClient>? logger = null)
{
    public async Task<IReadOnlyList<string>> ModelsAsync(CancellationToken cancellationToken)
    {
        configuration.RequireEnabled();
        if (configuration.CatalogMode == LocalCatalogMode.Configured) return configuration.ConfiguredModels;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(configuration.BaseUri!, "models"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(configuration.CatalogTimeout);
        var body = await SendAsync(request, timeout.Token, cancellationToken);
        if (!body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array ||
            data.GetArrayLength() > configuration.CatalogCount) throw Malformed();
        var models = new List<string>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            var id = String(item, "id");
            if (!LocalAiOptions.IsModelId(id) || !ids.Add(id!)) throw Malformed();
            models.Add(id!);
        }
        return models;
    }

    public async Task<AiTextResponse> GenerateAsync(string model, AiTextRequest input,
        CancellationToken cancellationToken)
    {
        configuration.RequireEnabled();
        if ((long)input.Instructions.Length + input.Input.Length > configuration.RequestBytes ||
            input.Images.Sum(image => (long)image.Bytes.Length) > configuration.RequestBytes)
            throw new AiProviderException(AiFailure.EvidenceLimitExceeded);
        var parts = new List<object> { new { type = "text", text = input.Input } };
        foreach (var image in input.Images)
        {
            if (image.MimeType is not ("image/png" or "image/jpeg" or "image/webp"))
                throw new AiProviderException(AiFailure.UnsupportedEvidence);
            parts.Add(new { type = "text", text = "Evidence ID: " + image.EvidenceId });
            parts.Add(new { type = "image_url", image_url = new
                { url = "data:" + image.MimeType + ";base64," + Convert.ToBase64String(image.Bytes.Span) } });
        }
        var payload = new Dictionary<string, object>
        {
            ["model"] = model, ["stream"] = false,
            ["messages"] = new object[]
            {
                new { role = "system", content = input.Instructions },
                new { role = "user", content = parts }
            }
        };
        if (input.StructuredOutput is { } contract)
            payload["response_format"] = new { type = "json_schema", json_schema = new
                { name = contract.Name, strict = true, schema = contract.Schema } };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (bytes.Length > configuration.RequestBytes) throw new AiProviderException(AiFailure.EvidenceLimitExceeded);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(configuration.BaseUri!, "chat/completions"))
        { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new("application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(configuration.InferenceTimeout);
        var body = await SendAsync(request, timeout.Token, cancellationToken);
        if (!body.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() != 1)
            throw Malformed();
        var choice = choices[0];
        body.TryGetProperty("usage", out var usage);
        var inputTokens = Count(usage, "prompt_tokens");
        var outputTokens = Count(usage, "completion_tokens");
        RecordCompletion(choice, inputTokens, outputTokens, Count(usage, "total_tokens"));
        if (String(choice, "finish_reason") != "stop") throw new AiProviderException(AiFailure.IncompleteResponse);
        if (!choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
            String(message, "role") != "assistant") throw Malformed();
        if (message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind != JsonValueKind.Null)
            throw new AiProviderException(AiFailure.ProviderRejected);
        if (message.TryGetProperty("tool_calls", out var calls) &&
            (calls.ValueKind != JsonValueKind.Array || calls.GetArrayLength() > 0)) throw Malformed();
        var text = String(message, "content");
        if (string.IsNullOrWhiteSpace(text)) throw Malformed();
        var returned = String(body, "model");
        if (returned is not null && !LocalAiOptions.IsModelId(returned)) throw Malformed();
        return new AiTextResponse(text, LocalAiConfiguration.ProviderId, model, returned)
        {
            InputTokens = inputTokens,
            OutputTokens = outputTokens
        };
    }

    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken timeoutToken, CancellationToken callerToken)
    {
        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutToken);
            if (response.Content.Headers.ContentLength > configuration.ResponseBytes) throw Malformed();
            await using var source = await response.Content.ReadAsStreamAsync(timeoutToken);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (true)
            {
                var count = await source.ReadAsync(chunk.AsMemory(0,
                    (int)Math.Min(chunk.Length, configuration.ResponseBytes - buffer.Length + 1)), timeoutToken);
                if (count == 0) break;
                if (buffer.Length + count > configuration.ResponseBytes) throw Malformed();
                buffer.Write(chunk, 0, count);
            }
            if (!response.IsSuccessStatusCode)
                throw new AiProviderException(response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => AiFailure.ProviderRateLimited,
                    HttpStatusCode.NotFound => AiFailure.ModelUnavailable,
                    >= HttpStatusCode.InternalServerError => AiFailure.ProviderUnavailable,
                    _ => AiFailure.ProviderRejected
                });
            using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = configuration.JsonDepth });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw Malformed();
            return document.RootElement.Clone();
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        { RecordTransportFailure("time_budget"); throw new AiProviderException(AiFailure.ProviderUnavailable); }
        catch (OperationCanceledException)
        { RecordTransportFailure("caller_cancelled"); throw; }
        catch (HttpRequestException)
        { RecordTransportFailure("transport_http"); throw new AiProviderException(AiFailure.ProviderUnavailable); }
        catch (IOException)
        { RecordTransportFailure("transport_io"); throw new AiProviderException(AiFailure.IncompleteResponse); }
        catch (JsonException) { throw Malformed(); }
    }

    private void RecordCompletion(JsonElement choice, int? inputTokens, int? outputTokens, int? totalTokens)
    {
        var finish = String(choice, "finish_reason");
        var category = finish switch
        {
            "stop" or "length" or "content_filter" or "tool_calls" => finish,
            null => "missing",
            _ => "other"
        };
        JsonElement message = default;
        if (choice.ValueKind == JsonValueKind.Object) choice.TryGetProperty("message", out message);
        var text = String(message, "content");
        // Only bounded counts and a fixed category cross this diagnostic boundary.
        // Neither untrusted finish strings nor model IDs, bodies or exception messages are logged.
        logger?.LogInformation("Local AI completion: finish {FinishCategory}, prompt tokens {PromptTokens}, completion tokens {CompletionTokens}, total tokens {TotalTokens}, output bytes {OutputBytes}, time budget ms {TimeBudgetMs}",
            category, inputTokens, outputTokens, totalTokens,
            text is null ? null : (int?)Encoding.UTF8.GetByteCount(text), (long)configuration.InferenceTimeout.TotalMilliseconds);
    }

    private void RecordTransportFailure(string category) =>
        logger?.LogWarning("Local AI transport ended: {FailureCategory}", category);

    private static int? Count(JsonElement value, string property) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(property, out var count) && count.ValueKind == JsonValueKind.Number &&
        count.TryGetInt32(out var number) && number >= 0 ? number : null;

    private static string? String(JsonElement element, string property) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static AiProviderException Malformed() => new(AiFailure.MalformedResponse);
}
