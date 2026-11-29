using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using AiChatApp.Models;
using AiChatApp.Options;
using Microsoft.Extensions.Options;
using AiChatApp.Services.Infrastructure.Parsing;
using AiChatApp.Services.Infrastructure.Adapters;

namespace AiChatApp.Services.Infrastructure;

public record CliResult(string Output, string Model, int PromptTokens, int CompletionTokens, int TotalTokens);

public record StreamChunk(string? Text, string? Model, int PromptTokens, int CompletionTokens, int TotalTokens);

/// <summary>
/// The capability tier a CLI subprocess runs at. This — not the IsCodeModificationRequest regex —
/// is the actual security boundary for non-admin users: a ReadOnly process is launched without the
/// provider's auto-approve / bypass-sandbox flags, so even if the model decides to write files, the
/// underlying CLI refuses. See SetupProcessInfo for the per-provider flag mapping.
/// </summary>
public enum ExecutionProfile
{
    /// Non-privileged (non-admin chat): read-only / plan mode. The CLI must not mutate the filesystem.
    ReadOnly,
    /// Admin project work / background agents: full tool access within the working directory.
    Workspace,
    /// Explicit privileged operations. Same capability as Workspace today; kept distinct for future policy.
    Privileged
}

public interface ICliExecutor
{
    Task<CliResult> ExecuteAsync(string prompt, string provider, string? systemPrompt = null, string? userPrompt = null, string? workingDirectory = null, bool agentMode = false, string? outputFormat = null, string? model = null, string? variant = null, bool thinking = false, Action<string>? onProgress = null, CancellationToken ct = default, ExecutionProfile profile = ExecutionProfile.Workspace);
    IAsyncEnumerable<StreamChunk> ExecuteStreamAsync(string prompt, string provider, string? systemPrompt = null, string? userPrompt = null, string? workingDirectory = null, bool agentMode = false, string? outputFormat = null, string? model = null, string? variant = null, bool thinking = false, CancellationToken ct = default, ExecutionProfile profile = ExecutionProfile.Workspace);
}

public class CliExecutorService : ICliExecutor, IDisposable
{
    private readonly ILogger<CliExecutorService> _logger;
    private readonly IConfiguration _config;
    private readonly OpenAiCompatibleProviderRegistry? _openAiProviders;
    private readonly CliSettings _cliSettings;
    private readonly SemaphoreSlim _processGate;
    // Capped below _processGate's size so background work can never occupy every slot and starve chat.
    private readonly SemaphoreSlim _backgroundGate;

    // Pre-warmed processes: started but stdin not yet written, ready for the next request.
    // Key = "{provider}_{workingDir}_{outputFormat}_{model}"
    private readonly ConcurrentDictionary<string, WarmEntry> _warmPool = new();
    private readonly Timer _reaper;

    private sealed record WarmEntry(Process Process, DateTime CreatedAt);

    private readonly IEnumerable<ICliOutputParser> _parsers;
    private readonly IEnumerable<IProviderAdapter> _adapters;
    private readonly AntigravityModelRegistry? _agModels;
    private readonly ShutdownCoordinator? _shutdown;
    private bool ShuttingDown => _shutdown?.IsShuttingDown == true;
    private const int MaxAntigravityModelAttempts = 6;

    private static bool IsAntigravity(string? provider) => provider?.ToLowerInvariant() is "antigravity" or "gemini";

    /// <summary>Thrown when an antigravity model is quota-exhausted / rejected, so the caller can try the next model.</summary>
    private sealed class AntigravityModelUnavailableException(string? model, string? reason)
        : Exception(reason ?? "model unavailable")
    {
        public string? Model { get; } = model;
    }

    /// <summary>Per-attempt state shared between ExecuteStreamAsync's fallback loop and a single stream run.</summary>
    private sealed class StreamAttempt
    {
        public bool Retry { get; set; }
        public string? Error { get; set; }
    }

    public CliExecutorService(
        ILogger<CliExecutorService> logger,
        IConfiguration config,
        IServiceProvider serviceProvider,
        IOptions<CliSettings> cliSettings,
        IEnumerable<ICliOutputParser> parsers,
        IEnumerable<IProviderAdapter>? adapters = null)
    {
        _logger = logger;
        _config = config;
        _cliSettings = cliSettings.Value;
        _processGate = new SemaphoreSlim(_cliSettings.MaxConcurrentProcesses, _cliSettings.MaxConcurrentProcesses);
        var backgroundLimit = Math.Clamp(_cliSettings.MaxConcurrentBackgroundProcesses, 1, Math.Max(1, _cliSettings.MaxConcurrentProcesses - 1));
        _backgroundGate = new SemaphoreSlim(backgroundLimit, backgroundLimit);
        _reaper = new Timer(ReapWarmPool, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
        try { _openAiProviders = serviceProvider.GetService<OpenAiCompatibleProviderRegistry>(); } catch (Exception ex) { _logger.LogDebug(ex, "OpenAiCompatibleProviderRegistry not registered"); }
        _agModels = serviceProvider.GetService<AntigravityModelRegistry>();
        _shutdown = serviceProvider.GetService<ShutdownCoordinator>();

        var parserList = parsers?.ToList() ?? new List<ICliOutputParser>();
        if (!parserList.Any())
        {
            parserList.Add(new ClaudeCliOutputParser());
            parserList.Add(new OpencodeCliOutputParser());
            parserList.Add(new DshCliOutputParser());
            parserList.Add(new GeminiCliOutputParser());
            parserList.Add(new GenericFallbackCliOutputParser());
        }
        _parsers = parserList;

        var adapterList = adapters?.ToList() ?? new List<IProviderAdapter>();
        if (!adapterList.Any())
        {
            adapterList.Add(new CodexProviderAdapter());
            adapterList.Add(new OpenCodeProviderAdapter());
            adapterList.Add(new DshProviderAdapter(_config));
            adapterList.Add(new ClaudeProviderAdapter());
            adapterList.Add(new CopilotProviderAdapter());
            adapterList.Add(new AntigravityProviderAdapter());
            adapterList.Add(new GenericFallbackProviderAdapter());
        }
        _adapters = adapterList;
    }

    private string DefaultProvider => _config["AiSettings:DefaultProvider"] ?? "opencode";
    private string FallbackProvider => _config["AiSettings:FallbackProvider"] ?? "opencode";

    private static bool IsTemporaryDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var normalized = path.Replace('\\', '/').ToLowerInvariant();
        return normalized.Contains("/.worktrees/") || normalized.Contains("/tmp/") || normalized.Contains("/temp/");
    }

