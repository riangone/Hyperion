using System.Diagnostics;

namespace Hyperion.Services.Infrastructure;

/// <summary>
/// Decorator over the real CLI executor: feeds <see cref="ProviderHealthService"/> and degrades to the
/// next provider in <c>AiSettings:Resilience:FallbackChain</c> (default: <c>AiSettings:FallbackProvider</c>)
/// when the requested one is circuit-open, or fails without producing any output.
///
/// Safety rules:
/// - Streams only fall back if nothing has been shown to the user yet (no half-answer from two models).
/// - The ExecutionProfile is passed through unchanged, so a ReadOnly request stays ReadOnly on the fallback.
/// - model/variant are provider-specific and are dropped on fallback.
/// - Cancellation is never counted as a provider failure and never triggers fallback.
/// Antigravity's own per-model fallback (inside CliExecutorService) runs first; this layer is provider-level.
/// </summary>
public class ResilientCliExecutor : ICliExecutor
{
    private readonly ICliExecutor _inner;
    private readonly ProviderHealthService _health;
    private readonly IConfiguration _config;
    private readonly ILogger<ResilientCliExecutor> _logger;
    private readonly ShutdownCoordinator? _shutdown;

    public ResilientCliExecutor(ICliExecutor inner, ProviderHealthService health, IConfiguration config, ILogger<ResilientCliExecutor> logger, ShutdownCoordinator? shutdown = null)
    {
        _shutdown = shutdown;
        _inner = inner;
        _health = health;
        _config = config;
        _logger = logger;
    }

    // A CLI killed because the service is stopping is not a provider failure: don't record it, don't fall back.
    private bool ShuttingDown => _shutdown?.IsShuttingDown == true;

    private bool Enabled => _config.GetValue("AiSettings:Resilience:Enabled", true);
    private bool AnnounceFallback => _config.GetValue("AiSettings:Resilience:AnnounceFallback", true);
    private int MaxFallbacks => Math.Max(0, _config.GetValue("AiSettings:Resilience:MaxFallbacks", 2));
    private string DefaultProvider => _config["AiSettings:DefaultProvider"] ?? "opencode";

    /// <summary>Requested provider first (unless circuit-open), then the configured chain, deduplicated.</summary>
    public IReadOnlyList<string> BuildCandidates(string? requested, string? model = null)
    {
        var primary = string.IsNullOrWhiteSpace(requested) ? DefaultProvider : requested;
        var chain = _config.GetSection("AiSettings:Resilience:FallbackChain").Get<string[]>();
        if (chain == null || chain.Length == 0)
            chain = _config["AiSettings:FallbackProvider"] is { Length: > 0 } fb ? new[] { fb } : Array.Empty<string>();

        var fallbacks = chain
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Where(p => !SameProvider(p, primary))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(_health.IsAvailable)
            .Take(MaxFallbacks)
            .ToList();

        // Circuit open on the primary: skip it — unless caller explicitly specified a concrete model (e.g. Gemini Flash),
        // or nothing else is available, then try it anyway.
        if (!_health.IsAvailable(primary) && fallbacks.Count > 0 && string.IsNullOrEmpty(model)) return fallbacks;
        return new[] { primary }.Concat(fallbacks).ToList();
    }

    private static bool SameProvider(string a, string b)
    {
        static string Canon(string p) => p.Trim().ToLowerInvariant() switch
        {
            "claudecode" => "claude",
            "gemini" => "antigravity",
            var x => x
        };
        return Canon(a) == Canon(b);
    }

