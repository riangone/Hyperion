using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Hyperion.Data;
using Hyperion.Models;
using Hyperion.Services.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Hyperion.Services;

public class AiService
{
    private readonly AppDbContext _db;
    private readonly ICliExecutor _cliExecutor;
    private readonly IConfiguration _config;
    private readonly ILogger<AiService> _logger;
    private readonly AiPromptService _promptService;
    private readonly AiResponseProcessor _responseProcessor;
    private readonly AssistantToolService _toolService;
    private readonly ConversationCompactionService? _compaction;
    private readonly ShutdownCoordinator? _shutdown;

    public AiService(
        AppDbContext db,
        ICliExecutor cliExecutor,
        IConfiguration config,
        ILogger<AiService> logger,
        AiPromptService promptService,
        AiResponseProcessor responseProcessor,
        AssistantToolService toolService,
        ConversationCompactionService? compaction = null,
        ShutdownCoordinator? shutdown = null)
    {
        _compaction = compaction;
        _shutdown = shutdown;
        _db = db;
        _cliExecutor = cliExecutor;
        _config = config;
        _logger = logger;
        _promptService = promptService;
        _responseProcessor = responseProcessor;
        _toolService = toolService;
    }

    public string DefaultProvider => _config["AiSettings:DefaultProvider"] ?? "opencode";
    public string FallbackProvider => _config["AiSettings:FallbackProvider"] ?? "opencode";

    /// <summary>Rolling-summary history when compaction is enabled, otherwise the legacy last-20 window.</summary>
    private Task<(string History, int MessageId)> LoadHistoryAsync(int? chatSessionId, string prompt, string? provider = null) =>
        _compaction is { Enabled: true }
            ? _compaction.BuildHistoryAsync(_db, chatSessionId, prompt, provider)
            : _promptService.LoadHistoryAndMessageIdAsync(chatSessionId);

    private void ScheduleCompaction(int? chatSessionId, string? provider = null)
    {
        if (chatSessionId.HasValue) _compaction?.ScheduleCompaction(chatSessionId.Value, provider);
    }

    public async Task<string> GetResponseAsync(string prompt, int userId, int? chatSessionId, string? provider = null, int? agentId = null, string? model = null, string? variant = null, bool thinking = false)
    {
        var user = await _db.Users.FindAsync(userId);
        bool isAdmin = user?.IsAdmin ?? false;
        if (!isAdmin && IsCodeModificationRequest(prompt))
        {
            return "拒绝执行：检测到代码修改指示。由于您没有管理员权限，无法执行涉及代码修改的操作。\nAccess Denied: Code modification request detected. Since you do not have administrator permissions, operations involving code modifications cannot be executed.";
        }

        var targetProvider = string.IsNullOrWhiteSpace(provider) ? DefaultProvider : provider;

        ChatSession? session = null;
        string? workingDir = null;
        if (chatSessionId.HasValue)
        {
            session = await _db.ChatSessions.Include(s => s.Project).FirstOrDefaultAsync(s => s.Id == chatSessionId.Value);
            workingDir = !string.IsNullOrWhiteSpace(session?.WorktreePath) && Directory.Exists(session.WorktreePath)
                ? session.WorktreePath
                : session?.Project?.RootPath;
        }

        if (string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(session?.Project?.PreferredProvider))
            targetProvider = session.Project.PreferredProvider;
        if (string.IsNullOrWhiteSpace(model) && !string.IsNullOrWhiteSpace(session?.Project?.PreferredModel))
            model = session.Project.PreferredModel;
        if (string.IsNullOrWhiteSpace(variant) && !string.IsNullOrWhiteSpace(session?.Project?.PreferredVariant))
            variant = session.Project.PreferredVariant;

        var (history, messageId) = await LoadHistoryAsync(chatSessionId, prompt, targetProvider);
        string fullPrompt = string.IsNullOrEmpty(history) ? prompt : $"{history}\nUser: {prompt}";
        fullPrompt = _promptService.ResolveImageReferences(fullPrompt, workingDir);

        var systemPrompt = await _promptService.BuildSystemPromptAsync(fullPrompt, userId, chatSessionId, null, null, session, userPrompt: prompt, preloadedUser: user);

        var sw = Stopwatch.StartNew();
        var result = await _cliExecutor.ExecuteAsync(fullPrompt, targetProvider, systemPrompt, prompt, workingDir, model: model, variant: variant, thinking: thinking, profile: isAdmin ? ExecutionProfile.Workspace : ExecutionProfile.ReadOnly);
        sw.Stop();

        await LogAgentStepAsync(messageId, "Assistant", result.Model, targetProvider, systemPrompt ?? "Default Assistant", fullPrompt, result.Output, (int)sw.ElapsedMilliseconds, result.PromptTokens, result.CompletionTokens, result.TotalTokens);

        ScheduleCompaction(chatSessionId, targetProvider);
        var toolResults = await _toolService.ExecuteToolCallsAsync(result.Output, userId, isAdmin);
        var cleanResponse = AssistantToolService.StripToolCalls(result.Output);
        var toolHtml = AssistantToolService.BuildResultsHtml(toolResults);
        return cleanResponse + (string.IsNullOrEmpty(toolHtml) ? "" : "\n" + toolHtml);
    }

