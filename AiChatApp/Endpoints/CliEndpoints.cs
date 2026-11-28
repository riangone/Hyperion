using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net;
using AiChatApp.Services.Infrastructure;
using AiChatApp.Models;

namespace AiChatApp.Endpoints;

public static class CliEndpoints
{
    public static void MapCliEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/cli").RequireAuthorization("AdminOnly");

        group.MapGet("/sessions", (IConfiguration config) => {
            var sessions = new List<dynamic>();
            
            var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            // 1. Antigravity
            var antigravityPath = config["CliPaths:Antigravity"] ?? config["CliPaths:Gemini"] ?? Path.Combine(homeDir, ".gemini", "tmp", "ai-chat-app", "chats");
            if (Directory.Exists(antigravityPath)) {
                sessions.AddRange(Directory.GetFiles(antigravityPath, "session-*.json")
                    .Select(f => new FileInfo(f))
                    .Select(f => new { Source = "Antigravity", Name = f.Name, Time = f.LastWriteTime, Path = f.FullName }));
            }

            // 2. Claude
            var claudePath = config["CliPaths:Claude"] ?? Path.Combine(homeDir, ".cache", "claude-cli-nodejs");
            if (Directory.Exists(claudePath)) {
                sessions.AddRange(Directory.GetFiles(claudePath, "*.jsonl")
                    .Select(f => new FileInfo(f))
                    .Select(f => new { Source = "Claude", Name = f.Name, Time = f.LastWriteTime, Path = f.FullName }));
            }

            // 3. Codex
            var codexHistory = config["CliPaths:Codex"] ?? Path.Combine(homeDir, ".codex", "history.jsonl");
            if (File.Exists(codexHistory)) {
                sessions.Add(new { Source = "Codex", Name = "history.jsonl", Time = new FileInfo(codexHistory).LastWriteTime, Path = codexHistory });
            }

            // 4. Copilot
            var copilotPath = config["CliPaths:Copilot"] ?? Path.Combine(homeDir, ".copilot", "logs");
            if (Directory.Exists(copilotPath)) {
                sessions.AddRange(Directory.GetFiles(copilotPath, "*.log")
                    .Select(f => new FileInfo(f))
                    .Select(f => new { Source = "Copilot", Name = f.Name, Time = f.LastWriteTime, Path = f.FullName }));
            }

            var sorted = sessions.OrderByDescending(s => s.Time).Take(50).ToList();

            return Results.Content(string.Concat(sorted.Select(s => {
                var badgeColor = s.Source switch {
                    "Antigravity" => "badge-primary",
                    "Claude" => "badge-secondary",
                    "Codex" => "badge-accent",
                    "Copilot" => "badge-info",
                    _ => "badge-ghost"
                };
                return $@"
                <div class='flex items-center group w-full mb-1'>
                    <button onclick='loadCliSession(""{s.Source}"", ""{s.Path.Replace("\\", "\\\\").Replace("\"", "&quot;")}"")'
                            class='btn btn-ghost btn-sm flex-1 justify-start overflow-hidden text-ellipsis whitespace-nowrap font-normal text-xs'>
                        <span class='badge {badgeColor} badge-xs mr-2 opacity-70'>{s.Source}</span>
                        {s.Time:MM/dd HH:mm}
                    </button>
                </div>";
            })), "text/html");
        });

