using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiChatApp.Services.Infrastructure;

/// <summary>
/// Descriptor for a statically known fallback model exposed by an OpenAI-compatible provider.
/// </summary>
public sealed record OpenAiCompatibleStaticModel(
    string Id,
    string Label,
    bool IsDefault = false,
    ModelCapabilities? Capabilities = null);

/// <summary>
/// Configuration metadata describing an OpenAI-compatible HTTP inference provider
/// (e.g. LM Studio, llama.cpp server, or DeepSeek API).
/// </summary>
public sealed record OpenAiCompatibleProviderOptions
{
    public required string ProviderId { get; init; }
    public required string ConfigSection { get; init; }
    public required string DefaultBaseUrl { get; init; }
    public string DefaultModel { get; init; } = "";
    public bool RequiresApiKey { get; init; }
    public string[] ApiKeyEnvVars { get; init; } = Array.Empty<string>();
    public bool SupportsThinking { get; init; }
    public IReadOnlyList<OpenAiCompatibleStaticModel> StaticModels { get; init; } = Array.Empty<OpenAiCompatibleStaticModel>();
    public TimeSpan ModelsCacheDuration { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(1200);

    public static OpenAiCompatibleProviderOptions LmStudio => new()
    {
        ProviderId = "lmstudio",
        ConfigSection = "LmStudio",
        DefaultBaseUrl = "http://localhost:1234/v1",
        DefaultModel = "",
        RequiresApiKey = false,
        ApiKeyEnvVars = Array.Empty<string>(),
        SupportsThinking = false
    };

    public static OpenAiCompatibleProviderOptions LlamaCpp => new()
    {
        ProviderId = "llamacpp",
        ConfigSection = "LlamaCpp",
        DefaultBaseUrl = "http://localhost:8080/v1",
        DefaultModel = "",
        RequiresApiKey = false,
        ApiKeyEnvVars = Array.Empty<string>(),
        SupportsThinking = false
    };

    public static OpenAiCompatibleProviderOptions DeepSeek => new()
    {
        ProviderId = "deepseek",
        ConfigSection = "DeepSeek",
        DefaultBaseUrl = "https://api.deepseek.com",
        DefaultModel = "deepseek-flash",
        RequiresApiKey = true,
        ApiKeyEnvVars = new[] { "DEEPSEEK_API_KEY" },
        SupportsThinking = true,
        StaticModels = new OpenAiCompatibleStaticModel[]
        {
            new("deepseek-flash", "DeepSeek V4.1 Flash", IsDefault: true, new ModelCapabilities(Streaming: true, Thinking: true)),
            new("deepseek-v4-pro", "DeepSeek V4 Pro", IsDefault: false, new ModelCapabilities(Streaming: true, Thinking: true)),
            new("deepseek-chat", "DeepSeek Chat (V3)", IsDefault: false, new ModelCapabilities(Streaming: true, Thinking: true)),
            new("deepseek-reasoner", "DeepSeek Reasoner (R1)", IsDefault: false, new ModelCapabilities(Streaming: true, Thinking: true))
        }
    };
}

/// <summary>
/// Unified provider for OpenAI-compatible HTTP APIs (/v1/models, /v1/chat/completions),
/// supporting local servers (LM Studio, llama.cpp) and hosted APIs (DeepSeek).
/// </summary>
public class OpenAiCompatibleProvider
{
    private static readonly Regex ThinkTagRegex = new(@"<think>([\s\S]*?)</think>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly IConfiguration _config;
    private readonly OpenAiCompatibleProviderOptions _options;
    private readonly ILogger<OpenAiCompatibleProvider> _logger;
    private readonly object _cacheLock = new();

    private (string CacheKey, DateTimeOffset ExpiresAt, List<string> Models)? _modelsCache;

    public OpenAiCompatibleProvider(
        HttpClient http,
        IConfiguration config,
        OpenAiCompatibleProviderOptions options,
        ILogger<OpenAiCompatibleProvider> logger)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public OpenAiCompatibleProviderOptions Options => _options;
    public string ProviderId => _options.ProviderId;
    public string BaseUrl => NormalizeBaseUrl(_config[$"{_options.ConfigSection}:BaseUrl"], _options.DefaultBaseUrl);
    public string DefaultModel => ResolveDefaultModel();
    public bool IsEnabled => ResolveEnabled();
    public bool IsConfigured => IsEnabled && (!_options.RequiresApiKey || !string.IsNullOrWhiteSpace(ResolveApiKey()));

    /// <summary>
    /// Normalizes a base URL so it has no trailing slash and always ends with <c>/v1</c>.
    /// </summary>
    public static string NormalizeBaseUrl(string? rawBaseUrl, string defaultBaseUrl)
    {
        var url = string.IsNullOrWhiteSpace(rawBaseUrl) ? defaultBaseUrl : rawBaseUrl.Trim();
        url = url.TrimEnd('/');
        if (!url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            url += "/v1";
        }
        return url;
    }

    public string GetModelsEndpoint() => $"{BaseUrl}/models";
    public string GetChatCompletionsEndpoint() => $"{BaseUrl}/chat/completions";

    public void InvalidateModelsCache()
    {
        lock (_cacheLock)
        {
            _modelsCache = null;
        }
    }

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) return false;