    public async IAsyncEnumerable<string> GetResponseStreamAsync(string prompt, int userId, int? chatSessionId, string? provider = null, int? agentId = null, string? model = null, string? variant = null, bool thinking = false)
    {
        var user = await _db.Users.FindAsync(userId);
        bool isAdmin = user?.IsAdmin ?? false;
        if (!isAdmin && IsCodeModificationRequest(prompt))
        {
            yield return "拒绝执行：检测到代码修改指示。由于您没有管理员权限，无法执行涉及代码修改的操作。\nAccess Denied: Code modification request detected. Since you do not have administrator permissions, operations involving code modifications cannot be executed.";
            yield break;
        }

        var targetProvider = string.IsNullOrWhiteSpace(provider) ? DefaultProvider : provider;

        ChatSession? session = null;
        string? workingDir = null;
        if (chatSessionId.HasValue)
        {
            session = await _db.ChatSessions.Include(s => s.Project).FirstOrDefaultAsync(s => s.Id == chatSessionId.Value);
            workingDir = !string.IsNullOrWhiteSpace(session?.WorktreePath) && Directory.Exists(session.WorktreePath)
                ? session.WorktreePath
                : session?.Project?.RootPath;
        }

        if (string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(session?.Project?.PreferredProvider))
            targetProvider = session.Project.PreferredProvider;
        if (string.IsNullOrWhiteSpace(model) && !string.IsNullOrWhiteSpace(session?.Project?.PreferredModel))
            model = session.Project.PreferredModel;
        if (string.IsNullOrWhiteSpace(variant) && !string.IsNullOrWhiteSpace(session?.Project?.PreferredVariant))
            variant = session.Project.PreferredVariant;

        var prepSw = Stopwatch.StartNew();
        var (history, messageId) = await LoadHistoryAsync(chatSessionId, prompt, targetProvider);
        string fullPrompt = string.IsNullOrEmpty(history) ? prompt : $"{history}\nUser: {prompt}";
        var systemPrompt = await _promptService.BuildSystemPromptAsync(fullPrompt, userId, chatSessionId, null, null, session, userPrompt: prompt, preloadedUser: user);

        fullPrompt = _promptService.ResolveImageReferences(fullPrompt, workingDir);

        var prepMs = prepSw.ElapsedMilliseconds;
        var sw = Stopwatch.StartNew();
        var profile = isAdmin ? ExecutionProfile.Workspace : ExecutionProfile.ReadOnly;
        var dynamicFrags = _responseProcessor.BuildDynamicFragments(systemPrompt, fullPrompt);
        var run = new CliStreamRun(sw);

        await foreach (var text in RunCliStreamAsync(run, fullPrompt, targetProvider, systemPrompt, prompt, workingDir, model, variant, thinking, profile, dynamicFrags))
            yield return text;

        // The CLI exited normally but only said "running, please wait" — ask once more for the actual result.
        if (ShouldAutoContinue(run.Full.ToString()))
        {
            _logger.LogInformation("Auto-continue: {Provider} ended its turn with only a progress note ({Chars} chars); asking once more", targetProvider, run.Full.Length);
            yield return "\n\n";
            var continuePrompt = $"{fullPrompt}\nAssistant: {run.Full}\nUser: {ProgressOnlyReplyDetector.ContinuePrompt}";
            var cont = new CliStreamRun(sw);
            await foreach (var text in RunCliStreamAsync(cont, continuePrompt, targetProvider, systemPrompt, ProgressOnlyReplyDetector.ContinuePrompt, workingDir, model, variant, thinking, profile, dynamicFrags))
                yield return text;
            if (cont.Full.Length > 0) run.Full.Append("\n\n").Append(cont.Full);
            run.ExtractedModel = cont.ExtractedModel ?? run.ExtractedModel;
            run.PromptTokens += cont.PromptTokens;
            run.CompletionTokens += cont.CompletionTokens;
            run.TotalTokens += cont.TotalTokens;
        }

        var fullResponse = run.Full;
        var extractedModel = run.ExtractedModel;
        int pt = run.PromptTokens, ct = run.CompletionTokens, tt = run.TotalTokens;
        long firstByteMs = run.FirstByteMs, firstTokenMs = run.FirstTokenMs;

        sw.Stop();
        // TTFT breakdown: prep = history/system prompt/memory search before the CLI starts;
        // firstByte = CLI start → first stdout text; firstToken = first text actually sent to the client.
        _logger.LogInformation("Stream timing provider={Provider} prep={PrepMs}ms firstByte={FirstByteMs}ms firstToken={FirstTokenMs}ms total={TotalMs}ms chars={Chars}",
            targetProvider, prepMs, firstByteMs, firstTokenMs, sw.ElapsedMilliseconds, fullResponse.Length);

        if (fullResponse.Length == 0)
        {
            _logger.LogWarning("Provider {Provider} returned empty response for agent {AgentId}. No fallback applied.", targetProvider, agentId);
            yield return $"[Error: {targetProvider} 返回空响应。请确认该 CLI 已正确安装并可执行。]";
            yield break;
        }

        await LogAgentStepAsync(messageId, "Assistant", extractedModel ?? targetProvider, targetProvider, systemPrompt ?? "Default Assistant", fullPrompt, fullResponse.ToString(), (int)sw.ElapsedMilliseconds, pt, ct, tt);

        ScheduleCompaction(chatSessionId, targetProvider);
        var toolResults = await _toolService.ExecuteToolCallsAsync(fullResponse.ToString(), userId, isAdmin);
        var toolHtml = AssistantToolService.BuildResultsHtml(toolResults);
        if (!string.IsNullOrEmpty(toolHtml)) yield return toolHtml;
    }

