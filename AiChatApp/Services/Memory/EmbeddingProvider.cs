using System.Net.Http.Json;
using System.Text.Json;

namespace AiChatApp.Services.Memory;

public interface IEmbeddingProvider
{
    bool Enabled { get; }
    string ModelId { get; }
    /// <summary>Returns one vector per input, or null on any failure (callers degrade to keyword-only).</summary>
    Task<float[][]?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default);
}

/// <summary>
/// OpenAI-compatible /v1/embeddings client — works with llama.cpp (`llama-server --embeddings`),
/// LM Studio, or any compatible server. Config: Memory:Embedding:{Enabled,BaseUrl,Model,TimeoutSeconds,MaxInputChars}.
/// </summary>
public sealed class OpenAiCompatibleEmbeddingProvider : IEmbeddingProvider
{
    private readonly IHttpClientFactory _http;
    public const string HttpClientName = "embedding";
    private readonly ILogger<OpenAiCompatibleEmbeddingProvider> _logger;
    private readonly string _baseUrl;
    private readonly int _maxChars;
    private DateTime _disabledUntil = DateTime.MinValue;

    public bool Enabled { get; }
    public string ModelId { get; }

    public OpenAiCompatibleEmbeddingProvider(IHttpClientFactory http, IConfiguration config, ILogger<OpenAiCompatibleEmbeddingProvider> logger)
    {
        _http = http;
        _logger = logger;
        Enabled = config.GetValue("Memory:Embedding:Enabled", false);
        _baseUrl = (config["Memory:Embedding:BaseUrl"] ?? "http://localhost:8080/v1").TrimEnd('/');
        ModelId = config["Memory:Embedding:Model"] ?? "default";
        _maxChars = config.GetValue("Memory:Embedding:MaxInputChars", 2000);
    }

    public async Task<float[][]?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        if (!Enabled || texts.Count == 0) return null;
        if (DateTime.UtcNow < _disabledUntil) return null; // circuit breaker: don't add latency to every chat while the server is down
        try
        {
            var input = texts.Select(t => t.Length > _maxChars ? t[.._maxChars] : t).ToArray();
            using var resp = await _http.CreateClient(HttpClientName).PostAsJsonAsync($"{_baseUrl}/embeddings", new { model = ModelId, input }, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStreamAsync(ct));
            var data = doc.RootElement.GetProperty("data").EnumerateArray()
                .OrderBy(e => e.TryGetProperty("index", out var i) ? i.GetInt32() : 0)
                .Select(e => e.GetProperty("embedding").EnumerateArray().Select(v => v.GetSingle()).ToArray())
                .ToArray();
            if (data.Length != texts.Count) throw new InvalidOperationException($"expected {texts.Count} embeddings, got {data.Length}");
            return data;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _disabledUntil = DateTime.UtcNow.AddMinutes(2);
            _logger.LogWarning(ex, "Embedding request to {BaseUrl} failed; vector search paused for 2 minutes", _baseUrl);
            return null;
        }
    }
}
