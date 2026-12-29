using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using SqlAgent.Core.Configuration;

namespace SqlAgent.Llm;

public sealed record LlmCompletion(string Text, string Model, long ElapsedMs);

public interface ILlmClient
{
    Task<LlmCompletion> GenerateAsync(
        string systemPrompt,
        string userPrompt,
        string? modelOverride = null,
        double? temperatureOverride = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default);
}

public sealed class OllamaClient : ILlmClient
{
    private readonly HttpClient _http;
    private readonly OllamaOptions _options;
    private readonly GovernanceOptions _governance;

    public OllamaClient(HttpClient http, OllamaOptions options, GovernanceOptions governance)
    {
        _http = http;
        _options = options;
        _governance = governance;

        var baseUri = new Uri(_options.BaseUrl.TrimEnd('/') + "/");
        LoopbackGuard.EnsureLoopback(baseUri, _governance.EnforceLoopbackOnly, "Ollama endpoint");
        _http.BaseAddress = baseUri;
        _http.Timeout = TimeSpan.FromSeconds(Math.Max(15, _options.TimeoutSeconds));
    }

    public async Task<LlmCompletion> GenerateAsync(
        string systemPrompt,
        string userPrompt,
        string? modelOverride = null,
        double? temperatureOverride = null,
        CancellationToken cancellationToken = default)
    {
        LoopbackGuard.EnsureLoopback(_http.BaseAddress!, _governance.EnforceLoopbackOnly, "Ollama endpoint");

        var model = string.IsNullOrWhiteSpace(modelOverride) ? _options.Model : modelOverride.Trim();
        var disableThinking = _options.DisableThinkingForReasoningModels == true
            && (model.Contains("qwen3", StringComparison.OrdinalIgnoreCase)
                || model.Contains("r1", StringComparison.OrdinalIgnoreCase));

        var request = new OllamaGenerateRequest
        {
            Model = model,
            System = systemPrompt,
            Prompt = userPrompt,
            Stream = false,
            KeepAlive = _options.KeepAlive,
            Think = disableThinking ? false : null,
            Options = new OllamaRuntimeOptions
            {
                Temperature = temperatureOverride ?? _options.Temperature,
                NumCtx = _options.ContextWindow
            }
        };

        var sw = Stopwatch.StartNew();
        using var response = await _http.PostAsJsonAsync("api/generate", request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var payload = await response.Content.ReadFromJsonAsync<OllamaGenerateResponse>(cancellationToken)
            ?? throw new InvalidOperationException("Ollama returned an empty response body.");
        sw.Stop();

        return new LlmCompletion(payload.Response ?? string.Empty, model, sw.ElapsedMilliseconds);
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        LoopbackGuard.EnsureLoopback(_http.BaseAddress!, _governance.EnforceLoopbackOnly, "Ollama endpoint");

        using var response = await _http.GetAsync("api/tags", cancellationToken);
        response.EnsureSuccessStatusCode();

        var payload = await response.Content.ReadFromJsonAsync<OllamaTagsResponse>(cancellationToken);
        if (payload?.Models is null)
        {
            return [];
        }

        return payload.Models
            .Select(m => m.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private sealed class OllamaGenerateRequest
    {
        [JsonPropertyName("model")]
        public required string Model { get; init; }

        [JsonPropertyName("system")]
        public required string System { get; init; }

        [JsonPropertyName("prompt")]
        public required string Prompt { get; init; }

        [JsonPropertyName("stream")]
        public bool Stream { get; init; }

        [JsonPropertyName("keep_alive")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? KeepAlive { get; init; }

        [JsonPropertyName("think")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Think { get; init; }

        [JsonPropertyName("options")]
        public OllamaRuntimeOptions? Options { get; init; }
    }

    private sealed class OllamaRuntimeOptions
    {
        [JsonPropertyName("temperature")]
        public double Temperature { get; init; }

        [JsonPropertyName("num_ctx")]
        public int NumCtx { get; init; }
    }

    private sealed class OllamaGenerateResponse
    {
        [JsonPropertyName("response")]
        public string? Response { get; init; }
    }

    private sealed class OllamaTagsResponse
    {
        [JsonPropertyName("models")]
        public List<OllamaModelTag>? Models { get; init; }
    }

    private sealed class OllamaModelTag
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;
    }
}