        group.MapGet("/load", (string source, string path) => {
            if (!File.Exists(path)) return Results.NotFound();

            var htmlBuilder = new StringBuilder();
            htmlBuilder.Append("<div id='chat-box' class='flex-1 overflow-y-auto p-4 md:p-6 space-y-8 custom-scrollbar'>");
            htmlBuilder.Append($@"<div class='alert alert-info shadow-sm mb-4'><svg xmlns='http://www.w3.org/2000/svg' fill='none' viewBox='0 0 24 24' class='stroke-current shrink-0 w-6 h-6'><path stroke-linecap='round' stroke-linejoin='round' stroke-width='2' d='M13 16h-1v-4h-1m1-4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z'></path></svg><span>Viewing {source} Session (Read-Only)</span></div>");

            if (source == "Antigravity" || source == "Gemini") {
                var json = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(json);
                var messages = doc.RootElement.GetProperty("messages");
                foreach (var msg in messages.EnumerateArray()) {
                    var type = msg.GetProperty("type").GetString();
                    var isAi = type == "gemini" || type == "antigravity";
                    string content = isAi ? (msg.GetProperty("content").GetString() ?? "") : 
                        string.Join("\n", msg.GetProperty("content").EnumerateArray().Select(c => c.GetProperty("text").GetString()));
                    htmlBuilder.Append(HtmlUtils.RenderMessage(new Message { Content = content, IsAi = isAi }));
                }
            } 
            else if (source == "Claude" || source == "Codex") {
                var lines = File.ReadLines(path).TakeLast(100);
                foreach (var line in lines) {
                    try {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        string? text = null;

                        if (source == "Codex" && root.TryGetProperty("text", out var t)) {
                            text = t.GetString();
                        } else if (source == "Claude") {
                            if (root.TryGetProperty("content", out var c)) text = c.GetString();
                            else if (root.TryGetProperty("debug", out var d)) text = $"[Debug] {d.GetString()}";
                        }

                        if (!string.IsNullOrEmpty(text)) {
                            htmlBuilder.Append(HtmlUtils.RenderMessage(new Message { Content = text, IsAi = false }));
                        }
                    } catch (Exception) { /* Non-JSON or malformed log line, ignore */ }
                }
            }
            else {
                htmlBuilder.Append("<p class='p-4 opacity-50'>Log format parsing for this source is coming soon. Showing raw content:</p>");
                htmlBuilder.Append($"<pre class='p-4 bg-base-300 rounded text-xs overflow-auto'>{File.ReadAllText(path)}</pre>");
            }

            htmlBuilder.Append("</div><script>renderMarkdown(); syncActiveSessionFromDom(); scrollToBottom();</script>");
            return Results.Content(htmlBuilder.ToString(), "text/html");
        });

        // 列出当前 OS 中正在执行任务的 AI CLI 进程状态
        group.MapGet("/processes", async (ClaimsPrincipal user, CancellationToken ct) => {
            if (!user.HasClaim("IsAdmin", "true")) return Results.Forbid();

            var processes = await ScanOsCliProcessesAsync(ct);
            return Results.Ok(new
            {
                timestamp = DateTime.UtcNow,
                count = processes.Count,
                processes
            });
        });

        // 安全终止指定的 AI CLI 进程（仅限已识别的 CLI 进程）
        group.MapPost("/processes/{pid:int}/kill", async (int pid, ClaimsPrincipal user, CancellationToken ct) => {
            if (!user.HasClaim("IsAdmin", "true")) return Results.Forbid();
            if (pid <= 1 || pid == Environment.ProcessId) return Results.BadRequest(new { error = "Invalid PID" });

            var running = await ScanOsCliProcessesAsync(ct);
            var target = running.FirstOrDefault(p => p.Pid == pid);
            if (target == null) return Results.NotFound(new { error = "CLI process not found" });

            try
            {
                using var proc = Process.GetProcessById(pid);
                proc.Kill(entireProcessTree: false);
                return Results.Ok(new { killed = true, pid, cli = target.Cli });
            }
            catch (ArgumentException)
            {
                return Results.NotFound(new { error = "Process already exited" });
            }
            catch (Exception ex)
            {
                return Results.Problem($"Failed to kill process {pid}: {ex.Message}");
            }
        });

        group.MapGet("/quota", async (CliQuotaService cliQuota, bool? refreshQuota) =>
        {
            var quotas = await cliQuota.GetAllAsync(refreshQuota == true);
            return Results.Ok(quotas);
        });