        var apiKey = ResolveApiKey();
        var timeout = ResolveTimeout();
        using var timeoutCts = CreateTimeoutCts(timeout, ct);

        try
        {
            using var req = CreateRequest(HttpMethod.Get, GetModelsEndpoint(), content: null, apiKey);
            using var response = await _http.SendAsync(req, timeoutCts.Token);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check {Provider} availability", _options.ProviderId);
            return false;
        }
    }

    public async Task<List<string>> GetModelsAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) return GetFallbackModelIds();

        var baseUrl = BaseUrl;
        var apiKey = ResolveApiKey();
        var cacheKey = $"{baseUrl}|{apiKey}";

        if (_options.ModelsCacheDuration > TimeSpan.Zero)
        {
            lock (_cacheLock)
            {
                if (_modelsCache is { } cached &&
                    cached.CacheKey == cacheKey &&
                    cached.ExpiresAt > DateTimeOffset.UtcNow)
                {
                    return new List<string>(cached.Models);
                }
            }
        }

        var timeout = ResolveTimeout();
        using var timeoutCts = CreateTimeoutCts(timeout, ct);

        try
        {
            using var req = CreateRequest(HttpMethod.Get, $"{baseUrl}/models", content: null, apiKey);
            using var response = await _http.SendAsync(req, timeoutCts.Token);
            if (!response.IsSuccessStatusCode) return GetFallbackModelIds();

            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            using var doc = JsonDocument.Parse(json);
            var models = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in data.EnumerateArray())
                {
                    if (m.TryGetProperty("id", out var id) &&
                        id.ValueKind == JsonValueKind.String &&
                        id.GetString() is { Length: > 0 } idStr)
                    {
                        models.Add(idStr);
                    }
                }
            }

            if (models.Count > 0)
            {
                if (_options.ModelsCacheDuration > TimeSpan.Zero)
                {
                    lock (_cacheLock)
                    {
                        _modelsCache = (cacheKey, DateTimeOffset.UtcNow.Add(_options.ModelsCacheDuration), new List<string>(models));
                    }
                }
                return models;
            }

            return GetFallbackModelIds();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch {Provider} models", _options.ProviderId);
            return GetFallbackModelIds();
        }
    }

    public async Task<List<object>> GetModelsWithDetailsAsync(CancellationToken ct = default)
    {
        var modelIds = await GetModelsAsync(ct);
        var defaultModel = DefaultModel;
        var staticMap = _options.StaticModels.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);

        return modelIds.Select(id =>
        {
            staticMap.TryGetValue(id, out var descriptor);
            var isDefault = !string.IsNullOrWhiteSpace(defaultModel)
                ? string.Equals(id, defaultModel, StringComparison.OrdinalIgnoreCase)
                : descriptor?.IsDefault ?? false;

            return (object)new
            {
                value = id,
                label = descriptor?.Label ?? id,
                available = true,
                isDefault,
                capabilities = descriptor?.Capabilities ?? ProviderRegistry.GetCapabilities(_options.ProviderId, id)
            };
        }).ToList();
    }

    public async Task<CliResult> ChatAsync(
        string prompt,
        string systemPrompt = "",
        string model = "",
        bool thinking = false,
        CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            return new CliResult(BuildNotConfiguredError(), _options.ProviderId, 0, 0, 0);
        }

        var configuredModel = string.IsNullOrWhiteSpace(model) ? DefaultModel : model;
        var effectiveModel = string.IsNullOrWhiteSpace(configuredModel) ? _options.ProviderId : configuredModel;
        var apiKey = ResolveApiKey();
        var payload = BuildPayload(prompt, systemPrompt, configuredModel, stream: false, thinking: thinking);
        var timeout = ResolveTimeout();
        using var timeoutCts = CreateTimeoutCts(timeout, ct);

        try
        {
            using var req = CreateRequest(HttpMethod.Post, GetChatCompletionsEndpoint(), payload, apiKey);
            using var response = await _http.SendAsync(req, timeoutCts.Token);
            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("{Provider} API error HTTP {Status}: {Body}", _options.ProviderId, (int)response.StatusCode, json);
                return new CliResult(
                    $"[Error: {_options.ConfigSection} API 调用失败 (HTTP {(int)response.StatusCode}): {json}]",
                    effectiveModel,
                    0, 0, 0);
            }

            return ParseChatResponse(json, effectiveModel, thinking);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("{Provider} chat request timed out after {TimeoutSeconds}s", _options.ProviderId, timeout.TotalSeconds);
            return new CliResult($"[Error: {_options.ConfigSection} 请求超时 ({timeout.TotalSeconds:0}s)]", effectiveModel, 0, 0, 0);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Provider} execution exception", _options.ProviderId);
            return new CliResult($"[Error: {_options.ConfigSection} 执行异常: {ex.Message}]", effectiveModel, 0, 0, 0);
        }
    }

    public async Task<CliResult> StreamChatAsync(
        string prompt,
        string systemPrompt = "",
        string model = "",
        bool thinking = false,
        Func<string, Task>? onChunk = null,
        CancellationToken ct = default)
    {
        var output = new StringBuilder();
        var configuredModel = string.IsNullOrWhiteSpace(model) ? DefaultModel : model;
        var effectiveModel = string.IsNullOrWhiteSpace(configuredModel) ? _options.ProviderId : configuredModel;
        int pt = 0, ctTokens = 0, tt = 0;

        await foreach (var chunk in GetResponseStreamAsync(prompt, systemPrompt, model, thinking, ct))
        {
            if (!string.IsNullOrEmpty(chunk.Model))
                effectiveModel = chunk.Model;

            if (chunk.PromptTokens > 0 || chunk.CompletionTokens > 0 || chunk.TotalTokens > 0)
            {
                pt = chunk.PromptTokens;
                ctTokens = chunk.CompletionTokens;
                tt = chunk.TotalTokens;
            }

            if (!string.IsNullOrEmpty(chunk.Text))
            {
                output.Append(chunk.Text);
                if (onChunk != null)
                {
                    await onChunk(chunk.Text);
                }
            }
        }

        return new CliResult(output.ToString(), effectiveModel, pt, ctTokens, tt);
    }

    public Task<CliResult> GetResponseAsync(
        string prompt,
        string systemPrompt = "",
        string model = "",
        bool thinking = false,
        CancellationToken ct = default)
        => ChatAsync(prompt, systemPrompt, model, thinking, ct);

    public async IAsyncEnumerable<StreamChunk> GetResponseStreamAsync(
        string prompt,
        string systemPrompt = "",
        string model = "",
        bool thinking = false,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            yield return new StreamChunk(BuildNotConfiguredError(), _options.ProviderId, 0, 0, 0);
            yield break;
        }

        var configuredModel = string.IsNullOrWhiteSpace(model) ? DefaultModel : model;
        var effectiveModel = string.IsNullOrWhiteSpace(configuredModel) ? _options.ProviderId : configuredModel;
        var apiKey = ResolveApiKey();
        var payload = BuildPayload(prompt, systemPrompt, configuredModel, stream: true, thinking: thinking);
        var timeout = ResolveTimeout();
        using var timeoutCts = CreateTimeoutCts(timeout, ct);
        var effectiveCt = timeoutCts.Token;

        using var req = CreateRequest(HttpMethod.Post, GetChatCompletionsEndpoint(), payload, apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        HttpResponseMessage? response = null;
        string? connError = null;
        bool connectTimedOut = false;

        try
        {
            response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, effectiveCt);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            connectTimedOut = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to {Provider} API", _options.ProviderId);
            connError = ex.Message;
        }

        if (connectTimedOut)
        {
            yield return new StreamChunk($"[Error: {_options.ConfigSection} 请求超时 ({timeout.TotalSeconds:0}s)]", effectiveModel, 0, 0, 0);
            yield break;
        }

        if (connError != null || response == null)
        {
            yield return new StreamChunk($"[Error: 连接 {_options.ConfigSection} API 失败: {connError}]", effectiveModel, 0, 0, 0);
            yield break;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errBody = await response.Content.ReadAsStringAsync(effectiveCt);
                _logger.LogError("{Provider} stream error HTTP {Status}: {Body}", _options.ProviderId, (int)response.StatusCode, errBody);
                yield return new StreamChunk(
                    $"[Error: {_options.ConfigSection} API 调用失败 (HTTP {(int)response.StatusCode}): {errBody}]",
                    effectiveModel,
                    0, 0, 0);
                yield break;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(effectiveCt);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var thinkSplitter = _options.SupportsThinking ? new ThinkTagStreamSplitter() : null;
            bool startedThinking = false;
            bool finishedThinking = false;
            int pt = 0, ctTokens = 0, tt = 0;

            while (true)
            {
                string? line;
                string? readError = null;
                bool readTimedOut = false;

                try
                {
                    line = await reader.ReadLineAsync(effectiveCt);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    readTimedOut = true;
                    line = null;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "{Provider} stream read error", _options.ProviderId);
                    readError = ex.Message;
                    line = null;
                }

                if (readTimedOut)
                {
                    yield return new StreamChunk($"[Error: {_options.ConfigSection} 流式响应超时 ({timeout.TotalSeconds:0}s)]", effectiveModel, pt, ctTokens, tt);
                    yield break;
                }

                if (readError != null)
                {
                    yield return new StreamChunk($"[Error: {_options.ConfigSection} 流式读取失败: {readError}]", effectiveModel, pt, ctTokens, tt);
                    yield break;
                }

                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal)) continue;

                var data = line[5..].Trim();
                if (data == "[DONE]") break;

                string? contentChunk = null;
                string? reasoningChunk = null;

                try
                {
                    using var doc = JsonDocument.Parse(data);
                    var root = doc.RootElement;

                    if (string.IsNullOrWhiteSpace(configuredModel) &&
                        root.TryGetProperty("model", out var respModel) &&
                        respModel.ValueKind == JsonValueKind.String &&
                        respModel.GetString() is { Length: > 0 } respModelStr)
                    {
                        effectiveModel = respModelStr;
                    }

                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        (pt, ctTokens, tt) = ParseUsage(usage);
                    }

                    if (root.TryGetProperty("choices", out var choices) &&
                        choices.ValueKind == JsonValueKind.Array &&
                        choices.GetArrayLength() > 0)
                    {
                        var choice = choices[0];
                        if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                        {
                            if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                                contentChunk = c.GetString();
                            if (delta.TryGetProperty("reasoning_content", out var r) && r.ValueKind == JsonValueKind.String)
                                reasoningChunk = r.GetString();
                        }
                    }
                }
                catch (JsonException) { }

                if (thinking && !string.IsNullOrEmpty(reasoningChunk))
                {
                    if (!startedThinking)
                    {
                        startedThinking = true;
                        yield return new StreamChunk("> [Thinking]\n> ", effectiveModel, pt, ctTokens, tt);
                    }
                    yield return new StreamChunk(reasoningChunk.Replace("\n", "\n> "), effectiveModel, pt, ctTokens, tt);
                }

                if (!string.IsNullOrEmpty(contentChunk))
                {
                    if (thinkSplitter != null)
                    {
                        foreach (var (isThinkingSeg, segText) in thinkSplitter.ProcessChunk(contentChunk))
                        {
                            if (string.IsNullOrEmpty(segText)) continue;
                            if (isThinkingSeg)
                            {
                                if (!thinking) continue;
                                if (!startedThinking)
                                {
                                    startedThinking = true;
                                    yield return new StreamChunk("> [Thinking]\n> ", effectiveModel, pt, ctTokens, tt);
                                }
                                yield return new StreamChunk(segText.Replace("\n", "\n> "), effectiveModel, pt, ctTokens, tt);
                            }
                            else
                            {
                                if (startedThinking && !finishedThinking)
                                {
                                    finishedThinking = true;
                                    yield return new StreamChunk("\n\n", effectiveModel, pt, ctTokens, tt);
                                }
                                yield return new StreamChunk(segText, effectiveModel, pt, ctTokens, tt);
                            }
                        }
                    }
                    else
                    {
                        if (startedThinking && !finishedThinking)
                        {
                            finishedThinking = true;
                            yield return new StreamChunk("\n\n", effectiveModel, pt, ctTokens, tt);
                        }
                        yield return new StreamChunk(contentChunk, effectiveModel, pt, ctTokens, tt);
                    }
                }
            }

            if (thinkSplitter != null)
            {
                foreach (var (isThinkingSeg, segText) in thinkSplitter.Flush())
                {
                    if (string.IsNullOrEmpty(segText)) continue;
                    if (isThinkingSeg)
                    {
                        if (!thinking) continue;
                        if (!startedThinking)
                        {
                            startedThinking = true;
                            yield return new StreamChunk("> [Thinking]\n> ", effectiveModel, pt, ctTokens, tt);
                        }
                        yield return new StreamChunk(segText.Replace("\n", "\n> "), effectiveModel, pt, ctTokens, tt);
                    }
                    else
                    {
                        if (startedThinking && !finishedThinking)
                        {
                            finishedThinking = true;
                            yield return new StreamChunk("\n\n", effectiveModel, pt, ctTokens, tt);
                        }
                        yield return new StreamChunk(segText, effectiveModel, pt, ctTokens, tt);
                    }
                }
            }

            if (tt > 0 || pt > 0 || ctTokens > 0)
            {
                yield return new StreamChunk(null, effectiveModel, pt, ctTokens, tt);
            }
        }
    }

    private CliResult ParseChatResponse(string json, string effectiveModel, bool thinking)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var modelName = effectiveModel;
            if (string.Equals(effectiveModel, _options.ProviderId, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(DefaultModel) &&
                root.TryGetProperty("model", out var respModel) &&
                respModel.ValueKind == JsonValueKind.String &&
                respModel.GetString() is { Length: > 0 } respModelStr)
            {
                modelName = respModelStr;
            }

            string content = "";
            string? reasoning = null;

            if (root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var choice = choices[0];
                if (choice.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
                {
                    if (msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                        content = c.GetString() ?? "";
                    if (msg.TryGetProperty("reasoning_content", out var r) && r.ValueKind == JsonValueKind.String)
                        reasoning = r.GetString();
                }
            }

            if (_options.SupportsThinking)
            {
                var (inlineReasoning, strippedContent) = ExtractThinkTags(content);
                if (!string.IsNullOrWhiteSpace(inlineReasoning))
                {
                    content = strippedContent;
                    reasoning = string.IsNullOrWhiteSpace(reasoning)
                        ? inlineReasoning
                        : $"{reasoning.TrimEnd()}\n{inlineReasoning}";
                }
            }

            int pt = 0, ctTokens = 0, tt = 0;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                (pt, ctTokens, tt) = ParseUsage(usage);
            }

            var finalOutput = new StringBuilder();
            if (thinking && !string.IsNullOrWhiteSpace(reasoning))
            {
                finalOutput.AppendLine("> [Thinking]");
                foreach (var line in reasoning.Split('\n'))
                {
                    finalOutput.Append("> ").AppendLine(line);
                }
                finalOutput.AppendLine();
            }
            finalOutput.Append(content);

            return new CliResult(finalOutput.ToString(), modelName, pt, ctTokens, tt);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "{Provider} returned invalid JSON response", _options.ProviderId);
            return new CliResult($"[Error: {_options.ConfigSection} 响应解析失败: {ex.Message}]", effectiveModel, 0, 0, 0);
        }
    }

    private static (string Reasoning, string CleanContent) ExtractThinkTags(string content)
    {
        if (string.IsNullOrEmpty(content))
            return ("", "");

        var thinkingParts = new List<string>();
        var cleaned = ThinkTagRegex.Replace(content, match =>
        {
            var inner = match.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(inner))
                thinkingParts.Add(inner);
            return "";
        });

        if (thinkingParts.Count == 0)
            return ("", content);

        return (string.Join("\n", thinkingParts), cleaned.TrimStart('\r', '\n'));
    }

    private static (int PromptTokens, int CompletionTokens, int TotalTokens) ParseUsage(JsonElement usage)
    {
        int pt = 0, ct = 0, tt = 0;
        if (usage.TryGetProperty("prompt_tokens", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pv)) pt = pv;
        if (usage.TryGetProperty("completion_tokens", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var cv)) ct = cv;
        if (usage.TryGetProperty("total_tokens", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var tv)) tt = tv;
        return (pt, ct, tt);
    }

    private StringContent BuildPayload(string prompt, string systemPrompt, string model, bool stream, bool thinking)
    {
        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            messages.Add(new { role = "system", content = systemPrompt });
        }
        messages.Add(new { role = "user", content = prompt });

        var body = new Dictionary<string, object?>
        {
            ["messages"] = messages,
            ["stream"] = stream
        };

        if (!string.IsNullOrWhiteSpace(model))
        {
            body["model"] = model;
        }

        if (_options.SupportsThinking)
        {
            body["thinking"] = new { type = thinking ? "enabled" : "disabled" };
        }

        if (stream)
        {
            body["stream_options"] = new { include_usage = true };
        }

        return new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, HttpContent? content, string apiKey)
    {
        var req = new HttpRequestMessage(method, url)
        {
            Content = content
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        return req;
    }

    private static CancellationTokenSource CreateTimeoutCts(TimeSpan timeout, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            cts.CancelAfter(timeout);
        }
        return cts;
    }

    private string ResolveApiKey()
    {
        var configured = _config[$"{_options.ConfigSection}:ApiKey"];
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();

        foreach (var envVar in _options.ApiKeyEnvVars)
        {
            if (string.IsNullOrWhiteSpace(envVar)) continue;
            var envVal = Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrWhiteSpace(envVal))
                return envVal.Trim();
        }

        return "";
    }

    private string ResolveDefaultModel()
    {
        var configured = _config[$"{_options.ConfigSection}:DefaultModel"];
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();
        return _options.DefaultModel;
    }

    private bool ResolveEnabled()
    {
        var raw = _config[$"{_options.ConfigSection}:Enabled"];
        if (string.IsNullOrWhiteSpace(raw)) return true;
        return bool.TryParse(raw, out var enabled) ? enabled : true;
    }

    private TimeSpan ResolveTimeout()
    {
        var raw = _config[$"{_options.ConfigSection}:TimeoutSeconds"];
        if (!string.IsNullOrWhiteSpace(raw) && double.TryParse(raw, out var seconds) && seconds > 0)
            return TimeSpan.FromSeconds(seconds);
        return _options.RequestTimeout;
    }

    private string BuildNotConfiguredError() => _options.RequiresApiKey
        ? $"[Error: {_options.ConfigSection} API Key 未配置或 Provider 未启用]"
        : $"[Error: {_options.ConfigSection} Provider 未启用]";

    private List<string> GetFallbackModelIds() =>
        _options.StaticModels.Count > 0
            ? _options.StaticModels.Select(m => m.Id).ToList()
            : new List<string>();

    /// <summary>
    /// Incremental splitter for inline &lt;think&gt;...&lt;/think&gt; blocks in SSE content chunks.
    /// </summary>
    private sealed class ThinkTagStreamSplitter
    {
        private const string OpenTag = "<think>";
        private const string CloseTag = "</think>";

        private readonly StringBuilder _buffer = new();
        private bool _inThink;
        private bool _skipLeadingNewlines;

        public List<(bool IsThinking, string Text)> ProcessChunk(string chunk)
        {
            var results = new List<(bool IsThinking, string Text)>();
            _buffer.Append(chunk);

            while (_buffer.Length > 0)
            {
                if (_skipLeadingNewlines && !_inThink)
                {
                    int skip = 0;
                    while (skip < _buffer.Length && (_buffer[skip] == '\r' || _buffer[skip] == '\n'))
                        skip++;
                    if (skip > 0)
                        _buffer.Remove(0, skip);
                    if (_buffer.Length > 0)
                        _skipLeadingNewlines = false;
                    else
                        break;
                }

                var targetTag = _inThink ? CloseTag : OpenTag;
                var current = _buffer.ToString();
                var idx = current.IndexOf(targetTag, StringComparison.OrdinalIgnoreCase);

                if (idx >= 0)
                {
                    if (idx > 0)
                    {
                        results.Add((_inThink, current[..idx]));
                    }
                    _buffer.Remove(0, idx + targetTag.Length);
                    if (_inThink)
                    {
                        _inThink = false;
                        _skipLeadingNewlines = true;
                    }
                    else
                    {
                        _inThink = true;
                    }
                    continue;
                }

                var partialLen = FindTrailingPartialTagLength(current, targetTag);
                var emitLen = current.Length - partialLen;
                if (emitLen > 0)
                {
                    results.Add((_inThink, current[..emitLen]));
                    _buffer.Remove(0, emitLen);
                }
                break;
            }

            return results;
        }

        public List<(bool IsThinking, string Text)> Flush()
        {
            var results = new List<(bool IsThinking, string Text)>();
            if (_buffer.Length > 0)
            {
                results.Add((_inThink, _buffer.ToString()));
                _buffer.Clear();
            }
            return results;
        }

        private static int FindTrailingPartialTagLength(string text, string tag)
        {
            var maxCheck = Math.Min(text.Length, tag.Length - 1);
            for (int len = maxCheck; len >= 1; len--)
            {
                if (text.AsSpan(text.Length - len).Equals(tag.AsSpan(0, len), StringComparison.OrdinalIgnoreCase))
                {
                    return len;
                }
            }
            return 0;
        }
    }
}