    private sealed class CliStreamRun(Stopwatch sw)
    {
        public Stopwatch Clock { get; } = sw;
        public StringBuilder Full { get; } = new();
        public string? ExtractedModel { get; set; }
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        public int TotalTokens { get; set; }
        public long FirstByteMs { get; set; } = -1;
        public long FirstTokenMs { get; set; } = -1;
    }

    private bool ShouldAutoContinue(string reply)
    {
        if (_shutdown?.IsShuttingDown == true) return false;
        if (!_config.GetValue("AiSettings:AutoContinue:Enabled", true)) return false;
        var maxChars = _config.GetValue("AiSettings:AutoContinue:MaxChars", ProgressOnlyReplyDetector.DefaultMaxChars);
        return ProgressOnlyReplyDetector.IsProgressOnly(reply, maxChars);
    }

    /// <summary>One CLI run: echo-prefix stripping + work-summary filter, accumulating raw text/tokens into <paramref name="run"/>.</summary>
    private async IAsyncEnumerable<string> RunCliStreamAsync(CliStreamRun run, string fullPrompt, string provider, string? systemPrompt,
        string userPrompt, string? workingDir, string? model, string? variant, bool thinking, ExecutionProfile profile, HashSet<string> dynamicFrags)
    {
        var prefixBuffer = new StringBuilder();
        bool prefixHandled = false;
        const int maxPrefixBuffer = 16384;
        var filter = new WorkSummaryStreamFilter();

        await foreach (var chunk in _cliExecutor.ExecuteStreamAsync(fullPrompt, provider, systemPrompt, userPrompt, workingDir, model: model, variant: variant, thinking: thinking, profile: profile))
        {
            if (chunk.Text != null)
            {
                if (run.FirstByteMs < 0) run.FirstByteMs = run.Clock.ElapsedMilliseconds;
                run.Full.Append(chunk.Text);
                var (toYield, handled) = _responseProcessor.HandlePrefixBuffer(prefixBuffer, chunk.Text, prefixHandled, maxPrefixBuffer, dynamicFrags);
                prefixHandled = handled;
                if (toYield != null)
                {
                    var filtered = filter.ProcessChunk(toYield);
                    if (filtered != null)
                    {
                        if (run.FirstTokenMs < 0) run.FirstTokenMs = run.Clock.ElapsedMilliseconds;
                        yield return filtered;
                    }
                }
            }
            if (chunk.Model != null) run.ExtractedModel = chunk.Model;
            if (chunk.PromptTokens > 0) run.PromptTokens = chunk.PromptTokens;
            if (chunk.CompletionTokens > 0) run.CompletionTokens = chunk.CompletionTokens;
            if (chunk.TotalTokens > 0) run.TotalTokens = chunk.TotalTokens;
        }

        if (!prefixHandled && prefixBuffer.Length > 0)
        {
            var stripped = _responseProcessor.StripEchoedPromptPrefix(prefixBuffer.ToString(), dynamicFrags);
            if (!string.IsNullOrEmpty(stripped))
            {
                var filtered = filter.ProcessChunk(stripped);
                if (filtered != null) yield return filtered;
            }
        }

        var flushed = filter.Flush();
        if (flushed != null) yield return flushed;
    }