    private class ActivityTimeRef
    {
        public DateTime Value { get; set; } = DateTime.UtcNow;
        public DateTime StartedAt { get; } = DateTime.UtcNow;
        public volatile bool HasOutput;
        public volatile string? KillReason;
    }

    /// <summary>Background work takes a background slot first (always in that order, so no deadlock), then a process slot.</summary>
    private async Task<bool> AcquireProcessSlotAsync(CancellationToken ct)
    {
        var background = CliWorkload.IsBackground;
        if (background) await _backgroundGate.WaitAsync(ct);
        try
        {
            await _processGate.WaitAsync(ct);
        }
        catch
        {
            if (background) _backgroundGate.Release();
            throw;
        }
        return background;
    }

    private void ReleaseProcessSlot(bool background)
    {
        _processGate.Release();
        if (background) _backgroundGate.Release();
    }

    /// <summary>
    /// Some CLI versions hang silently on a fatal error: opencode 1.19.5 on "Free usage limit reached" writes nothing
    /// and never exits. Only enable per provider via AiSettings:FirstOutputTimeoutSeconds:{provider} — CLIs in buffered
    /// JSON mode are legitimately silent until they finish, so this must not apply to them.
    /// </summary>
    private int? GetFirstOutputTimeoutSeconds(string? provider)
    {
        var seconds = _config.GetValue<int?>($"AiSettings:FirstOutputTimeoutSeconds:{provider?.ToLowerInvariant()}");
        return seconds > 0 ? seconds : null;
    }

    private static bool FirstOutputOverdue(ActivityTimeRef activity, int? firstOutputTimeoutSeconds) =>
        firstOutputTimeoutSeconds is { } limit && !activity.HasOutput && (DateTime.UtcNow - activity.StartedAt).TotalSeconds > limit;

    private static readonly AsyncLocal<string?> _currentExecutionId = new();
    private static readonly ConcurrentDictionary<string, (string? ParentId, Action RefreshActivity)> _activeExecutions = new();

    // Inactivity timeout (resets on any stdout/stderr activity, see activityRef/refresh below), not a
    // total-duration cap. agentMode (cooperate DAG stages, harness pipelines) legitimately goes quiet
    // for longer between tool calls than a single interactive chat turn, so it gets a longer allowance.
    private int GetTimeoutSeconds(string? provider, bool agentMode = false)
    {
        var targetProvider = provider?.ToLowerInvariant();
        int baseTimeout = int.TryParse(_config["AiSettings:TimeoutSeconds"], out var defaultTimeout) ? defaultTimeout : 300;
        bool isCliProvider = targetProvider is "opencode" or "dsh" or "deepseek-dsh" or "claudecode" or "claude" or "antigravity" or "gemini" or "copilot" or "codex";
        if (agentMode)
        {
            if (int.TryParse(_config["AiSettings:AgentTimeoutSeconds"], out var agentTimeout)) return agentTimeout;
            return 3600;
        }
        if (isCliProvider)
        {
            if (int.TryParse(_config["AiSettings:ChatTimeoutSeconds"] ?? _config["AiSettings:OpencodeTimeoutSeconds"], out var chatTimeout)) return chatTimeout;
            return 1200;
        }
        return baseTimeout;
    }

    // Only stdin-based providers can be pre-warmed; arg-based ones need the prompt at spawn time.
    // claude/claudecode also need the system prompt at spawn time (via --system-prompt), so they can't be pre-warmed either.
    private static bool SupportsPreWarm(string normalizedProvider) =>
        normalizedProvider != "opencode" && normalizedProvider != "dsh" && normalizedProvider != "deepseek-dsh" &&
        normalizedProvider != "copilot" &&
        normalizedProvider != "antigravity" && normalizedProvider != "gemini" &&
        normalizedProvider != "claude" && normalizedProvider != "claudecode";

    private Process? ClaimWarmProcess(string key)
    {
        if (!_warmPool.TryRemove(key, out var entry)) return null;
        if (!entry.Process.HasExited) return entry.Process;
        entry.Process.Dispose();
        return null;
    }

