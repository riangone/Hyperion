using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hyperion.Services.Infrastructure;

/// <summary>One usage window reported by a CLI subscription backend (e.g. Claude "Current week", Codex primary 5h window).</summary>
public sealed record CliQuotaWindow(string Name, double? UsedPercent, DateTimeOffset? ResetsAt = null, string? ResetsText = null, double? UsedCount = null, string? Unit = null);

/// <summary>
/// Quota snapshot fetched from a CLI's subscription backend. Nothing here is recorded by the app itself.
/// Status: ok | error | auth_required | unsupported
/// </summary>
public sealed record CliQuotaSnapshot(
    string Provider,
    string Status,
    string Source,
    IReadOnlyList<CliQuotaWindow> Windows,
    DateTimeOffset FetchedAt,
    string? Plan = null,
    string? Message = null);

/// <summary>
/// Queries remaining quota directly from each subscription CLI's backend via the CLI's own sanctioned interface:
/// - Claude:      `claude -p /usage --output-format json` (built-in slash command, no model call)
/// - Codex:       `codex app-server` JSON-RPC `account/rateLimits/read`
/// - Copilot:     GitHub REST `GET /users/{login}/settings/billing/premium_request/usage` via `gh api` (needs `user` scope)
/// - Antigravity: `antigravity -p /usage --output-format json` (built-in slash command, 0 tokens)
/// OpenCode and local servers expose no quota query interface.
/// </summary>
public class CliQuotaService
{
    private readonly ILogger<CliQuotaService> _logger;
    private readonly IConfiguration _config;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IReadOnlyList<CliQuotaSnapshot>? _cache;
    private DateTimeOffset _cachedAt;

    public CliQuotaService(ILogger<CliQuotaService> logger, IConfiguration config)
    {
        _logger = logger;
        _config = config;
    }