    public async Task<string> ExecuteCliDirectAsync(string prompt, string provider, string? systemPrompt = null, string? workingDir = null, string? outputFormat = null)
    {
        using var backgroundWorkload = CliWorkload.Background();
        var result = await _cliExecutor.ExecuteAsync(prompt, provider, systemPrompt, prompt, workingDir, outputFormat: outputFormat);
        return result.Output;
    }

    public const string DefaultTitleSystemPrompt =
        "You name chat sessions. Reply with only a concise, fitting title, written in the same language as the conversation.";

    public async Task<string> GenerateTitleAsync(string userPrompt, string aiResponse, string? provider = null)
    {
        var targetProvider = provider ?? DefaultProvider;
        string prompt = $"Write a short title for this chat session based on the exchange below. Use the same language as the conversation. At most 5 words (about 15 characters for Chinese/Japanese/Korean). Return plain text only: no quotes, no markdown, no explanation.\n\nUser: {userPrompt}\nAssistant: {(aiResponse.Length > 200 ? aiResponse[..200] + "..." : aiResponse)}";
        using var backgroundWorkload = CliWorkload.Background();
        var result = await _cliExecutor.ExecuteAsync(prompt, targetProvider, systemPrompt: _promptService.GetSystemPromptTemplate("TitleGenerator", DefaultTitleSystemPrompt), userPrompt: prompt, outputFormat: "text");
        var title = result.Output.Trim().Trim('"', '\'').Replace("\n", " ");
        // Strip any JSON wrapping the AI might have returned despite instructions
        if (title.StartsWith("{") && title.EndsWith("}"))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(title);
                var root = doc.RootElement;
                if (root.TryGetProperty("title", out var t) || root.TryGetProperty("content", out t) || root.TryGetProperty("text", out t))
                    title = t.GetString()?.Trim().Trim('"', '\'') ?? title;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to parse title JSON, using raw response");
            }
        }
        return title;
    }

    private async Task<AgentStep?> LogAgentStepAsync(int messageId, string role, string model, string provider, string persona, string input, string output, int durationMs, int promptTokens = 0, int completionTokens = 0, int totalTokens = 0)
    {
        if (messageId <= 0) return null;
        var step = new AgentStep {
            MessageId = messageId, 
            Role = role, 
            Model = model, 
            Provider = provider.ToLower(), 
            PromptTokens = promptTokens, 
            CompletionTokens = completionTokens, 
            TotalTokens = totalTokens, 
            Persona = _promptService.TruncateMessage(persona ?? "Default Assistant", 1000), 
            Input = _promptService.TruncateMessage(input, 2000), 
            Output = output, 
            DurationMs = durationMs, 
            WasAccepted = true,
            CreatedAt = DateTime.UtcNow
        };
        _db.AgentSteps.Add(step);
        return step;
    }

    private static readonly Regex CodeModRegex = new(
        @"\b(write|modify|edit|save|update|change|create|rewrite|overwrite|delete|remove|patch|fix|refactor|add|inject|insert)\b.*\b(code|file|script|program|class|function|struct|method|repo|repository|database|schema|project)\b" +
        @"|修改(代码|文件|配置|脚本|项目)|编辑(代码|文件|脚本)|写入(代码|文件|脚本)|更新(代码|文件|配置)|创建(代码|文件|脚本)|保存到(代码|文件)|替换(代码|文件)|删除(代码|文件)|重构(代码|文件)|修复(代码|文件|bug|Bug)" +
        @"|(コード|ファイル|スクリプト|クラス|関数|メソッド|レポ|リポジトリ|データベース|スキーマ|プロジェクト).*(書き込み|変更|修正|編集|作成|保存|削除|上書き|パッチ|リファクタリング)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex FileExtensionRegex = new(
        @"\b\w+\.(cs|js|ts|html|css|json|py|sh|sql|yml|yaml|md|csproj|sln)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static bool IsCodeModificationRequest(string prompt)
    {
        if (string.IsNullOrEmpty(prompt)) return false;

        // 1. 直接触发核心代码修改正则
        if (CodeModRegex.IsMatch(prompt)) return true;

        // 2. 如果包含文件后缀，且同时包含修改意图词
        if (FileExtensionRegex.IsMatch(prompt))
        {
            var lowercasePrompt = prompt.ToLower();
            string[] modificationKeywords = { 
                "write", "modify", "edit", "save", "update", "change", "create", "delete", "remove", "add", "patch", "fix", "refactor",
                "改", "写", "设", "增", "删", "修", "换", "替换", "更新", "保存", "添加",
                "書き", "変更", "修正", "編集", "作成", "保存", "削除", "追加" 
            };
            if (modificationKeywords.Any(keyword => lowercasePrompt.Contains(keyword)))
            {
                return true;
            }
        }

        return false;
    }
}