        group.MapGet("/quota-html", async (CliQuotaService cliQuota, bool? refreshQuota) =>
        {
            var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
            var cliQuotas = (await cliQuota.GetAllAsync(refreshQuota == true))
                .ToDictionary(q => q.Provider, StringComparer.OrdinalIgnoreCase);

            var availableProviders = new (string Provider, string Command, string Color)[]
            {
                ("Antigravity", "antigravity", "text-blue-400"),
                ("Claude", "claude", "text-orange-400"),
                ("Codex", "codex", "text-emerald-400"),
                ("Copilot", "copilot", "text-indigo-400"),
                ("OpenCode", "opencode", "text-yellow-400"),
                ("Dsh", "dsh", "text-teal-400")
            }.Where(c => IsCommandAvailable(c.Command)).ToList();

            var quotaCards = availableProviders.Select(p =>
            {
                var quota = cliQuotas.GetValueOrDefault(p.Provider);
                var quotaBlock = RenderCliQuotaBlock(quota);

                return $@"
                <div class='card bg-base-100 border border-base-content/10 shadow-xl overflow-hidden group hover:border-primary/30 transition-all'>
                    <div class='card-body p-5 md:p-6'>
                        <div class='flex items-center gap-4 mb-4'>
                            <div class='w-12 h-12 rounded-2xl bg-base-200 flex items-center justify-center {p.Color} font-black text-2xl shadow-inner border border-base-content/5'>
                                {p.Provider[0]}
                            </div>
                            <div class='flex-1'>
                                <div class='flex items-center justify-between'>
                                    <h3 class='font-black text-lg uppercase tracking-tight'>{p.Provider}</h3>
                                    <span class='badge badge-xs badge-ghost font-mono opacity-60'>{p.Command}</span>
                                </div>
                                <div class='text-[10px] opacity-40 font-mono'>本地可用 CLI · 直连接口</div>
                            </div>
                        </div>

                        {quotaBlock}
                    </div>
                </div>";
            });

            var html = $@"
                <div class='space-y-6 animate-in fade-in slide-in-from-bottom-4 duration-500 pb-20'>
                    <!-- Header -->
                    <div class='flex flex-col md:flex-row md:items-center justify-between gap-4'>
                        <div>
                            <h2 class='text-2xl font-black uppercase tracking-tighter'>本地 CLI 配额剩余情况</h2>
                            <p class='text-xs opacity-50 font-medium font-mono'>更新时间: {TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tokyo):yyyy-MM-dd HH:mm:ss} (实时直连后端接口)</p>
                        </div>
                        <div class='flex items-center gap-3'>
                            <button onclick='htmx.ajax(""GET"", ""/api/cli/quota-html?refreshQuota=true"", {{target: ""#cli-quota-content""}})' class='btn btn-ghost btn-sm gap-2 opacity-70 hover:opacity-100 uppercase font-black'>
                                <svg xmlns='http://www.w3.org/2000/svg' fill='none' viewBox='0 0 24 24' stroke-width='2.5' stroke='currentColor' class='w-4 h-4'><path stroke-linecap='round' stroke-linejoin='round' d='M16.023 9.348h4.992v-.001M2.985 19.644v-4.992m0 0h4.992m-4.993 0 3.181 3.183a8.25 8.25 0 0 0 13.803-3.7M4.031 9.865a8.25 8.25 0 0 1 13.803-3.7l3.181 3.182m0-4.991v4.99' /></svg>
                                刷新配额
                            </button>
                            <div class='bg-base-300/50 px-4 py-2 rounded-2xl border border-base-content/5 backdrop-blur-xl'>
                                <div class='text-[10px] font-black opacity-40 uppercase'>本地可用 CLI</div>
                                <div class='text-xl font-black font-mono text-primary'>{availableProviders.Count}</div>
                            </div>
                        </div>
                    </div>

                    <!-- Quota Overview Grid -->
                    <div class='grid grid-cols-1 md:grid-cols-2 lg:grid-cols-3 gap-6'>
                        {string.Concat(quotaCards)}
                    </div>
                </div>";
            return Results.Content(html, "text/html");
        });
    }

    private static bool IsCommandAvailable(string command)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var paths = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return paths.Any(p => File.Exists(Path.Combine(p, command)));
    }

    /// <summary>Renders quota windows fetched live from a subscription CLI's backend.</summary>
    internal static string RenderCliQuotaBlock(CliQuotaSnapshot? q)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        if (q == null)
            return "<div class='text-xs font-mono opacity-50 p-2'>暂无配额数据</div>";

        var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        var badge = q.Status switch
        {
            "ok" => "<span class='badge badge-xs badge-success font-mono uppercase'>Live · 正常</span>",
            "auth_required" => "<span class='badge badge-xs badge-warning font-mono uppercase'>需认证 · Auth Required</span>",
            "unsupported" => "<span class='badge badge-xs badge-ghost font-mono uppercase'>无配额限制</span>",
            "exhausted" or "rate_limit" => "<span class='badge badge-xs badge-error font-mono uppercase'>额度已耗尽</span>",
            _ => "<span class='badge badge-xs badge-error font-mono uppercase'>查询失败</span>"
        };
        var header = $@"<div class='flex justify-between items-center text-[10px] font-black mb-3 opacity-80'>{badge}<span class='font-mono opacity-50'>{(q.Plan != null ? E(q.Plan) + " · " : "")}{TimeZoneInfo.ConvertTime(q.FetchedAt, tokyo):HH:mm:ss}</span></div>";

        if (q.Status != "ok" && q.Status != "exhausted")
            return $"<div class='space-y-2'>{header}<div class='text-xs font-mono opacity-70 p-3 rounded-xl bg-base-200/60 border border-base-content/10 break-words'>{E(q.Message)}</div></div>";

        var rows = string.Concat(q.Windows.Select(w =>
        {
            var reset = w.ResetsAt.HasValue ? $"重置: {TimeZoneInfo.ConvertTime(w.ResetsAt.Value, tokyo):MM-dd HH:mm}" : !string.IsNullOrEmpty(w.ResetsText) ? $"重置: {E(w.ResetsText)}" : "";
            if (w.UsedPercent.HasValue)
            {
                var pct = w.UsedPercent.Value;
                var remPct = Math.Max(0, 100 - pct);
                var cls = remPct <= 10 ? "progress-error" : remPct <= 30 ? "progress-warning" : "progress-success";
                var count = w.UsedCount.HasValue ? $" · {w.UsedCount.Value:N0} {E(w.Unit)}" : "";
                return $@"<div class='bg-base-200/40 p-2.5 rounded-xl border border-base-content/5 space-y-1.5'>
                    <div class='flex justify-between items-center text-[11px] font-bold'>
                        <span class='opacity-80'>{E(w.Name)}</span>
                        <span class='font-mono text-primary'>剩余 {remPct:0.#}% <span class='text-[10px] font-normal opacity-50'>(已用 {pct:0.#}%{count})</span></span>
                    </div>
                    <progress class='progress {cls} h-2 w-full' value='{pct.ToString(CultureInfo.InvariantCulture)}' max='100'></progress>
                    {(reset != "" ? $"<div class='text-[9px] font-mono opacity-50 text-right'>{reset}</div>" : "")}
                </div>";
            }
            return $@"<div class='flex justify-between items-center text-[11px] font-mono opacity-80 p-2.5 rounded-xl bg-base-200/40 border border-base-content/5'>
                <span class='font-bold'>{E(w.Name)}</span>
                <span>{w.UsedCount ?? 0:N0} {E(w.Unit)}{(reset != "" ? " · " + reset : "")}</span>
            </div>";
        }));

        var alert = !string.IsNullOrEmpty(q.Message) && q.Status == "exhausted"
            ? $"<div class='text-xs font-mono p-2.5 rounded-xl bg-error/10 border border-error/20 text-error break-words'>{E(q.Message)}</div>"
            : "";

        return $"<div class='space-y-2.5'>{header}{rows}{alert}</div>";
    }

    private sealed record CliProcessInfo(
        int Pid,
        int Ppid,
        string Cli,
        string User,
        string Stat,
        string StateLabel,
        long ElapsedSeconds,
        double Cpu,
        double Mem,
        string? Cwd,
        string Comm,
        string Args,
        bool IsManagedByApp
    );

    private static readonly (string Name, Regex Pattern)[] CliMatchers =
    {
        ("Antigravity", new Regex(@"(^|[\s/])(antigravity|agy)(\s|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Gemini",      new Regex(@"(^|[\s/])gemini(\s|$)",            RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Claude",      new Regex(@"(^|[\s/])claude(\s|$)",            RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Codex",       new Regex(@"(^|[\s/])codex(\s|$)",             RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Copilot",     new Regex(@"(^|[\s/])(copilot|gh\s+copilot)(\s|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("OpenCode",    new Regex(@"(^|[\s/])opencode(\s|$)",          RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Dsh",         new Regex(@"(^|[\s/])dsh(\s|$)",               RegexOptions.IgnoreCase | RegexOptions.Compiled))
    };

    private static async Task<List<CliProcessInfo>> ScanOsCliProcessesAsync(CancellationToken ct)
    {
        var result = new List<CliProcessInfo>();
        var psi = new ProcessStartInfo
        {
            FileName = "ps",
            Arguments = "-eo pid,ppid,user:32,stat,etimes,pcpu,pmem,comm,args --no-headers",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        string output;
        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return result;
            output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
        }
        catch
        {
            return result;
        }

        var selfPid = Environment.ProcessId;
        var ppidMap = new Dictionary<int, int>();
        var parsedRows = new List<(int Pid, int Ppid, string User, string Stat, long Elapsed, double Cpu, double Mem, string Comm, string Args)>();

        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            // Fields: pid ppid user stat etimes pcpu pmem comm args...
            var parts = Regex.Split(line, @"\s+", RegexOptions.None);
            if (parts.Length < 9) continue;

            if (!int.TryParse(parts[0], out var pid) || !int.TryParse(parts[1], out var ppid)) continue;
            var user = parts[2];
            var stat = parts[3];
            long.TryParse(parts[4], out var etimes);
            double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var cpu);
            double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var mem);
            var comm = parts[7];

            // Extract args preserving spaces after the 8th column
            var argsMatch = Regex.Match(line, @"^(?:\S+\s+){8}(.*)$");
            var args = argsMatch.Success ? argsMatch.Groups[1].Value.Trim() : string.Join(' ', parts.Skip(8));

            ppidMap[pid] = ppid;
            parsedRows.Add((pid, ppid, user, stat, etimes, cpu, mem, comm, args));
        }

        bool IsDescendantOfSelf(int pid)
        {
            var cur = pid;
            for (var depth = 0; depth < 10 && ppidMap.TryGetValue(cur, out var parent); depth++)
            {
                if (parent == selfPid) return true;
                if (parent <= 1 || parent == cur) break;
                cur = parent;
            }
            return false;
        }

        foreach (var row in parsedRows)
        {
            if (row.Pid == selfPid) continue;
            if (row.Comm is "ps" or "grep" or "rg") continue;
            // 排除浏览器、语言服务器或无关的 systemd/daemon 进程
            if (row.Args.Contains("AiChatApp", StringComparison.OrdinalIgnoreCase) && row.Comm == "dotnet") continue;

            string? matchedCli = null;
            foreach (var (name, pattern) in CliMatchers)
            {
                if (pattern.IsMatch(row.Comm) || pattern.IsMatch(row.Args))
                {
                    matchedCli = name;
                    break;
                }
            }
            if (matchedCli == null) continue;

            string? cwd = null;
            try
            {
                var cwdLink = $"/proc/{row.Pid}/cwd";
                var target = File.ResolveLinkTarget(cwdLink, returnFinalTarget: true);
                cwd = target?.FullName;
            }
            catch { /* 无权限或进程已退出 */ }

            result.Add(new CliProcessInfo(
                Pid: row.Pid,
                Ppid: row.Ppid,
                Cli: matchedCli,
                User: row.User,
                Stat: row.Stat,
                StateLabel: MapLinuxState(row.Stat),
                ElapsedSeconds: row.Elapsed,
                Cpu: row.Cpu,
                Mem: row.Mem,
                Cwd: cwd,
                Comm: row.Comm,
                Args: row.Args,
                IsManagedByApp: IsDescendantOfSelf(row.Pid)
            ));
        }

        return result
            .OrderByDescending(p => p.StateLabel == "Running")
            .ThenByDescending(p => p.Cpu)
            .ThenBy(p => p.ElapsedSeconds)
            .ToList();
    }

    private static string MapLinuxState(string stat)
    {
        if (string.IsNullOrEmpty(stat)) return "Unknown";
        return stat[0] switch
        {
            'R' => "Running",
            'S' => "Sleeping",
            'D' => "Disk Wait",
            'T' or 't' => "Stopped",
            'Z' => "Zombie",
            'I' => "Idle",
            _ => stat
        };
    }
}