    /// <summary>The executor reports failure as text rather than exceptions; recognise its formats.</summary>
    public static bool IsFailureOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return true;
        var t = output.TrimStart();
        return t.StartsWith("[Error:", StringComparison.Ordinal) || t.StartsWith("⚠️ [", StringComparison.Ordinal);
    }

    public async Task<CliResult> ExecuteAsync(string prompt, string provider, string? systemPrompt = null, string? userPrompt = null, string? workingDirectory = null, bool agentMode = false, string? outputFormat = null, string? model = null, string? variant = null, bool thinking = false, Action<string>? onProgress = null, CancellationToken ct = default, ExecutionProfile profile = ExecutionProfile.Workspace)
    {
        if (!Enabled)
            return await _inner.ExecuteAsync(prompt, provider, systemPrompt, userPrompt, workingDirectory, agentMode, outputFormat, model, variant, thinking, onProgress, ct, profile);

        var candidates = BuildCandidates(provider, model);
        CliResult? last = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            var p = candidates[i];
            var isRequested = SameProvider(p, string.IsNullOrWhiteSpace(provider) ? DefaultProvider : provider);
            var sw = Stopwatch.StartNew();
            var result = await _inner.ExecuteAsync(prompt, p, systemPrompt, userPrompt, workingDirectory, agentMode, outputFormat,
                isRequested ? model : null, isRequested ? variant : null, thinking, onProgress, ct, profile);
            ct.ThrowIfCancellationRequested();

            if (!IsFailureOutput(result.Output))
            {
                _health.RecordSuccess(p, sw.Elapsed.TotalMilliseconds);
                if (!isRequested)
                    _logger.LogWarning("Provider fallback: '{Requested}' → '{Used}' succeeded", provider, p);
                return result;
            }
            if (ShuttingDown) return result;

            _health.RecordFailure(p, result.Output, ProviderHealthService.LooksLikeQuota(result.Output));
            last = result;
            if (i + 1 < candidates.Count)
                _logger.LogWarning("Provider '{Provider}' failed ({Reason}); degrading to '{Next}'", p, Trim(result.Output), candidates[i + 1]);
        }
        return last ?? new CliResult($"[Error: 没有可用的 AI 提供方]", provider ?? "", 0, 0, 0);
    }

    public async IAsyncEnumerable<StreamChunk> ExecuteStreamAsync(string prompt, string provider, string? systemPrompt = null, string? userPrompt = null, string? workingDirectory = null, bool agentMode = false, string? outputFormat = null, string? model = null, string? variant = null, bool thinking = false, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default, ExecutionProfile profile = ExecutionProfile.Workspace)
    {
        if (!Enabled)
        {
            await foreach (var c in _inner.ExecuteStreamAsync(prompt, provider, systemPrompt, userPrompt, workingDirectory, agentMode, outputFormat, model, variant, thinking, ct, profile))
                yield return c;
            yield break;
        }

        var requested = string.IsNullOrWhiteSpace(provider) ? DefaultProvider : provider;
        var candidates = BuildCandidates(provider, model);
        StreamChunk? heldError = null;
        string? previousFailure = null;

        for (int i = 0; i < candidates.Count; i++)
        {
            var p = candidates[i];
            var isRequested = SameProvider(p, requested);
            var sw = Stopwatch.StartNew();
            bool shownText = false;
            heldError = null;
            Exception? failure = null;

            if (!isRequested && AnnounceFallback && !agentMode)
            {
                var why = previousFailure != null ? "调用失败" : "暂时不可用";
                yield return new StreamChunk($"> ⚡ `{requested}` {why}，已自动切换到 `{p}`。\n\n", null, 0, 0, 0);
            }

            var e = _inner.ExecuteStreamAsync(prompt, p, systemPrompt, userPrompt, workingDirectory, agentMode, outputFormat,
                isRequested ? model : null, isRequested ? variant : null, thinking, ct, profile).GetAsyncEnumerator(ct);
            try
            {
                while (true)
                {
                    StreamChunk chunk;
                    try
                    {
                        if (!await e.MoveNextAsync()) break;
                        chunk = e.Current;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && !shownText)
                    {
                        failure = ex;
                        break;
                    }

                    if (!shownText && chunk.Text != null)
                    {
                        if (heldError != null)
                        {
                            heldError = heldError with { Text = heldError.Text + chunk.Text };
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(chunk.Text)) continue; // don't commit to this provider on whitespace
                        if (IsFailureOutput(chunk.Text))
                        {
                            heldError = chunk; // executor's error marker ([Error: ...] or ⚠️ [...]) — hold it, maybe fall back
                            continue;
                        }
                        shownText = true;
                    }
                    if (heldError != null) continue;
                    yield return chunk;
                }
            }
            finally
            {
                await e.DisposeAsync();
            }

            ct.ThrowIfCancellationRequested();

            if (shownText)
            {
                _health.RecordSuccess(p, sw.Elapsed.TotalMilliseconds);
                if (!isRequested) _logger.LogWarning("Provider fallback (stream): '{Requested}' → '{Used}' succeeded", requested, p);
                yield break;
            }

            if (ShuttingDown)
            {
                if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                yield break;
            }

            var reason = failure?.Message ?? heldError?.Text ?? "empty response";
            _health.RecordFailure(p, reason, ProviderHealthService.LooksLikeQuota(reason));
            previousFailure = reason;
            if (i + 1 < candidates.Count)
            {
                _logger.LogWarning("Provider '{Provider}' stream failed before any output ({Reason}); degrading to '{Next}'", p, Trim(reason), candidates[i + 1]);
                continue;
            }

            // Last candidate: surface the error the same way the caller expects.
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            if (heldError != null) yield return heldError;
        }
    }

    private static string Trim(string? s) => s == null ? "" : s.Length > 200 ? s[..200] : s;
}