public class WorkSummaryStreamFilter
{
    private readonly StringBuilder _buffer = new();
    private bool _inFilterMode = false;
    private bool _summaryDetected = false;

    private string GetCleanBuffer()
    {
        var sb = new StringBuilder();
        int dashCount = 0;
        foreach (char c in _buffer.ToString())
        {
            if (char.IsWhiteSpace(c)) continue;
            if (c == '-')
            {
                dashCount++;
                if (dashCount <= 3) sb.Append('-');
            }
            else
            {
                dashCount = 0;
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static readonly string[] CleanSummaryHeaders = {
        "---**工作总结**", "---**工作サマリー**", "---**工作概要**",
        "---**SummaryofWork**", "---**TaskSummary**", "---**WorkSummary**", "---**Summary**",
        "---**工作总结", "---**工作サマリー", "---**工作概要",
        "---**SummaryofWork", "---**TaskSummary", "---**WorkSummary", "---**Summary",
        // Heading format (### 工作总结 without --- separator)
        "###工作总结", "###工作サマリー", "###工作概要",
        "###SummaryofWork", "###TaskSummary", "###WorkSummary", "###Summary",
        "##工作总结", "##工作サマリー", "##工作概要",
        "##SummaryofWork", "##TaskSummary", "##WorkSummary", "##Summary"
    };

    public string? ProcessChunk(string chunk)
    {
        if (_summaryDetected) return null;

        _buffer.Append(chunk);
        var bufStr = _buffer.ToString();

        if (!_inFilterMode)
        {
            int dashIdx = bufStr.IndexOf("---");
            if (dashIdx >= 0)
            {
                bool isStartingDashes = dashIdx == 0 || bufStr[dashIdx - 1] == '\n' || bufStr[dashIdx - 1] == '\r';
                if (isStartingDashes)
                {
                    _inFilterMode = true;
                    var toYield = bufStr[..dashIdx];
                    _buffer.Remove(0, dashIdx);
                    return toYield + ProcessChunk(string.Empty);
                }
            }

            // Also trigger on ## heading at line start (e.g., "### 工作总结")
            for (int i = 0; i < bufStr.Length; i++)
            {
                if (bufStr[i] == '#' && (i == 0 || bufStr[i - 1] == '\n' || bufStr[i - 1] == '\r'))
                {
                    _inFilterMode = true;
                    var toYield = bufStr[..i];
                    _buffer.Remove(0, i);
                    return toYield + ProcessChunk(string.Empty);
                }
            }

            int keepLen = 0;
            if (bufStr.EndsWith("---")) keepLen = 3;
            else if (bufStr.EndsWith("--")) keepLen = 2;
            else if (bufStr.EndsWith("-")) keepLen = 1;
            // Trailing # at line boundary — may be start of a heading
            else if (bufStr.Length >= 1 && bufStr[^1] == '#' && (bufStr.Length == 1 || bufStr[^2] == '\n' || bufStr[^2] == '\r'))
                keepLen = 1;
            else if (bufStr.Length >= 2 && bufStr[^1] == '#' && bufStr[^2] == '#' && (bufStr.Length == 2 || bufStr[^3] == '\n' || bufStr[^3] == '\r'))
                keepLen = 2;
            else if (bufStr.Length >= 3 && bufStr[^1] == '#' && bufStr[^2] == '#' && bufStr[^3] == '#' && (bufStr.Length == 3 || bufStr[^4] == '\n' || bufStr[^4] == '\r'))
                keepLen = 3;

            if (keepLen > 0)
            {
                int fragStart = bufStr.Length - keepLen;
                bool isStarting = fragStart == 0 || bufStr[fragStart - 1] == '\n' || bufStr[fragStart - 1] == '\r';
                if (isStarting)
                {
                    var toYield = bufStr[..fragStart];
                    _buffer.Remove(0, fragStart);
                    return toYield;
                }
            }

            _buffer.Clear();
            return bufStr;
        }
        else
        {
            var cleanBuf = GetCleanBuffer();

            bool isConfirmed = CleanSummaryHeaders.Any(h => cleanBuf.StartsWith(h, StringComparison.OrdinalIgnoreCase));
            if (isConfirmed)
            {
                _summaryDetected = true;
                _buffer.Clear();
                return null;
            }

            bool isPossible = cleanBuf == "-" || cleanBuf == "--" || cleanBuf == "---" || cleanBuf == "---*" || cleanBuf == "---**";
            if (!isPossible)
            {
                isPossible = CleanSummaryHeaders.Any(h => h.StartsWith(cleanBuf, StringComparison.OrdinalIgnoreCase));
            }

            if (isPossible)
            {
                if (_buffer.Length > 300)
                {
                    _inFilterMode = false;
                    var toYield = _buffer.ToString();
                    _buffer.Clear();
                    return toYield;
                }
                return null;
            }
            else
            {
                _inFilterMode = false;
                var toYield = _buffer.ToString();
                _buffer.Clear();
                return toYield;
            }
        }
    }

    public string? Flush()
    {
        if (_summaryDetected) return null;
        var toYield = _buffer.ToString();
        _buffer.Clear();
        return string.IsNullOrEmpty(toYield) ? null : toYield;
    }
}
