using System.Collections.Concurrent;

namespace AiChatApp.Services.Infrastructure;

public enum ProviderHealthState { Healthy, Degraded, Down }

public record ProviderHealthSnapshot(
    string Provider,
    ProviderHealthState State,
    int ConsecutiveFailures,
    DateTime? LastSuccessUtc,
    DateTime? LastFailureUtc,
    string? LastError,
    DateTime? CooldownUntilUtc,
    bool? ProbeOk,
    string? ProbeDetail,
    DateTime? ProbedAtUtc,
    double? AvgLatencyMs);

/// <summary>
/// Per-provider circuit breaker fed by real traffic (passive) and cheap probes (active, see
/// ProviderHealthProbeService). No LLM call is ever made just to probe — that would burn quota.
///
/// Closed → (FailureThreshold consecutive failures, or one quota failure) → Open for a cooldown →
/// Half-open: the next request is allowed through; success closes, failure re-opens.
/// </summary>
public class ProviderHealthService
{
    private readonly IConfiguration _config;
    private readonly Func<DateTime> _now;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Entry
    {
        public readonly object Lock = new();
        public int ConsecutiveFailures;
        public DateTime? LastSuccess, LastFailure, CooldownUntil, ProbedAt;
        public string? LastError, ProbeDetail;
        public bool? ProbeOk;
        public double? AvgLatencyMs;
    }

    public ProviderHealthService(IConfiguration config, Func<DateTime>? clock = null)
    {
        _config = config;
        _now = clock ?? (() => DateTime.UtcNow);
    }

    public int FailureThreshold => Math.Max(1, _config.GetValue("AiSettings:Resilience:FailureThreshold", 3));
    public TimeSpan Cooldown => TimeSpan.FromSeconds(_config.GetValue("AiSettings:Resilience:CooldownSeconds", 300));
    public TimeSpan QuotaCooldown => TimeSpan.FromSeconds(_config.GetValue("AiSettings:Resilience:QuotaCooldownSeconds", 900));

    private Entry Get(string provider) => _entries.GetOrAdd(Normalize(provider), _ => new Entry());
    public static string Normalize(string provider) => provider.Trim().ToLowerInvariant();

    public void RecordSuccess(string provider, double latencyMs)
    {
        var e = Get(provider);
        lock (e.Lock)
        {
            e.ConsecutiveFailures = 0;
            e.CooldownUntil = null;
            e.LastSuccess = _now();
            e.AvgLatencyMs = e.AvgLatencyMs is { } avg ? avg * 0.8 + latencyMs * 0.2 : latencyMs;
        }
    }

    public void RecordFailure(string provider, string? reason, bool quota = false)
    {
        var e = Get(provider);
        lock (e.Lock)
        {
            e.ConsecutiveFailures++;
            e.LastFailure = _now();
            e.LastError = reason is { Length: > 300 } ? reason[..300] : reason;
            if (quota) e.CooldownUntil = _now() + QuotaCooldown;
            else if (e.ConsecutiveFailures >= FailureThreshold) e.CooldownUntil = _now() + Cooldown;
        }
    }

    /// <summary>Active probe result. A failed probe (binary missing / HTTP endpoint down) opens the circuit until the next good probe.</summary>
    public void RecordProbe(string provider, bool ok, string? detail)
    {
        var e = Get(provider);
        lock (e.Lock)
        {
            e.ProbeOk = ok;
            e.ProbeDetail = detail;
            e.ProbedAt = _now();
        }
    }

    /// <summary>False while the circuit is open or the last probe failed. Unknown providers are available.</summary>
    public bool IsAvailable(string provider)
    {
        if (!_entries.TryGetValue(Normalize(provider), out var e)) return true;
        lock (e.Lock)
        {
            if (e.ProbeOk == false) return false;
            return e.CooldownUntil is not { } until || _now() >= until;
        }
    }

    public ProviderHealthSnapshot Snapshot(string provider)
    {
        var e = Get(provider);
        lock (e.Lock)
        {
            var open = e.ProbeOk == false || (e.CooldownUntil is { } u && _now() < u);
            var state = open ? ProviderHealthState.Down
                : e.ConsecutiveFailures > 0 ? ProviderHealthState.Degraded
                : ProviderHealthState.Healthy;
            return new ProviderHealthSnapshot(Normalize(provider), state, e.ConsecutiveFailures, e.LastSuccess, e.LastFailure,
                e.LastError, open ? e.CooldownUntil : null, e.ProbeOk, e.ProbeDetail, e.ProbedAt, e.AvgLatencyMs);
        }
    }

    public IReadOnlyList<ProviderHealthSnapshot> SnapshotAll() =>
        _entries.Keys.OrderBy(k => k).Select(Snapshot).ToList();

    /// <summary>Heuristic: does this CLI output / error text indicate quota or rate limiting?</summary>
    public static bool LooksLikeQuota(string? text) =>
        !string.IsNullOrEmpty(text) && (
            text.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal) ||
            text.Contains("429", StringComparison.Ordinal) ||
            text.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("rate_limit", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("usage limit", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("配额", StringComparison.Ordinal));
}