    private void ReapWarmPool(object? state)
    {
        var ttl = TimeSpan.FromSeconds(_cliSettings.WarmProcessTtlSeconds);
        var now = DateTime.UtcNow;
        foreach (var kvp in _warmPool)
        {
            if (now - kvp.Value.CreatedAt > ttl)
            {
                if (_warmPool.TryRemove(kvp.Key, out var entry))
                {
                    try { entry.Process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill warm process during cleanup"); }
                    entry.Process.Dispose();
                }
            }
        }
    }

    private void SchedulePreWarm(string key, string provider, string? workingDirectory, string? outputFormat, bool agentMode, string? model = null, string? variant = null, bool thinking = false, ExecutionProfile profile = ExecutionProfile.Workspace)
    {
        if (_warmPool.Count >= _cliSettings.PreWarmPoolSize) return;

        _ = Task.Run(() =>
        {
            try
            {
                var psi = SetupProcessInfo(provider, workingDirectory, outputFormat: outputFormat, agentMode: agentMode, persistent: false, model: model, variant: variant, thinking: thinking, profile: profile);
                var p = new Process { StartInfo = psi };
                if (!p.Start()) { p.Dispose(); return; }
                var entry = new WarmEntry(p, DateTime.UtcNow);
                if (!_warmPool.TryAdd(key, entry))
                {
                    // Slot already taken by a concurrent pre-warm — discard this one.
                    try { p.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill redundant warm process"); }
                    p.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Pre-warm failed for {Provider}", provider);
            }
        });
    }

    public async Task<CliResult> ExecuteAsync(string prompt, string provider, string? systemPrompt = null, string? userPrompt = null, string? workingDirectory = null, bool agentMode = false, string? outputFormat = null, string? model = null, string? variant = null, bool thinking = false, Action<string>? onProgress = null, CancellationToken ct = default, ExecutionProfile profile = ExecutionProfile.Workspace)
    {
        if (_openAiProviders != null && _openAiProviders.TryGet(provider, out var openAiProvider) && openAiProvider != null)
        {
            return await openAiProvider.ChatAsync(prompt, systemPrompt ?? "", model ?? "", thinking, ct);
        }

        var backgroundSlot = await AcquireProcessSlotAsync(ct);
        try
        {
            var effectiveProvider = provider ?? DefaultProvider;
            CliResult result;
            try
            {
                if (IsAntigravity(effectiveProvider) && _agModels != null)
                {
                    var tried = new List<string>();
                    var current = await _agModels.ResolveAsync(model);
                    if (current != model) tried.Add(model ?? AntigravityModelRegistry.DefaultKey);
                    string? lastError = null;
                    for (int attempt = 0; attempt < MaxAntigravityModelAttempts; attempt++)
                    {
                        try
                        {
                            result = await ExecuteSingleShotAsync(prompt, effectiveProvider, systemPrompt, userPrompt, workingDirectory, agentMode, outputFormat, current, variant, thinking, onProgress, ct, profile);
                            if (current != model && !string.IsNullOrEmpty(current)) result = result with { Model = current };
                            return result;
                        }
                        catch (AntigravityModelUnavailableException ex)
                        {
                            lastError = ex.Message;
                            tried.Add(current ?? AntigravityModelRegistry.DefaultKey);
                            var next = await _agModels.GetNextCandidateAsync(tried);
                            if (next == null) break;
                            _logger.LogWarning("antigravity model '{From}' unavailable ({Reason}); falling back to '{To}'", current ?? "(default)", ex.Message, next);
                            current = next;
                        }
                    }
                    return new CliResult($"[Error: antigravity 所有可用模型均失败（配额耗尽或不可用）: {lastError}]", effectiveProvider, 0, 0, 0);
                }
                result = await ExecuteSingleShotAsync(prompt, effectiveProvider, systemPrompt, userPrompt, workingDirectory, agentMode, outputFormat, model, variant, thinking, onProgress, ct, profile);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Provider {Provider} execution failed. No fallback — returning error.", provider);
                return new CliResult($"[Error: {provider} 执行失败: {ex.Message}]", provider ?? "", 0, 0, 0);
            }

            return result;
        }
        finally
        {
            ReleaseProcessSlot(backgroundSlot);
        }
    }

    public async IAsyncEnumerable<StreamChunk> ExecuteStreamAsync(string prompt, string provider, string? systemPrompt = null, string? userPrompt = null, string? workingDirectory = null, bool agentMode = false, string? outputFormat = null, string? model = null, string? variant = null, bool thinking = false, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default, ExecutionProfile profile = ExecutionProfile.Workspace)
    {
        if (_openAiProviders != null && _openAiProviders.TryGet(provider, out var openAiProvider) && openAiProvider != null)
        {
            await foreach (var chunk in openAiProvider.GetResponseStreamAsync(prompt, systemPrompt ?? "", model ?? "", thinking, ct))
                yield return chunk;
            yield break;
        }

        if (!IsAntigravity(provider ?? DefaultProvider) || _agModels == null)
        {
            await foreach (var c in ExecuteStreamOnceAsync(prompt, provider, systemPrompt, userPrompt, workingDirectory, agentMode, outputFormat, model, variant, thinking, null, ct, profile))
                yield return c;
            yield break;
        }

        // antigravity: on quota exhaustion (detected only when nothing was streamed yet), retry with the next model.
        var tried = new List<string>();
        var current = await _agModels.ResolveAsync(model);
        if (current != model) tried.Add(model ?? AntigravityModelRegistry.DefaultKey);
        string? lastError = null;
        for (int i = 0; i < MaxAntigravityModelAttempts; i++)
        {
            var state = new StreamAttempt();
            var label = current != model ? current : null;
            await foreach (var c in ExecuteStreamOnceAsync(prompt, provider, systemPrompt, userPrompt, workingDirectory, agentMode, outputFormat, current, variant, thinking, state, ct, profile))
                yield return label != null && c.Model == null ? c with { Model = label } : c;
            if (!state.Retry) yield break;

            lastError = state.Error;
            tried.Add(current ?? AntigravityModelRegistry.DefaultKey);
            var next = await _agModels.GetNextCandidateAsync(tried);
            if (next == null) break;
            _logger.LogWarning("antigravity model '{From}' unavailable ({Reason}); falling back to '{To}' (stream)", current ?? "(default)", state.Error, next);
            current = next;
        }
        yield return new StreamChunk($"⚠️ [antigravity] 所有可用模型均失败（配额耗尽或不可用）: {lastError}", null, 0, 0, 0);
    }

    private async IAsyncEnumerable<StreamChunk> ExecuteStreamOnceAsync(string prompt, string? provider, string? systemPrompt, string? userPrompt, string? workingDirectory, bool agentMode, string? outputFormat, string? model, string? variant, bool thinking, StreamAttempt? attempt, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct, ExecutionProfile profile)
    {
        var backgroundSlot = await AcquireProcessSlotAsync(ct);
        try
        {

        var targetProvider = (provider ?? DefaultProvider).ToLowerInvariant();
        var useJsonStreaming = targetProvider is "claude" or "claudecode" or "copilot" or "codex" or "opencode" or "dsh" or "deepseek-dsh";

        var format = outputFormat ?? (useJsonStreaming ? "stream-json" : null);
        var isClaudeCli = targetProvider == "claude" || targetProvider == "claudecode";
        var processInfo = SetupProcessInfo(provider ?? DefaultProvider, workingDirectory, format, agentMode: agentMode, persistent: false, model: model, variant: variant, thinking: thinking, systemPrompt: isClaudeCli ? systemPrompt : null, profile: profile);

        // --- Track parent-child execution relationship ---
        var executionId = Guid.NewGuid().ToString();
        var parentId = Environment.GetEnvironmentVariable("CLI_EXECUTION_ID") ?? _currentExecutionId.Value;
        var oldExecutionId = _currentExecutionId.Value;
        _currentExecutionId.Value = executionId;
        processInfo.EnvironmentVariables["CLI_EXECUTION_ID"] = executionId;

        var activityRef = new ActivityTimeRef { Value = DateTime.UtcNow };
        Action refresh = null!;
        refresh = () =>
        {
            activityRef.Value = DateTime.UtcNow;
            if (!string.IsNullOrEmpty(parentId) && _activeExecutions.TryGetValue(parentId, out var parentEntry))
            {
                parentEntry.RefreshActivity();
            }
        };

        _activeExecutions.TryAdd(executionId, (parentId, refresh));
        // -------------------------------------------------

        string inputToStdin = isClaudeCli || string.IsNullOrEmpty(systemPrompt)
            ? prompt
            : $"{systemPrompt}\n\n{prompt}";

        if (targetProvider == "copilot" || targetProvider == "antigravity" || targetProvider == "gemini")
        {
            processInfo.ArgumentList.Add("-p");
            processInfo.ArgumentList.Add(inputToStdin);
            inputToStdin = string.Empty;
        }

        var warmKey = $"{targetProvider}_{workingDirectory ?? "default"}_{format ?? "raw"}_{model ?? ""}_{profile}";
        var warm = SupportsPreWarm(targetProvider) && !IsTemporaryDirectory(workingDirectory) ? ClaimWarmProcess(warmKey) : null;

        Process process;
        try
        {
            if (warm != null)
            {
                _logger.LogDebug("Stream: using pre-warmed process for {Provider}", targetProvider);
                process = warm;
            }
            else
            {
                process = new Process { StartInfo = processInfo };
                if (!process.Start())
                {
                    process.Dispose();
                    _activeExecutions.TryRemove(executionId, out _);
                    yield break;
                }
            }
        }
        finally
        {
            // Restore AsyncLocal to prevent context leak during stream consumption
            _currentExecutionId.Value = oldExecutionId;
        }

        using var ctRegistration = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill process on cancellation"); }
        });
        // Service stopping: end the CLI now so the reply is saved as "interrupted" (ShutdownCoordinator) before exit.
        using var shutdownRegistration = _shutdown?.ShutdownToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill process on shutdown"); }
        });

        // Kick off the next pre-warm immediately so it's ready for the following request.
        if (SupportsPreWarm(targetProvider) && !IsTemporaryDirectory(workingDirectory))
            SchedulePreWarm(warmKey, provider ?? DefaultProvider, workingDirectory, format, agentMode, model, variant, thinking, profile);

        if (!string.IsNullOrEmpty(inputToStdin))
        {
            await process.StandardInput.WriteAsync(inputToStdin);
            process.StandardInput.Close();
        }

        var timeoutSeconds = GetTimeoutSeconds(provider, agentMode);
        var timeoutMs = timeoutSeconds * 1000;
        var firstOutputTimeoutSeconds = GetFirstOutputTimeoutSeconds(targetProvider);

        // CRITICAL: StandardError is redirected (see SetupProcessInfo) but nobody was reading it here.
        // Once the child's stderr pipe buffer fills (~64KB on Linux) — e.g. from opencode's verbose
        // tool-call/permission logging on a broad, multi-file agentic task — the child blocks on its
        // next stderr write and the whole process freezes silently: stdout stops forever with no
        // exception, no error surfaced, indistinguishable from "never responds". Drain it continuously
        // so the pipe never backs up.
        var stderrTail = new StringBuilder();
        bool anyOutput = false;
        var stderrDrainTask = Task.Run(async () =>
        {
            try
            {
                string? errLine;
                while ((errLine = await process.StandardError.ReadLineAsync()) != null)
                {
                    refresh(); // stderr chatter (e.g. tool/permission logs) still counts as activity
                    if (!string.IsNullOrWhiteSpace(errLine))
                    {
                        activityRef.HasOutput = true;
                        _logger.LogDebug("[{Provider} stderr] {Line}", provider, errLine);
                        lock (stderrTail)
                        {
                            stderrTail.AppendLine(errLine);
                            if (stderrTail.Length > 8000) stderrTail.Remove(0, stderrTail.Length - 8000);
                        }
                    }
                }
            }
            catch { /* process disposed/exited concurrently — safe to ignore */ }
        });

        using var cts = new CancellationTokenSource();
        var monitorTask = Task.Run(async () =>
        {
            try
            {
                while (!process.HasExited && !cts.Token.IsCancellationRequested)
                {
                    if (FirstOutputOverdue(activityRef, firstOutputTimeoutSeconds))
                    {
                        _logger.LogWarning("Stream process {Provider} produced no output within {Seconds}s; killing it.", provider, firstOutputTimeoutSeconds);
                        activityRef.KillReason = $"CLI produced no output within {firstOutputTimeoutSeconds}s.";
                        try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill silent process"); }
                        break;
                    }
                    var elapsed = (DateTime.UtcNow - activityRef.Value).TotalMilliseconds;
                    if (elapsed > timeoutMs)
                    {
                        _logger.LogWarning("Stream process {Provider} timed out after {TimeoutSeconds}s due to inactivity.", provider, timeoutSeconds);
                        try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill timed out process"); }
                        break;
                    }
                    await Task.Delay(1000, cts.Token);
                }
            }
            catch (TaskCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in stream timeout monitor for {Provider}", provider);
            }
        });

        try
        {
            string? extractedModel = null;
            int pt = 0, completionTokens = 0, tt = 0;

            if (useJsonStreaming)
            {
                bool hasDeltaContent = false;

                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    activityRef.HasOutput = true;
                    refresh(); // Heartbeat extension
                    bool isDeltaHandled = false;
                    bool skipLine = false;

                    var chunksToYield = new List<StreamChunk>();
                    try
                    {
                        var jsonObjects = JsonUtils.ExtractAllJsonObjects(line);
                        foreach (var jsonText in jsonObjects)
                        {
                            using var doc = JsonDocument.Parse(jsonText);
                            var root = doc.RootElement;

                            string? currentChunk = null;
                            bool shouldYieldCurrent = false;

                            if (root.TryGetProperty("type", out var typePropCheck))
                            {
                                var eventType = typePropCheck.GetString();

                                if (eventType == "user")
                                {
                                    skipLine = true;
                                }
                                else if (eventType == "content_block_delta" || eventType == "text_delta")
                                {
                                    if (root.TryGetProperty("delta", out var deltaProp) &&
                                        deltaProp.TryGetProperty("text", out var deltaTextProp))
                                    {
                                        var deltaText = deltaTextProp.GetString();
                                        if (!string.IsNullOrEmpty(deltaText))
                                        {
                                            currentChunk = deltaText;
                                            shouldYieldCurrent = true;
                                            hasDeltaContent = true;
                                        }
                                    }
                                    isDeltaHandled = true;
                                }
                                else if (hasDeltaContent && (eventType == "result" || eventType == "assistant.message" || eventType == "final"))
                                {
                                    string? ignored = null;
                                    if (TryParseJsonElement(root, ref ignored, ref extractedModel, ref pt, ref completionTokens, ref tt, targetProvider, isIncremental: false))
                                        shouldYieldCurrent = true;
                                    isDeltaHandled = true;
                                }
                            }

                            if (!skipLine && !isDeltaHandled)
                            {
                                if (TryParseJsonElement(root, ref currentChunk, ref extractedModel, ref pt, ref completionTokens, ref tt, targetProvider, isIncremental: false))
                                {
                                    if (!string.IsNullOrEmpty(currentChunk)) hasDeltaContent = true;
                                    shouldYieldCurrent = true;
                                }
                            }
                            
                            if (shouldYieldCurrent)
                            {
                                chunksToYield.Add(new StreamChunk(currentChunk, extractedModel, pt, completionTokens, tt));
                            }
                        }
                    }
                    catch (JsonException) { }

                    foreach (var c in chunksToYield)
                    {
                        if (!string.IsNullOrWhiteSpace(c.Text)) anyOutput = true;
                        yield return c;
                    }
                }
            }
            else
            {
                var buffer = new char[64];
                int read;
                while ((read = await process.StandardOutput.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    refresh(); // Heartbeat extension
                    var text = new string(buffer, 0, read);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        anyOutput = true;
                        activityRef.HasOutput = true;
                    }
                    yield return new StreamChunk(text, null, 0, 0, 0);
                }
            }

            // Surface CLI failures (quota 429, auth, bad flags) instead of silently ending with an empty reply.
            if (!anyOutput)
            {
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception ex) { _logger.LogTrace(ex, "WaitForExit timed out"); }
                try { await stderrDrainTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception ex) { _logger.LogTrace(ex, "stderrDrain wait timed out"); }
                string errText;
                lock (stderrTail) errText = stderrTail.ToString();
                int? exitCode = null;
                try { if (process.HasExited) exitCode = process.ExitCode; } catch (Exception ex) { _logger.LogTrace(ex, "Could not read exit code"); }
                var msg = activityRef.KillReason ?? ExtractCliErrorMessage(errText);
                if (ShuttingDown)
                {
                    // killed by shutdown: not a CLI/model failure, nothing to report
                }
                else if (attempt != null && _agModels != null && _agModels.RecordFailure(model, errText, exitCode, hadOutput: false))
                {
                    attempt.Retry = true;
                    attempt.Error = msg ?? "empty response";
                }
                else if (msg != null || (exitCode.HasValue && exitCode.Value != 0))
                {
                    _logger.LogWarning("CLI ({Provider}) stream ended with no output. exit={ExitCode} stderr tail: {Stderr}", provider, exitCode, errText.Length > 2000 ? errText[^2000..] : errText);
                    yield return new StreamChunk($"⚠️ [{provider}] {msg ?? $"CLI exited with code {exitCode} and no output."}", null, 0, 0, 0);
                }
            }
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Process kill failed in stream finally"); }
            try { await process.WaitForExitAsync(); } catch (Exception ex) { _logger.LogTrace(ex, "WaitForExit failed in stream finally"); }
            cts.Cancel();
            try { await monitorTask; } catch (Exception ex) { _logger.LogTrace(ex, "MonitorTask failed in stream finally"); }
            try { await stderrDrainTask; } catch (Exception ex) { _logger.LogTrace(ex, "StderrDrainTask failed in stream finally"); }
            process.Dispose();
            _activeExecutions.TryRemove(executionId, out _);
        }
        }
        finally
        {
            ReleaseProcessSlot(backgroundSlot);
        }
    }

    private async Task<CliResult> ExecuteSingleShotAsync(string prompt, string provider, string? systemPrompt, string? userPrompt, string? workingDirectory, bool agentMode, string? outputFormat = null, string? model = null, string? variant = null, bool thinking = false, Action<string>? onProgress = null, CancellationToken ct = default, ExecutionProfile profile = ExecutionProfile.Workspace)
    {
        var targetProvider = provider.ToLowerInvariant();
        var effectiveFormat = outputFormat ?? "json";
        var warmKey = $"{targetProvider}_{workingDirectory ?? "default"}_{effectiveFormat}_{model ?? ""}_{profile}";

        var isClaudeCli = targetProvider == "claude" || targetProvider == "claudecode";
        var processInfo = SetupProcessInfo(provider, workingDirectory, outputFormat: outputFormat, agentMode: agentMode, persistent: false, model: model, variant: variant, thinking: thinking, systemPrompt: isClaudeCli ? systemPrompt : null, profile: profile);
        // No "System: .../User: ..." role labels here — antigravity/opencode/copilot/codex have no
        // dedicated system-prompt flag (unlike claude's --system-prompt above), so the persona text
        // has to travel in the same blob as the user prompt anyway. Keep it unlabeled so it doesn't
        // read as a spoofed protocol message, matching ExecuteStreamAsync's format below.
        string inputToStdin = isClaudeCli || string.IsNullOrEmpty(systemPrompt) ? prompt : $"{systemPrompt}\n\n{prompt}";

        // --- Track parent-child execution relationship ---
        var executionId = Guid.NewGuid().ToString();
        var parentId = Environment.GetEnvironmentVariable("CLI_EXECUTION_ID") ?? _currentExecutionId.Value;
        var oldExecutionId = _currentExecutionId.Value;
        _currentExecutionId.Value = executionId;
        processInfo.EnvironmentVariables["CLI_EXECUTION_ID"] = executionId;

        var activityRef = new ActivityTimeRef { Value = DateTime.UtcNow };
        Action refresh = null!;
        refresh = () =>
        {
            activityRef.Value = DateTime.UtcNow;
            if (!string.IsNullOrEmpty(parentId) && _activeExecutions.TryGetValue(parentId, out var parentEntry))
            {
                parentEntry.RefreshActivity();
            }
        };

        _activeExecutions.TryAdd(executionId, (parentId, refresh));
        // -------------------------------------------------

        if (targetProvider == "copilot" || targetProvider == "antigravity" || targetProvider == "gemini")
        {
            processInfo.ArgumentList.Add("-p");
            processInfo.ArgumentList.Add(inputToStdin);
            inputToStdin = string.Empty;
        }

        var warm = SupportsPreWarm(targetProvider) && !IsTemporaryDirectory(workingDirectory) ? ClaimWarmProcess(warmKey) : null;
        Process process;

        try
        {
            if (warm != null)
            {
                _logger.LogDebug("Using pre-warmed process for {Provider}", provider);
                process = warm;
            }
            else
            {
                process = new Process { StartInfo = processInfo };
                process.Start();
            }
        }
        finally
        {
            _currentExecutionId.Value = oldExecutionId;
        }

        using var ctRegistration = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill process on cancellation"); }
        });
        // Service stopping: end the CLI now so the reply is saved as "interrupted" (ShutdownCoordinator) before exit.
        using var shutdownRegistration = _shutdown?.ShutdownToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill process on shutdown"); }
        });

        // Kick off the next pre-warm immediately — overlaps with the current AI response time.
        if (SupportsPreWarm(targetProvider) && !IsTemporaryDirectory(workingDirectory))
            SchedulePreWarm(warmKey, provider, workingDirectory, effectiveFormat, agentMode, model, variant, thinking, profile);

        if (!string.IsNullOrEmpty(inputToStdin))
        {
            using var sw = process.StandardInput;
            await sw.WriteAsync(inputToStdin);
            sw.Close();
        }
        else
        {
            process.StandardInput.Close();
        }

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();
        var timeoutSeconds = GetTimeoutSeconds(provider, agentMode);
        var timeoutMs = timeoutSeconds * 1000;
        var firstOutputTimeoutSeconds = GetFirstOutputTimeoutSeconds(targetProvider);

        process.OutputDataReceived += (sender, e) =>
        {
            if (e.Data != null)
            {
                if (!string.IsNullOrWhiteSpace(e.Data)) activityRef.HasOutput = true;
                lock (stdoutBuilder)
                {
                    stdoutBuilder.AppendLine(e.Data);
                }
                refresh(); // Heartbeat extension
                onProgress?.Invoke(e.Data);
            }
        };

        process.ErrorDataReceived += (sender, e) =>
        {
            if (e.Data != null)
            {
                if (!string.IsNullOrWhiteSpace(e.Data)) activityRef.HasOutput = true;
                lock (stderrBuilder)
                {
                    stderrBuilder.AppendLine(e.Data);
                }
                refresh(); // Heartbeat extension
                onProgress?.Invoke(e.Data);
            }
        };

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            while (!process.HasExited)
            {
                if (ct.IsCancellationRequested)
                {
                    try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill cancelled single-shot process"); }
                    ct.ThrowIfCancellationRequested();
                }
                if (FirstOutputOverdue(activityRef, firstOutputTimeoutSeconds))
                {
                    try { process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill silent single-shot process"); }
                    throw new TimeoutException($"CLI process ({provider}) produced no output within {firstOutputTimeoutSeconds}s.");
                }
                var elapsedSinceLastActivity = (DateTime.UtcNow - activityRef.Value).TotalMilliseconds;
                if (elapsedSinceLastActivity > timeoutMs)
                {
                    try { process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill timed out single-shot process"); }
                    throw new TimeoutException($"CLI process ({provider}) timed out due to inactivity.");
                }
                await Task.Delay(500, ct);
            }

            process.WaitForExit();

            var output = stdoutBuilder.ToString();
            var stderr = stderrBuilder.ToString();

            var result = ParseCliOutput(output, stderr, provider, systemPrompt, userPrompt);
            if (IsAntigravity(targetProvider) && _agModels != null)
            {
                var hadOutput = !string.IsNullOrWhiteSpace(result.Output);
                if (!ShuttingDown && (!hadOutput || process.ExitCode != 0) && _agModels.RecordFailure(model, stderr, process.ExitCode, hadOutput))
                    throw new AntigravityModelUnavailableException(model, ExtractCliErrorMessage(stderr) ?? "empty response");
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill process on cancellation"); }
            throw;
        }
        finally
        {
            process.Dispose();
            _activeExecutions.TryRemove(executionId, out _);
        }
    }

    internal ProcessStartInfo SetupProcessInfo(string provider, string? workingDirectory, string? outputFormat = null, bool agentMode = false, bool persistent = false, string? model = null, string? variant = null, bool thinking = false, string? systemPrompt = null, ExecutionProfile profile = ExecutionProfile.Workspace)
    {
        var launchContext = new ProviderLaunchContext(
            provider,
            workingDirectory,
            outputFormat,
            agentMode,
            persistent,
            model,
            variant,
            thinking,
            systemPrompt,
            profile,
            DefaultProvider
        );

        return ResolveAdapter(provider).CreateProcessStartInfo(launchContext);
    }

    /// <summary>
    /// Specific adapter for <paramref name="provider"/>; otherwise the adapter for DefaultProvider
    /// (legacy behavior: unknown providers launched the default CLI, with that CLI's flags);
    /// GenericFallback only when neither matches. Generic is excluded from the first two passes
    /// because its CanHandle is always true and would otherwise win by DI registration order.
    /// </summary>
    internal IProviderAdapter ResolveAdapter(string provider)
    {
        var specific = _adapters.Where(a => a is not GenericFallbackProviderAdapter).ToList();
        return specific.FirstOrDefault(a => a.CanHandle(provider))
            ?? specific.FirstOrDefault(a => a.CanHandle(DefaultProvider))
            ?? _adapters.OfType<GenericFallbackProviderAdapter>().FirstOrDefault()
            ?? new GenericFallbackProviderAdapter();
    }

    /// <summary>Pulls a human-readable error from CLI stderr (e.g. antigravity "AGY_ERROR: {...}" / "error: ...").</summary>
    private static string? ExtractCliErrorMessage(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return null;
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var l in lines.Reverse())
        {
            if (l.StartsWith("AGY_ERROR:", StringComparison.Ordinal))
            {
                try
                {
                    using var doc = JsonDocument.Parse(l["AGY_ERROR:".Length..].Trim());
                    if (doc.RootElement.TryGetProperty("short_error", out var se) && se.GetString() is { Length: > 0 } t) return t;
                }
                catch (JsonException) { }
            }
        }
        foreach (var l in lines.Reverse())
        {
            if (l.StartsWith("error:", StringComparison.OrdinalIgnoreCase) || l.StartsWith("Error:", StringComparison.Ordinal)
                || l.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal) || l.Contains("quota", StringComparison.OrdinalIgnoreCase))
                return l.Length > 500 ? l[..500] : l;
        }
        return null;
    }

    private CliResult ParseCliOutput(string output, string stderr, string provider, string? systemPrompt, string? userPrompt)
    {
        if (string.IsNullOrWhiteSpace(output)) return new CliResult(string.Empty, provider, 0, 0, 0);

        string? finalContent = null;
        string? finalModel = null;
        int totalPt = 0, totalCt = 0, totalTt = 0;
        bool foundAnyJson = false;

        // Strategy 1: Try parsing the whole output as a single JSON object (common case)
        try
        {
            var trimmedOutput = output.Trim();
            if (trimmedOutput.StartsWith("{") && trimmedOutput.EndsWith("}"))
            {
                using var doc = JsonDocument.Parse(trimmedOutput);
                if (TryParseJsonElement(doc.RootElement, ref finalContent, ref finalModel, ref totalPt, ref totalCt, ref totalTt, provider, isIncremental: true))
                {
                    foundAnyJson = true;
                }
            }
        }
        catch (JsonException) { }

        // Strategy 2: Extract all JSON objects (handles mixed text/JSON output)
        if (!foundAnyJson)
        {
            var allJsonObjects = JsonUtils.ExtractAllJsonObjects(output);
            foreach (var jsonText in allJsonObjects)
            {
                try
                {
                    using var doc = JsonDocument.Parse(jsonText);
                    if (TryParseJsonElement(doc.RootElement, ref finalContent, ref finalModel, ref totalPt, ref totalCt, ref totalTt, provider, isIncremental: true))
                      foundAnyJson = true;
                }
                catch (JsonException) { }
            }
        }

        if (!foundAnyJson)
        {
            // Fallback for non-standard formats or cases where ExtractAllJsonObjects might have missed something
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var jsonText = JsonUtils.ExtractJson(line);
                if (string.IsNullOrEmpty(jsonText) || jsonText == "{}") continue;
                try
                {
                    using var doc = JsonDocument.Parse(jsonText);
                    if (TryParseJsonElement(doc.RootElement, ref finalContent, ref finalModel, ref totalPt, ref totalCt, ref totalTt, provider, isIncremental: true))
                        foundAnyJson = true;
                }
                catch (JsonException) { }
            }
        }

        if (totalTt == 0 && (totalPt > 0 || totalCt > 0)) totalTt = totalPt + totalCt;

        string? displayContent = finalContent;
        if (string.IsNullOrEmpty(displayContent))
        {
            var trimmedOutput = output.Trim();
            bool isStrictJson = (trimmedOutput.StartsWith('{') && trimmedOutput.EndsWith('}')) ||
                                (trimmedOutput.StartsWith('[') && trimmedOutput.EndsWith(']'));
            displayContent = (isStrictJson && foundAnyJson)
                ? "[Error: Could not extract content from AI response]"
                : trimmedOutput;
            if (!string.IsNullOrWhiteSpace(stderr))
            {
                _logger.LogWarning("CLI ({Provider}) produced no extractable content. stderr tail: {StderrTail}", provider, stderr.Length > 2000 ? stderr[^2000..] : stderr);
                if (string.IsNullOrWhiteSpace(displayContent) && ExtractCliErrorMessage(stderr) is { } errMsg)
                    displayContent = $"⚠️ [{provider}] {errMsg}";
            }
        }

        var cleanedOutput = CleanResponse(displayContent ?? string.Empty, systemPrompt, userPrompt);
        return new CliResult(cleanedOutput, finalModel ?? provider, totalPt, totalCt, totalTt);
    }

    private bool TryParseJsonElement(JsonElement root, ref string? content, ref string? model, ref int pt, ref int ct, ref int tt, string provider, bool isIncremental = false)
    {
        var parser = _parsers.FirstOrDefault(p => p.CanHandle(provider)) 
                     ?? _parsers.First(p => p is GenericFallbackCliOutputParser);
        CliParseResult result;
        try
        {
            result = parser.Parse(root, isIncremental);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("requires an element of type 'Object'", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug(ex, "Skipping non-object JSON element from {Provider}", provider);
            return false;
        }
        
        // 診断: プロバイダー別のイベント列（型と文字数）を残す。2026-11-19 の dsh「final 再送による二重化」
        // のような事故は、この記録があれば journalctl から即座に特定できる（本文は出さない）。
        if (_logger.IsEnabled(LogLevel.Debug) && root.ValueKind == JsonValueKind.Object)
        {
            var evtType = root.TryGetProperty("type", out var et) && et.ValueKind == JsonValueKind.String ? et.GetString() : "(no-type)";
            var textLen = root.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String ? tx.GetString()!.Length : 0;
            _logger.LogDebug("CLI event [{Provider}] type={EventType} textLen={TextLen} contentLen={ContentLen}", provider, evtType, textLen, content?.Length ?? 0);
        }

        if (result.Text != null) content = (content ?? "") + result.Text;
        if (result.Model != null) model = result.Model;
        if (result.PromptTokens.HasValue) pt = isIncremental ? pt + result.PromptTokens.Value : result.PromptTokens.Value;
        if (result.CompletionTokens.HasValue) ct = isIncremental ? ct + result.CompletionTokens.Value : result.CompletionTokens.Value;
        if (result.TotalTokens.HasValue) tt = isIncremental ? tt + result.TotalTokens.Value : result.TotalTokens.Value;
        
        return result.FoundSomething || result.Text != null || result.Model != null || result.PromptTokens.HasValue;
    }

    private string CleanResponse(string text, string? systemPrompt, string? userPrompt)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var timeout = TimeSpan.FromSeconds(1);
        text = Regex.Replace(text, @"<(thinking|thought|thought_process)>.*?</\1>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase, timeout);
        text = Regex.Replace(text, @"<(thinking|thought|thought_process)>.*", "", RegexOptions.Singleline | RegexOptions.IgnoreCase, timeout);
        text = Regex.Replace(text, @"(^(Thought|Thinking|Reasoning):.*?\n\n)", "", RegexOptions.Singleline | RegexOptions.IgnoreCase, timeout);
        text = Regex.Replace(text, @"\n\n(Thought|Thinking|Reasoning):.*?\n\n", "\n\n", RegexOptions.Singleline | RegexOptions.IgnoreCase, timeout);
        text = Regex.Replace(text, @"(Thought|Thinking|Reasoning):.*?$", "", RegexOptions.Singleline | RegexOptions.IgnoreCase, timeout);
        
        // 过滤 antigravity cli 生成的工作总结/サマリー/Summary (bold + --- separator format)
        text = Regex.Replace(text, @"\n---\s*\n\*\*(工作总结|工作サマリー|工作概要|Summary of Work|Task Summary|Work Summary|Summary)\*\*：?[\s\S]*$", "", RegexOptions.IgnoreCase, timeout);
        // Heading format: "### 工作总结" (no --- separator)
        text = Regex.Replace(text, @"\n+#{1,4}\s*(工作总结|工作サマリー|工作概要|Summary of Work|Task Summary|Work Summary|Summary)\s*\n[\s\S]*$", "", RegexOptions.IgnoreCase, timeout);
        return text.Trim();
    }

    public void Dispose()
    {
        _reaper.Dispose();
        foreach (var entry in _warmPool.Values)
        {
            try { entry.Process.Kill(true); } catch (Exception ex) { _logger.LogTrace(ex, "Failed to kill process on dispose"); }
            entry.Process.Dispose();
        }
        _warmPool.Clear();
        _processGate.Dispose();
    }
}
