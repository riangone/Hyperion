namespace AiChatApp.Services.Infrastructure;

/// <summary>
/// Cheap active health probes — never an LLM call (that would spend quota):
/// CLI providers: is the executable resolvable on PATH? HTTP providers (llamacpp/lmstudio): GET {BaseUrl}/models.
/// Only probes providers actually in use (default, fallback chain). Results feed ProviderHealthService.
/// </summary>
public class ProviderHealthProbeService : BackgroundService
{
    private readonly ProviderHealthService _health;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<ProviderHealthProbeService> _logger;
    private readonly CliQuotaService? _quotaService;

    public ProviderHealthProbeService(ProviderHealthService health, IConfiguration config, IHttpClientFactory http, ILogger<ProviderHealthProbeService> logger, CliQuotaService? quotaService = null)
    {
        _health = health;
        _config = config;
        _http = http;
        _logger = logger;
        _quotaService = quotaService;
    }

    private TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(30, _config.GetValue("AiSettings:Resilience:ProbeIntervalSeconds", 300)));

    public static string? ExecutableFor(string provider) => provider.ToLowerInvariant() switch
    {
        "opencode" => "opencode",
        "dsh" or "deepseek-dsh" => "dsh",
        "claude" or "claudecode" => "claude",
        "codex" => "codex",
        "antigravity" or "gemini" => "antigravity",
        "copilot" => "gh",
        _ => null
    };

    public IEnumerable<string> ProvidersToProbe()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? p) { if (!string.IsNullOrWhiteSpace(p)) set.Add(p.Trim()); }
        Add(_config["AiSettings:DefaultProvider"] ?? "opencode");
        Add(_config["AiSettings:FallbackProvider"]);
        foreach (var p in _config.GetSection("AiSettings:Resilience:FallbackChain").Get<string[]>() ?? Array.Empty<string>()) Add(p);
        return set;
    }

    /// <summary>PATH to search; null = process PATH. Settable for tests.</summary>
    public string? SearchPath { get; set; }

    public static string? FindOnPath(string exe, string? searchPath = null)
    {
        if (Path.IsPathRooted(exe)) return File.Exists(exe) ? exe : null;
        var path = searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir, exe);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    public async Task ProbeOnceAsync(CancellationToken ct)
    {
        foreach (var provider in ProvidersToProbe())
        {
            try
            {
                var p = provider.ToLowerInvariant();
                if (p is "llamacpp" or "lmstudio")
                {
                    var section = p == "llamacpp" ? "LlamaCpp" : "LmStudio";
                    var baseUrl = (_config[$"{section}:BaseUrl"] ?? "").TrimEnd('/');
                    using var client = _http.CreateClient();
                    client.Timeout = TimeSpan.FromSeconds(3);
                    using var resp = await client.GetAsync($"{baseUrl}/models", ct);
                    _health.RecordProbe(provider, resp.IsSuccessStatusCode, $"GET /models → {(int)resp.StatusCode}");
                }
                else if (p is "deepseek")
                {
                    var baseUrl = (_config["DeepSeek:BaseUrl"] ?? "https://api.deepseek.com").TrimEnd('/');
                    var apiKey = _config["DeepSeek:ApiKey"] ?? "";
                    using var client = _http.CreateClient();
                    client.Timeout = TimeSpan.FromSeconds(5);
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
                    if (!string.IsNullOrEmpty(apiKey))
                        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                    using var resp = await client.SendAsync(req, ct);
                    _health.RecordProbe(provider, resp.IsSuccessStatusCode, $"GET /models → {(int)resp.StatusCode}");
                }
                else if (ExecutableFor(p) is { } exe)
                {
                    var found = FindOnPath(exe, SearchPath);
                    _health.RecordProbe(provider, found != null, found ?? $"'{exe}' not found on PATH");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _health.RecordProbe(provider, false, ex.Message);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_quotaService != null)
        {
            _ = Task.Run(async () =>
            {
                try { await _quotaService.GetAllAsync(false, stoppingToken); }
                catch { /* ignore */ }
            }, stoppingToken);
        }
        try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await ProbeOnceAsync(stoppingToken); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { _logger.LogDebug(ex, "Provider probe cycle failed"); }
            try { await Task.Delay(Interval, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }
}
