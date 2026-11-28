using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiChatApp.Services.Infrastructure;

public record AntigravityModelInfo(string Id, string Label, bool Available, DateTime? ExhaustedUntil, string? Reason);

/// <summary>
/// Tracks which antigravity models are usable right now so quota exhaustion on one model
/// (e.g. "Individual quota reached ... Resets in 27h3m9s", exit 3, RESOURCE_EXHAUSTED 429)
/// transparently falls through to the next available model.
///
/// The model list is discovered live from `antigravity models` (the hardcoded frontend list
/// went stale), cached for <see cref="ListTtl"/>. Exhausted models are skipped until their
/// reported reset time; IDs the CLI rejects ("not recognized") are skipped for the process lifetime.
/// </summary>
public class AntigravityModelRegistry
{
    private static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DefaultQuotaCooldown = TimeSpan.FromHours(1);
    private static readonly TimeSpan SilentFailureCooldown = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan QuotaSyncInterval = TimeSpan.FromMinutes(2);

    private readonly ILogger<AntigravityModelRegistry> _logger;
    private readonly IConfiguration _config;
    private readonly CliQuotaService? _quotaService;
    private readonly SemaphoreSlim _listLock = new(1, 1);
    private List<(string Id, string Label)> _models = new();
    private DateTime _listFetchedAt = DateTime.MinValue;
    private DateTime _lastQuotaSync = DateTime.MinValue;
    private readonly ConcurrentDictionary<string, (DateTime Until, string Reason)> _exhausted = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTime Until, string Reason)> _groupExhausted = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _invalid = new(StringComparer.OrdinalIgnoreCase);
    private volatile string? _lastDefaultId;

    public AntigravityModelRegistry(ILogger<AntigravityModelRegistry> logger, IConfiguration config, CliQuotaService? quotaService = null)
    {
        _logger = logger;
        _config = config;
        _quotaService = quotaService;
    }

    /// <summary>Sentinel key for "no --model passed" (CLI uses settings.json default).</summary>
    public const string DefaultKey = "";

    public async Task<IReadOnlyList<(string Id, string Label)>> GetModelsAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && _models.Count > 0 && DateTime.UtcNow - _listFetchedAt < ListTtl) return _models;
        await _listLock.WaitAsync();
        try
        {
            if (!forceRefresh && _models.Count > 0 && DateTime.UtcNow - _listFetchedAt < ListTtl) return _models;
            var list = await FetchModelsFromCliAsync();
            if (list.Count > 0)
            {
                _models = list;
                _listFetchedAt = DateTime.UtcNow;
            }
            return _models;
        }
        finally { _listLock.Release(); }
    }

    private async Task<List<(string, string)>> FetchModelsFromCliAsync()
    {
        var result = new List<(string, string)>();
        try
        {
            var psi = new ProcessStartInfo("antigravity")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("models");
            using var p = Process.Start(psi)!;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var stdout = await p.StandardOutput.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            foreach (var line in stdout.Split('\n'))
            {
                var parts = line.Trim().Split('\t');
                if (parts.Length == 2 && parts[0].Length > 0 && !parts[0].Contains(' '))
                    result.Add((parts[0].Trim(), parts[1].Trim()));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list antigravity models");
        }
        return result;
    }

    /// <summary>Resolves the CLI default (settings.json "model" label) to a model ID, if possible.</summary>
    public async Task<string?> GetCliDefaultModelIdAsync()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "settings.json");
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            if (!doc.RootElement.TryGetProperty("model", out var m) || m.GetString() is not { Length: > 0 } label) return null;
            var models = await GetModelsAsync();
            var id = models.FirstOrDefault(x => x.Label.Equals(label, StringComparison.OrdinalIgnoreCase) || x.Id.Equals(label, StringComparison.OrdinalIgnoreCase)).Id;
            _lastDefaultId = id;
            return id;
        }
        catch { return null; }
    }

    public bool IsUsable(string? model)
    {
        var key = model ?? DefaultKey;
        if (_invalid.ContainsKey(key)) return false;
        var now = DateTime.UtcNow;

        if (_exhausted.TryGetValue(key, out var e))
        {
            if (e.Until > now) return false;
            _exhausted.TryRemove(key, out _);
        }

        // Check group exhaustion (from live /usage quota)
        foreach (var (groupName, gInfo) in _groupExhausted)
        {
            if (gInfo.Until > now)
            {
                if (ModelMatchesGroup(key, groupName)) return false;
                if (key == DefaultKey && _lastDefaultId != null && ModelMatchesGroup(_lastDefaultId, groupName)) return false;
            }
        }

        return true;
    }

    public async Task SyncQuotaFromServiceAsync(bool force = false)
    {
        if (_quotaService == null) return;
        if (!force && DateTime.UtcNow - _lastQuotaSync < QuotaSyncInterval) return;

        try
        {
            var snap = await _quotaService.GetAsync("Antigravity");
            if (snap != null && snap.Status == "ok")
            {
                ApplyQuotaSnapshot(snap);
                _lastQuotaSync = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to sync Antigravity quota");
        }
    }

    public void ApplyQuotaSnapshot(CliQuotaSnapshot snap)
    {
        if (snap.Status != "ok" || snap.Windows.Count == 0) return;

        var now = DateTime.UtcNow;
        var exhaustedGroups = new Dictionary<string, (DateTime Until, string Reason)>(StringComparer.OrdinalIgnoreCase);
        var seenGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var w in snap.Windows)
        {
            var parts = w.Name.Split(" · ", 2);
            var group = parts[0].Trim();
            seenGroups.Add(group);

            if (w.UsedPercent >= 100)
            {
                var until = w.ResetsAt?.UtcDateTime ?? now.Add(DefaultQuotaCooldown);
                if (until > now)
                {
                    if (!exhaustedGroups.TryGetValue(group, out var existing) || until > existing.Until)
                    {
                        exhaustedGroups[group] = (until, $"配额耗尽 ({w.Name} 100% used)");
                    }
                }
            }
        }

        foreach (var (group, info) in exhaustedGroups)
        {
            _groupExhausted[group] = info;
            _logger.LogInformation("Antigravity group '{Group}' quota exhausted until {Until:u} ({Reason})", group, info.Until, info.Reason);
        }

        foreach (var group in seenGroups)
        {
            if (!exhaustedGroups.ContainsKey(group))
            {
                if (_groupExhausted.TryRemove(group, out _))
                {
                    _logger.LogInformation("Antigravity group '{Group}' quota refreshed and is now available", group);
                }
                // Also clear any model-level exhaustion records that belong to this healthy group
                foreach (var k in _exhausted.Keys)
                {
                    if (ModelMatchesGroup(k, group) || (k == DefaultKey && _lastDefaultId != null && ModelMatchesGroup(_lastDefaultId, group)))
                    {
                        _exhausted.TryRemove(k, out _);
                    }
                }
            }
        }
    }

    public static bool ModelMatchesGroup(string model, string groupName)
    {
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(groupName)) return false;
        var m = model.ToLowerInvariant();
        var g = groupName.ToLowerInvariant();

        if (g.Contains("argon"))
        {
            return m.Contains("argon");
        }
        if (g.Contains("claude") || g.Contains("gpt"))
        {
            return m.Contains("claude") || m.Contains("gpt") || m.Contains("opus") || m.Contains("sonnet");
        }
        if (g.Contains("gemini"))
        {
            return !m.Contains("argon") && (m.Contains("gemini") || m.Contains("flash") || m.Contains("pro"));
        }
        return false;
    }

    /// <summary>Classifies a failed run. Returns true if the caller should retry with another model.</summary>
    public bool RecordFailure(string? model, string? stderr, int? exitCode, bool hadOutput)
    {
        var key = model ?? DefaultKey;
        stderr ??= string.Empty;

        if (stderr.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal)
            || stderr.Contains("quota reached", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("\"error_code\":429", StringComparison.Ordinal))
        {
            var until = DateTime.UtcNow + (ParseResetsIn(stderr) ?? DefaultQuotaCooldown);
            MarkExhausted(key, until, "quota");
            _logger.LogWarning("antigravity model '{Model}' quota exhausted until {Until:u}", key == DefaultKey ? "(default)" : key, until);
            return true;
        }
        if (stderr.Contains("not recognized as a known model", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("invalid model selection", StringComparison.OrdinalIgnoreCase))
        {
            _invalid[key] = "rejected by CLI";
            _logger.LogWarning("antigravity model '{Model}' rejected by CLI; skipping it", key);
            return true;
        }
        // Historical failure mode: quota exhaustion exited 0 with no output and no error text.
        if (!hadOutput && (exitCode ?? 0) == 0 && string.IsNullOrWhiteSpace(stderr))
        {
            MarkExhausted(key, DateTime.UtcNow + SilentFailureCooldown, "silent empty response");
            _logger.LogWarning("antigravity model '{Model}' returned nothing (exit 0); treating as soft quota failure", key == DefaultKey ? "(default)" : key);
            return true;
        }
        return false;
    }

    // "default" and its concrete ID are the same quota bucket — mark both.
    private void MarkExhausted(string key, DateTime until, string reason)
    {
        _exhausted[key] = (until, reason);
        var d = _lastDefaultId;
        if (d == null) return;
        if (key == DefaultKey) _exhausted[d] = (until, reason);
        else if (key.Equals(d, StringComparison.OrdinalIgnoreCase)) _exhausted[DefaultKey] = (until, reason);
    }

    /// <summary>
    /// Next model to try after <paramref name="tried"/> failed. Order: AiSettings:AntigravityFallbackModels
    /// (if configured), then the live CLI list order.
    /// </summary>
    public async Task<string?> GetNextCandidateAsync(IEnumerable<string> tried)
    {
        await SyncQuotaFromServiceAsync();
        var triedSet = new HashSet<string>(tried, StringComparer.OrdinalIgnoreCase);
        var defaultId = await GetCliDefaultModelIdAsync();
        // If the default was tried, its concrete ID counts as tried too (and vice versa).
        if (defaultId != null && (triedSet.Contains(DefaultKey) || triedSet.Contains(defaultId)))
        {
            triedSet.Add(defaultId);
            triedSet.Add(DefaultKey);
        }

        var preferred = _config.GetSection("AiSettings:AntigravityFallbackModels").Get<string[]>() ?? Array.Empty<string>();
        var live = (await GetModelsAsync()).Select(m => m.Id);
        foreach (var id in preferred.Concat(live).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (triedSet.Contains(id) || !IsUsable(id)) continue;
            if (defaultId != null && id.Equals(defaultId, StringComparison.OrdinalIgnoreCase) && !IsUsable(DefaultKey)) continue;
            return id;
        }
        return null;
    }

    /// <summary>Pre-flight: if the requested model is already known to be unusable, pick a replacement up front.</summary>
    public async Task<string?> ResolveAsync(string? requested)
    {
        await SyncQuotaFromServiceAsync();
        var key = string.IsNullOrEmpty(requested) ? DefaultKey : requested;
        var defaultId = await GetCliDefaultModelIdAsync();
        if (IsUsable(key))
        {
            if (key != DefaultKey) return requested;
            if (defaultId == null || IsUsable(defaultId)) return null;
        }
        return await GetNextCandidateAsync(new[] { key }) ?? (string.IsNullOrEmpty(requested) ? null : requested);
    }

    public async Task<IReadOnlyList<AntigravityModelInfo>> GetStatusAsync()
    {
        await SyncQuotaFromServiceAsync();
        var now = DateTime.UtcNow;
        return (await GetModelsAsync()).Select(m =>
        {
            if (_invalid.TryGetValue(m.Id, out var r)) return new AntigravityModelInfo(m.Id, m.Label, false, null, r);
            if (_exhausted.TryGetValue(m.Id, out var e) && e.Until > now) return new AntigravityModelInfo(m.Id, m.Label, false, e.Until, e.Reason);
            foreach (var (groupName, gInfo) in _groupExhausted)
            {
                if (gInfo.Until > now && (ModelMatchesGroup(m.Id, groupName) || ModelMatchesGroup(m.Label, groupName)))
                {
                    return new AntigravityModelInfo(m.Id, m.Label, false, gInfo.Until, gInfo.Reason);
                }
            }
            return new AntigravityModelInfo(m.Id, m.Label, true, null, null);
        }).ToList();
    }

    private static TimeSpan? ParseResetsIn(string text)
    {
        var m = Regex.Match(text, @"Resets in ((?:\d+h)?(?:\d+m)?(?:\d+s)?)");
        if (!m.Success || m.Groups[1].Value.Length == 0) return null;
        var s = m.Groups[1].Value;
        int Part(string unit) { var mm = Regex.Match(s, @"(\d+)" + unit); return mm.Success ? int.Parse(mm.Groups[1].Value) : 0; }
        var ts = new TimeSpan(Part("h"), Part("m"), Part("s"));
        return ts > TimeSpan.Zero ? ts : null;
    }
}