    private TimeSpan CacheTtl => TimeSpan.FromSeconds(Math.Max(30, _config.GetValue<int?>("AiSettings:CliQuota:CacheSeconds") ?? 300));
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);

    public async Task<IReadOnlyList<CliQuotaSnapshot>> GetAllAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && _cache != null && DateTimeOffset.UtcNow - _cachedAt < CacheTtl) return _cache;
        await _lock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _cache != null && DateTimeOffset.UtcNow - _cachedAt < CacheTtl) return _cache;
            var now = DateTimeOffset.UtcNow;
            var tasks = new[]
            {
                SafeFetch("Claude", FetchClaudeAsync, ct),
                SafeFetch("Codex", FetchCodexAsync, ct),
                SafeFetch("Copilot", FetchCopilotAsync, ct),
                SafeFetch("Antigravity", FetchAntigravityAsync, ct),
                SafeFetch("OpenCode", FetchOpenCodeAsync, ct)
            };
            var fetched = (await Task.WhenAll(tasks)).ToList();
            fetched.Add(Unsupported("Dsh", "使用 DeepSeek API Key 按量计费，无固定订阅限额", now));
            fetched.Add(Unsupported("LmStudio", "本地模型，无配额", now));
            fetched.Add(Unsupported("LlamaCpp", "本地模型，无配额", now));
            _cache = fetched;
            _cachedAt = now;
            return fetched;
        }
        finally { _lock.Release(); }
    }

    public async Task<CliQuotaSnapshot?> GetAsync(string provider, CancellationToken ct = default) =>
        (await GetAllAsync(false, ct)).FirstOrDefault(s => s.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase));

    private static CliQuotaSnapshot Unsupported(string provider, string message, DateTimeOffset now) =>
        new(provider, "unsupported", "-", Array.Empty<CliQuotaWindow>(), now, Message: message);

    private async Task<CliQuotaSnapshot> SafeFetch(string provider, Func<CancellationToken, Task<CliQuotaSnapshot>> fetch, CancellationToken ct)
    {
        try { return await fetch(ct); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CLI quota fetch failed for {Provider}", provider);
            return new CliQuotaSnapshot(provider, "error", "-", Array.Empty<CliQuotaWindow>(), DateTimeOffset.UtcNow, Message: ex.Message);
        }
    }

    // ---------------- Claude ----------------

    private async Task<CliQuotaSnapshot> FetchClaudeAsync(CancellationToken ct)
    {
        var (code, stdout, stderr) = await RunAsync("claude", new[] { "-p", "/usage", "--output-format", "json" }, ct);
        const string source = "claude -p /usage";
        if (code != 0 || string.IsNullOrWhiteSpace(stdout))
            return new("Claude", "error", source, Array.Empty<CliQuotaWindow>(), DateTimeOffset.UtcNow, Message: Trim(stderr + stdout));
        string text;
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            text = doc.RootElement.TryGetProperty("result", out var r) ? r.GetString() ?? "" : "";
        }
        catch (JsonException) { text = stdout; }
        return ParseClaudeUsage(text, DateTimeOffset.UtcNow);
    }

    private static readonly Regex ClaudeLine = new(@"^\s*(?<name>[^:\r\n]+?):\s*(?<pct>\d+(?:\.\d+)?)%\s*used(?:(?:[^\r\n]*?·\s*resets\s+(?<reset>[^\r\n]+?))|[^\r\n]*)\s*$", RegexOptions.Multiline | RegexOptions.Compiled);

    public static CliQuotaSnapshot ParseClaudeUsage(string text, DateTimeOffset now)
    {
        var windows = ClaudeLine.Matches(text ?? "")
            .Select(m => new CliQuotaWindow(
                m.Groups["name"].Value.Trim(),
                double.Parse(m.Groups["pct"].Value, CultureInfo.InvariantCulture),
                ResetsText: m.Groups["reset"].Success ? m.Groups["reset"].Value.Trim() : null))
            .ToList();
        if (windows.Count == 0)
        {
            var lower = (text ?? "").ToLowerInvariant();
            var status = lower.Contains("login") || lower.Contains("api key") ? "auth_required" : "error";
            return new("Claude", status, "claude -p /usage", windows, now, Message: Trim(text));
        }
        var plan = (text ?? "").Contains("subscription", StringComparison.OrdinalIgnoreCase) ? "subscription" : null;
        return new("Claude", "ok", "claude -p /usage", windows, now, Plan: plan);
    }

    // ---------------- Codex ----------------

    private async Task<CliQuotaSnapshot> FetchCodexAsync(CancellationToken ct)
    {
        const string source = "codex app-server account/rateLimits/read";
        var psi = NewPsi("codex", new[] { "app-server" });
        psi.RedirectStandardInput = true;
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("failed to start codex");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CommandTimeout);
        try
        {
            var stdin = p.StandardInput;
            await stdin.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"hyperion\",\"version\":\"1.0\"}}}");
            await stdin.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"initialized\"}");
            await stdin.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"account/rateLimits/read\"}");
            await stdin.FlushAsync(cts.Token);

            while (await p.StandardOutput.ReadLineAsync(cts.Token) is { } line)
            {
                if (!line.TrimStart().StartsWith('{')) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || id.GetInt32() != 2) continue;
                if (root.TryGetProperty("error", out var err))
                {
                    var msg = err.TryGetProperty("message", out var m) ? m.GetString() ?? "" : err.ToString();
                    var status = msg.Contains("401") || msg.Contains("auth", StringComparison.OrdinalIgnoreCase) ? "auth_required" : "error";
                    return new("Codex", status, source, Array.Empty<CliQuotaWindow>(), DateTimeOffset.UtcNow,
                        Message: status == "auth_required" ? "Codex 登录凭据失效，请在服务器上运行 `codex login` 重新登录。" + Trim(msg, 200) : Trim(msg));
                }
                return root.TryGetProperty("result", out var result)
                    ? ParseCodexRateLimits(result, DateTimeOffset.UtcNow)
                    : new("Codex", "error", source, Array.Empty<CliQuotaWindow>(), DateTimeOffset.UtcNow, Message: "empty response");
            }
            return new("Codex", "error", source, Array.Empty<CliQuotaWindow>(), DateTimeOffset.UtcNow, Message: "codex app-server closed without response");
        }
        finally
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* ignore */ }
        }
    }

    public static CliQuotaSnapshot ParseCodexRateLimits(JsonElement result, DateTimeOffset now)
    {
        const string source = "codex app-server account/rateLimits/read";
        var windows = new List<CliQuotaWindow>();
        string? plan = null;

        void AddSnapshot(JsonElement snap, string? bucketLabel)
        {
            if (plan == null && snap.TryGetProperty("planType", out var pt) && pt.ValueKind == JsonValueKind.String) plan = pt.GetString();
            var label = bucketLabel;
            if (snap.TryGetProperty("limitName", out var ln) && ln.ValueKind == JsonValueKind.String) label = ln.GetString();
            foreach (var key in new[] { "primary", "secondary" })
            {
                if (!snap.TryGetProperty(key, out var w) || w.ValueKind != JsonValueKind.Object) continue;
                double? used = w.TryGetProperty("usedPercent", out var up) && up.ValueKind == JsonValueKind.Number ? up.GetDouble() : null;
                DateTimeOffset? resets = w.TryGetProperty("resetsAt", out var ra) && ra.ValueKind == JsonValueKind.Number ? DateTimeOffset.FromUnixTimeSeconds(ra.GetInt64()) : null;
                long? mins = w.TryGetProperty("windowDurationMins", out var wd) && wd.ValueKind == JsonValueKind.Number ? wd.GetInt64() : null;
                var span = mins switch { null => key, >= 1440 when mins % 1440 == 0 => $"{mins / 1440}d", >= 60 when mins % 60 == 0 => $"{mins / 60}h", _ => $"{mins}m" };
                windows.Add(new CliQuotaWindow(string.IsNullOrEmpty(label) ? span : $"{label} · {span}", used, resets));
            }
        }

        if (result.TryGetProperty("rateLimitsByLimitId", out var byId) && byId.ValueKind == JsonValueKind.Object && byId.EnumerateObject().Any())
        {
            foreach (var b in byId.EnumerateObject()) AddSnapshot(b.Value, b.Name);
        }
        else if (result.TryGetProperty("rateLimits", out var rl) && rl.ValueKind == JsonValueKind.Object)
        {
            AddSnapshot(rl, null);
        }

        return windows.Count == 0
            ? new("Codex", "error", source, windows, now, plan, "后台未返回任何限额窗口")
            : new("Codex", "ok", source, windows, now, plan);
    }

    // ---------------- Copilot ----------------

    private async Task<CliQuotaSnapshot> FetchCopilotAsync(CancellationToken ct)
    {
        const string source = "gh api billing/premium_request/usage";
        var (c1, login, e1) = await RunAsync("gh", new[] { "api", "user", "--jq", ".login" }, ct);
        login = login.Trim();
        if (c1 != 0 || string.IsNullOrEmpty(login))
            return new("Copilot", "auth_required", source, Array.Empty<CliQuotaWindow>(), DateTimeOffset.UtcNow, Message: "gh 未登录：" + Trim(e1, 200));

        var (code, stdout, stderr) = await RunAsync("gh", new[] { "api", $"/users/{login}/settings/billing/premium_request/usage" }, ct);
        if (code != 0)
        {
            var all = stderr + stdout;
            var needsScope = all.Contains("\"user\" scope") || all.Contains("404");
            return new("Copilot", needsScope ? "auth_required" : "error", source, Array.Empty<CliQuotaWindow>(), DateTimeOffset.UtcNow,
                Message: needsScope ? "gh token 缺少 user scope，请在服务器上运行 `gh auth refresh -h github.com -s user`。" : Trim(all));
        }
        using var doc = JsonDocument.Parse(stdout);
        return ParseCopilotPremiumUsage(doc.RootElement, _config.GetValue<int?>("AiSettings:CliQuota:CopilotMonthlyPremiumRequests"), DateTimeOffset.UtcNow);
    }

    /// <summary>Parses the GitHub billing premium request usage report (current month, per model).</summary>
    public static CliQuotaSnapshot ParseCopilotPremiumUsage(JsonElement root, int? monthlyAllowance, DateTimeOffset now)
    {
        const string source = "gh api billing/premium_request/usage";
        var windows = new List<CliQuotaWindow>();
        double total = 0;
        if (root.TryGetProperty("usageItems", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in items.EnumerateArray()
                         .Select(i => (Model: i.TryGetProperty("model", out var m) ? m.GetString() ?? "unknown" : "unknown",
                                       Qty: i.TryGetProperty("grossQuantity", out var q) && q.ValueKind == JsonValueKind.Number ? q.GetDouble() : 0))
                         .GroupBy(x => x.Model))
            {
                var qty = g.Sum(x => x.Qty);
                total += qty;
                windows.Add(new CliQuotaWindow(g.Key, null, UsedCount: qty, Unit: "premium requests"));
            }
        }
        var nextMonth = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
        double? pct = monthlyAllowance is > 0 ? Math.Round(total / monthlyAllowance.Value * 100, 1) : null;
        windows.Insert(0, new CliQuotaWindow("本月 Premium Requests（合计）", pct, nextMonth, UsedCount: total, Unit: monthlyAllowance is > 0 ? $"/ {monthlyAllowance} requests" : "requests"));
        return new("Copilot", "ok", source, windows, now);
    }

    // ---------------- Antigravity ----------------

    private async Task<CliQuotaSnapshot> FetchAntigravityAsync(CancellationToken ct)
    {
        const string source = "antigravity -p /usage";
        var (code, stdout, stderr) = await RunAsync("antigravity", new[] { "-p", "/usage", "--output-format", "json", "--print-timeout", "40s" }, ct);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            var msg = Trim(stderr + stdout);
            var status = msg.Contains("login", StringComparison.OrdinalIgnoreCase) || msg.Contains("auth", StringComparison.OrdinalIgnoreCase)
                ? "auth_required" : "error";
            return new("Antigravity", status, source, Array.Empty<CliQuotaWindow>(), DateTimeOffset.UtcNow, Message: msg);
        }
        return ParseAntigravityUsage(stdout, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Parses `antigravity -p "/usage" --output-format json` command output into quota windows per group and bucket.
    /// </summary>
    public static CliQuotaSnapshot ParseAntigravityUsage(string stdout, DateTimeOffset now)
    {
        const string source = "antigravity -p /usage";
        try
        {
            var text = (stdout ?? "").Trim();
            int start = text.IndexOf('{');
            int end = text.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                text = text.Substring(start, end - start + 1);
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("status", out var st) && st.GetString() != "SUCCESS")
            {
                var msg = root.TryGetProperty("response", out var r) ? r.GetString() : "CLI returned non-success status";
                return new("Antigravity", "error", source, Array.Empty<CliQuotaWindow>(), now, Message: msg);
            }

            if (!root.TryGetProperty("command", out var cmd) || !cmd.TryGetProperty("data", out var data))
            {
                return new("Antigravity", "error", source, Array.Empty<CliQuotaWindow>(), now, Message: "Missing command data in antigravity response");
            }

            var windows = new List<CliQuotaWindow>();
            if (data.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
            {
                foreach (var group in groups.EnumerateArray())
                {
                    var groupName = group.TryGetProperty("name", out var gn) ? gn.GetString() ?? "" : "";
                    if (group.TryGetProperty("buckets", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var bucket in buckets.EnumerateArray())
                        {
                            var window = bucket.TryGetProperty("window", out var w) ? w.GetString() ?? "" : "";
                            var windowLabel = window switch
                            {
                                "weekly" => "Weekly",
                                "5h" => "5h",
                                _ => window
                            };
                            var name = string.IsNullOrEmpty(groupName) ? windowLabel : $"{groupName} · {windowLabel}";

                            double? usedPct = null;
                            if (bucket.TryGetProperty("remaining_fraction", out var rf) && rf.ValueKind == JsonValueKind.Number)
                            {
                                var rem = rf.GetDouble();
                                usedPct = Math.Round(Math.Clamp(1.0 - rem, 0.0, 1.0) * 100.0, 1);
                            }

                            DateTimeOffset? resetsAt = null;
                            if (bucket.TryGetProperty("reset_time", out var rt) && rt.ValueKind == JsonValueKind.String &&
                                DateTimeOffset.TryParse(rt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedReset))
                            {
                                resetsAt = parsedReset;
                            }

                            windows.Add(new CliQuotaWindow(name, usedPct, resetsAt));
                        }
                    }
                }
            }

            if (windows.Count == 0)
            {
                return new("Antigravity", "error", source, windows, now, Message: "No quota buckets returned");
            }

            return new("Antigravity", "ok", source, windows, now);
        }
        catch (Exception ex)
        {
            return new("Antigravity", "error", source, Array.Empty<CliQuotaWindow>(), now, Message: $"Failed to parse antigravity usage: {ex.Message}");
        }
    }

    // ---------------- OpenCode ----------------

    public record OpenCodeLogStatus(bool IsExhausted, DateTimeOffset? Timestamp, string? ErrorMessage);

    private async Task<CliQuotaSnapshot> FetchOpenCodeAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var logPath = Path.Combine(home, ".local", "share", "opencode", "log", "opencode.log");

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var hasOpencode = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(p => File.Exists(Path.Combine(p, "opencode")));
        if (!hasOpencode)
        {
            return Unsupported("OpenCode", "未在 PATH 中找到 opencode 可执行文件", now);
        }

        // Log entries are only corroborating evidence: they can be hours old and can mention the
        // error text in unrelated commands. The live probe decides availability.
        var model = _config["AiSettings:OpenCodeDefaultModel"] ?? "opencode/deepseek-v4.1-flash-free";
        var probeSeconds = Math.Clamp(_config.GetValue<int?>("AiSettings:CliQuota:OpenCodeProbeSeconds") ?? 20, 3, 60);
        const string source = "opencode run probe";
        (int Code, string Stdout, string Stderr) probe;
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(probeSeconds));
            probe = await RunAsync("opencode", new[] { "run", "--archived", "-m", model, "Reply with exactly: OK" }, probeCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new("OpenCode", "error", source, Array.Empty<CliQuotaWindow>(), now,
                Plan: "OpenCode Zen (免费匿名层)", Message: "opencode 探针失败：" + Trim(ex.Message));
        }

        var output = probe.Stdout + "\n" + probe.Stderr;
        if (probe.Code == 0 && !string.IsNullOrWhiteSpace(probe.Stdout))
        {
            return new CliQuotaSnapshot("OpenCode", "ok", source,
                new[] { new CliQuotaWindow("免费模型配额 (Free Tier)", 0.0, ResetsText: "探针成功 (Zen 免费层)") },
                now, Plan: "OpenCode Zen (免费匿名层)");
        }

        if (IsFreeUsageLimitError(output))
        {
            var ts = ParseTimestamp(output) ?? ParseOpenCodeLog(logPath, now).Timestamp ?? now;
            return BuildOpenCodeSnapshot(true, ts, now, "Free usage limit reached (opencode 探针)");
        }

        return new CliQuotaSnapshot("OpenCode", "error", source,
            Array.Empty<CliQuotaWindow>(), now, Plan: "OpenCode Zen (免费匿名层)",
            Message: "opencode 探针未返回结果：" + Trim(output));
    }

    private static bool IsFreeUsageLimitError(string? text) =>
        text?.Contains("Free usage limit reached", StringComparison.OrdinalIgnoreCase) == true;

    public static DateTimeOffset? ParseTimestamp(string text)
    {
        var match = Regex.Match(text ?? "", @"timestamp=([^\s""\]]+)");
        return match.Success && DateTimeOffset.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
    }

    public static OpenCodeLogStatus ParseOpenCodeLogContent(string logText, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(logText))
            return new OpenCodeLogStatus(false, null, null);

        // Only real CLI error lines count. The log also contains INFO lines from shell commands
        // (including diagnostics that quote this very error text) and stale errors from previous days.
        var lines = logText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (!IsFreeUsageLimitError(line)) continue;
            if (!line.Contains("level=ERROR", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("level=WARN", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("QuotaExceeded", StringComparison.OrdinalIgnoreCase)) continue;

            var ts = ParseTimestamp(line);
            if (ts == null || now - ts.Value >= TimeSpan.FromHours(24)) continue;

            return new OpenCodeLogStatus(true, ts, "Free usage limit reached. Free models work in OpenCode (https://opencode.ai); subscribe to OpenCode Go to keep going: https://opencode.ai/go");
        }

        return new OpenCodeLogStatus(false, null, null);
    }

    public static OpenCodeLogStatus ParseOpenCodeLog(string logPath, DateTimeOffset now)
    {
        if (!File.Exists(logPath))
            return new OpenCodeLogStatus(false, null, null);

        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            const int bufferSize = 64 * 1024;
            var length = fs.Length;
            var bytesToRead = (int)Math.Min(length, bufferSize);
            fs.Seek(-bytesToRead, SeekOrigin.End);
            var buffer = new byte[bytesToRead];
            var read = fs.Read(buffer, 0, bytesToRead);
            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
            return ParseOpenCodeLogContent(text, now);
        }
        catch
        {
            return new OpenCodeLogStatus(false, null, null);
        }
    }

    public static CliQuotaSnapshot BuildOpenCodeSnapshot(bool isExhausted, DateTimeOffset? errorTime, DateTimeOffset now, string? errorMsg = null)
    {
        const string source = "opencode log & probe";
        const string plan = "OpenCode Zen (免费匿名层)";
        if (isExhausted)
        {
            var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
            var timeStr = errorTime.HasValue 
                ? $" (于 {TimeZoneInfo.ConvertTime(errorTime.Value, tokyo):MM-dd HH:mm} 触发)" 
                : "";
            var windows = new List<CliQuotaWindow>
            {
                new CliQuotaWindow("免费模型配额 (Free Tier)", 100.0, ResetsText: $"已达上限{timeStr}")
            };
            return new CliQuotaSnapshot(
                "OpenCode",
                "exhausted",
                source,
                windows,
                now,
                Plan: plan,
                Message: "免费配额已用完 (Free usage limit reached)。请订阅 OpenCode Go 或等待限额重置。"
            );
        }
        else
        {
            var windows = new List<CliQuotaWindow>
            {
                new CliQuotaWindow("免费模型配额 (Free Tier)", 0.0, ResetsText: "正常可用 (Zen 免费层)")
            };
            return new CliQuotaSnapshot(
                "OpenCode",
                "ok",
                source,
                windows,
                now,
                Plan: plan
            );
        }
    }

    // ---------------- helpers ----------------

    private static ProcessStartInfo NewPsi(string file, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath()
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string file, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = NewPsi(file, args);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"failed to start {file}");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CommandTimeout);
        try
        {
            var outTask = p.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = p.StandardError.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, await outTask, await errTask);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* ignore */ }
            return (-1, "", $"{file} timed out");
        }
    }

    private static string Trim(string? s, int max = 400)
    {
        s = (s ?? "").Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }
}