/// <summary>
/// Registry resolving configured <see cref="OpenAiCompatibleProvider"/> instances for
/// built-in OpenAI-compatible backends ("lmstudio", "llamacpp", "deepseek").
/// </summary>
public class OpenAiCompatibleProviderRegistry
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Dictionary<string, OpenAiCompatibleProviderOptions> _optionsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, OpenAiCompatibleProvider> _providers = new(StringComparer.OrdinalIgnoreCase);

    public OpenAiCompatibleProviderRegistry(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILoggerFactory loggerFactory)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));

        Register(OpenAiCompatibleProviderOptions.LmStudio);
        Register(OpenAiCompatibleProviderOptions.LlamaCpp);
        Register(OpenAiCompatibleProviderOptions.DeepSeek);
    }

    public IReadOnlyCollection<string> ProviderIds => _optionsById.Keys;

    public bool TryGet(string? providerId, out OpenAiCompatibleProvider? provider)
    {
        provider = null;
        if (string.IsNullOrWhiteSpace(providerId)) return false;

        var normalizedId = NormalizeProviderId(providerId);
        if (!_optionsById.TryGetValue(normalizedId, out var options))
            return false;

        provider = _providers.GetOrAdd(normalizedId, _ => new OpenAiCompatibleProvider(
            _httpClientFactory.CreateClient(options.ProviderId),
            _configuration,
            options,
            _loggerFactory.CreateLogger<OpenAiCompatibleProvider>()));
        return true;
    }

    public OpenAiCompatibleProvider Get(string providerId)
    {
        if (TryGet(providerId, out var provider) && provider != null)
            return provider;

        throw new KeyNotFoundException($"Unknown OpenAI-compatible provider '{providerId}'.");
    }

    private void Register(OpenAiCompatibleProviderOptions options)
    {
        _optionsById[options.ProviderId] = options;
    }

    private static string NormalizeProviderId(string providerId) => providerId.Trim().ToLowerInvariant() switch
    {
        "lm-studio" => "lmstudio",
        "llama-cpp" or "llama.cpp" => "llamacpp",
        var id => id
    };
}
