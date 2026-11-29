using System.Text;
using System.Text.RegularExpressions;
using AiChatApp.Data;
using AiChatApp.Models;
using AiChatApp.Services.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AiChatApp.Services;

public class AiPromptService
{
    private readonly AppDbContext _db;
    private readonly MemorySearchService _memorySearch;
    private readonly SessionMemoryService _sessionMemory;
    private readonly IConfiguration _config;
    private readonly ILogger<AiPromptService> _logger;

    private static string? _cachedPolicies;
    private static readonly SemaphoreSlim _policiesCacheLock = new(1, 1);
    private static FileSystemWatcher? _policyWatcher;

    /// <summary>
    /// pipelines/policies is not copied to bin/, so with `dotnet bin/.../AiChatApp.dll` (systemd) the base directory has
    /// no policies; fall back to the working directory (= project dir) so edits apply without a rebuild.
    /// </summary>
    internal static string ResolvePoliciesPath()
    {
        var fromBase = Path.Combine(AppContext.BaseDirectory, "pipelines", "policies");
        if (Directory.Exists(fromBase)) return fromBase;
        return Path.Combine(Directory.GetCurrentDirectory(), "pipelines", "policies");
    }

    public static void InitializeWatcher()
    {
        if (_policyWatcher != null) return;
        var policiesPath = ResolvePoliciesPath();
        if (Directory.Exists(policiesPath))
        {
            _policyWatcher = new FileSystemWatcher(policiesPath, "*.md")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            _policyWatcher.Changed += (_, _) => InvalidatePolicyCache();
            _policyWatcher.Created += (_, _) => InvalidatePolicyCache();
            _policyWatcher.Deleted += (_, _) => InvalidatePolicyCache();
        }
    }

    public static readonly string[] PromptPrefixes = {
        "System:", "User:", "Assistant:", "Context:", "History:",
        "Thought:", "Thinking:", "[会話履歴]:", "[ユーザーの既知情報・長期記憶]:",
        "[相关的长期记忆]:", "[当前会话上下文]:", "[会话上下文]:",
        "[追加スキル指示]:", "[MEMORY INSTRUCTION]:", "[ENVIRONMENTAL POLICIES & CONSTRAINTS]:",
        "--- Policy:", "Role:", "Persona:", "Input:", "Output:", "Prompt:", "Instructions:", "Response:", "Result:",
        "役割:", "指示:", "角色:", "任务:", "项目名:", "项目路径:", "プロジェクト名:", "ルートパス:",
        "[現在のアクティブエージェント]:", "[当前活跃代理]:", "[プロジェクト文脈]:", "[项目文脉]:",
        "[利用可能なエージェント役割]:", "[可用代理角色]:", "[有効なスキル指示]:", "[有效技能指示]:",
        "[System]:", "[User]:", "[Assistant]:", "[Context]:", "[History]:", "[Prompt]:", "[Instructions]:"
    };

    public static readonly string[] SystemPromptFragments = LocalizationRegistry.UniversalFragments
        .Concat(LocalizationRegistry.GetFragments("zh-CN"))
        .Concat(LocalizationRegistry.GetFragments("ja"))
        .ToArray();

    public AiPromptService(AppDbContext db, MemorySearchService memorySearch,
        SessionMemoryService sessionMemory, IConfiguration config, ILogger<AiPromptService> logger)
    {
        _db = db;
        _memorySearch = memorySearch;
        _sessionMemory = sessionMemory;
        _config = config;
        _logger = logger;
    }

    public static void InvalidatePolicyCache() => _cachedPolicies = null;

    public string GetSystemPromptTemplate(string key, string fallback) => 
        _config[$"AiSettings:SystemPrompts:{key}"] ?? fallback;

    public string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text ?? "";
        return text[..maxChars] + "... [truncated]";
    }

    public static string TruncateSemantic(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text ?? "";
        var minCut = (int)(maxChars * 0.7);
        var candidate = text[..maxChars];
        var lastPunct = candidate.LastIndexOfAny(new[] { '\n', '。', '！', '？', '.', '!', '?', ';' }, maxChars - 1, maxChars - minCut);
        if (lastPunct > minCut)
        {
            return candidate[..(lastPunct + 1)].TrimEnd();
        }
        return candidate.TrimEnd() + " ...";
    }

    public string TruncateMessage(string content, int maxLen = 1000) => 
        content.Length <= maxLen ? content : content[..maxLen] + "...";

    public string ResolveImageReferences(string prompt, string? workingDirectory)
    {
        try
        {
            var workingDir = workingDirectory ?? Directory.GetCurrentDirectory();
            var matches = Regex.Matches(prompt, @"(\b[\w\-\.]+\.(png|jpg|jpeg|webp|gif|bmp)\b)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            var result = prompt;
            foreach (Match match in matches)
            {
                var fileName = match.Value;
                if (!fileName.StartsWith("@"))
                {
                    var fullPath = Path.Combine(workingDir, fileName);
                    if (File.Exists(fullPath))
                    {
                        result = result.Replace(fileName, "@" + fileName);
                    }
                }
            }
            return result;
        }
        catch { return prompt; }
    }

    public async Task<string> LoadPoliciesAsync(string? category = null)
    {
        if (_cachedPolicies != null && category == null) return _cachedPolicies;
        await _policiesCacheLock.WaitAsync();
        try {
            if (_cachedPolicies != null && category == null) return _cachedPolicies;
            var path = ResolvePoliciesPath();
            if (!Directory.Exists(path)) return _cachedPolicies = "";
            var files = Directory.GetFiles(path, "*.md");
            if (files.Length == 0) return _cachedPolicies = "";
            var sb = new StringBuilder("\n\n[ENVIRONMENTAL POLICIES & CONSTRAINTS]:\n");
            foreach (var file in files) { 
                var fileName = Path.GetFileNameWithoutExtension(file).ToLowerInvariant(); 
                if (category != null && !fileName.Contains(category.ToLowerInvariant())) continue; 
                var content = await File.ReadAllTextAsync(file); 
                sb.Append($"--- Policy: {Path.GetFileNameWithoutExtension(file)} ---\n{content}\n"); 
            }
            var result = sb.ToString(); if (category == null) _cachedPolicies = result; return result;
        } finally { _policiesCacheLock.Release(); }
    }

    internal const int ShortPromptChars = 60;
    internal const int RetrievalContextChars = 600;

    /// <summary>
    /// Query text for memory recall. The full prompt (history + message) let old turns dominate FTS/vector ranking and
    /// skill triggers; the current message alone is too thin for short follow-ups ("do all of it"), so those get the
    /// tail of the preceding context appended.
    /// </summary>
    public static string BuildRetrievalQuery(string userPrompt, string? fullPrompt)
    {
        userPrompt ??= "";
        if (userPrompt.Length >= ShortPromptChars || string.IsNullOrEmpty(fullPrompt)) return userPrompt;
        var context = fullPrompt;
        var suffix = "User: " + userPrompt;
        var cut = context.LastIndexOf(suffix, StringComparison.Ordinal);
        if (cut >= 0) context = context[..cut];
        context = context.TrimEnd();
        if (context.Length == 0) return userPrompt;
        var tail = context.Length <= RetrievalContextChars ? context : context[^RetrievalContextChars..];
        return userPrompt + "\n" + tail;
    }

    public async Task<string> BuildSystemPromptAsync(string prompt, int userId, int? chatSessionId, string? agentRole, AgentProfile? selectedAgent = null, ChatSession? preloadedSession = null, bool lightDepth = false, string? userPrompt = null, User? preloadedUser = null)
    {
        var user = preloadedUser ?? await _db.Users.FindAsync(userId);
        var currentMessage = userPrompt ?? prompt;
        var retrievalQuery = userPrompt == null ? prompt : BuildRetrievalQuery(userPrompt, prompt);
        bool isAdmin = user?.IsAdmin ?? false;

        if (lightDepth) return GetSystemPromptTemplate(agentRole ?? "Assistant", "You are a helpful AI assistant.");
        
        var policies = await LoadPoliciesAsync();
        var memoriesResult = await _memorySearch.SearchAsync(retrievalQuery, userId, agentRole: agentRole);
        var memories = memoriesResult.Take(5).ToList();

        async Task<(List<Skill> Skills, ChatSession? Session, string SessionMemoryContext, TodoItem? Todo)> LoadDbDataAsync()
        {
            var skillsTask = _memorySearch.SearchSkillsAsync(currentMessage, userId, agentRole);
            Task<ChatSession?>? sessionTask = null;
            Task<string>? sessionMemoryTask = null;
            Task<TodoItem?>? todoTask = null;

            if (chatSessionId.HasValue)
            {
                if (preloadedSession == null)
                    sessionTask = _db.ChatSessions.Include(s => s.Project).ThenInclude(p => p!.Agents).FirstOrDefaultAsync(s => s.Id == chatSessionId.Value);
                sessionMemoryTask = _sessionMemory.ReadAllAsContextAsync(chatSessionId.Value);
                todoTask = _db.TodoItems.FirstOrDefaultAsync(t => t.ChatSessionId == chatSessionId.Value);
            }

            var skillsResult = await skillsTask;
            ChatSession? sessionResult = sessionTask != null ? await sessionTask : preloadedSession;
            string sessionMemoryContextResult = sessionMemoryTask != null ? await sessionMemoryTask : "";
            TodoItem? todoResult = todoTask != null ? await todoTask : null;

            return (skillsResult, sessionResult, sessionMemoryContextResult, todoResult);
        }

        var (skills, session, sessionMemoryContext, todo) = await LoadDbDataAsync();

        // Skip policies for trivial short messages to reduce input token count.
        // Judged on the current message only: with history prepended every prompt looked "substantial".
        bool isSubstantialPrompt = currentMessage.Length > 80 || currentMessage.Contains("```") ||
            currentMessage.Contains('\n') || currentMessage.Contains("def ") || currentMessage.Contains("function ") ||
            currentMessage.Contains("エラー") || currentMessage.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            currentMessage.Contains("問題") || currentMessage.Contains("修正");

        // 選択されたエージェント役割がある場合は、そのエージェント自身の人格を土台にする。
        // 以前は常に既定の「Hyperion」テンプレートを先頭に置き、後段の注意書きで
        // 上書きを試みていたが、先頭の記述はモデルへの影響力が強く、また長いプロンプトが
        // Headroom圧縮で中間部を削られると上書き注意書きごと失われるため、
        // 実質的にHyperion人格が漏れ出す不具合の原因だった。
        string baseTemplate;
        if (selectedAgent != null)
        {
            baseTemplate = $"あなたは「{selectedAgent.RoleName}」です。以下はあなたの役割指示であり、他のいかなるデフォルト人格（Hyperion等）よりも優先されます。\n{selectedAgent.SystemPrompt}";
        }
        else
        {
            baseTemplate = GetSystemPromptTemplate("Default", "You are Hyperion, a helpful AI assistant.");
        }
        var sb = new StringBuilder(baseTemplate);

        var userName = user?.Username ?? "Unknown";
        sb.Append($"\n\n[USER CONTEXT]\n- Current User ID: {userId}\n- Current User Name: {userName}\n- Role: {(isAdmin ? "Administrator" : "Normal User")}");

        sb.Append("\n\n[PRIVACY & MEMORY ISOLATION RULES]\n1. You MUST NOT use any command-line tools or file system tools (such as list_dir, view_file, grep_search, or cat/grep in terminal) to read or search files under the `memory/` directory. All allowed long-term memories for the current user have already been loaded and injected in the context below. Directly accessing files inside `memory/` violates multi-tenant privacy!\n2. You only serve the current user (Name: " + userName + ", ID: " + userId + "). If you find any information or memory belonging to other users (e.g., oneriang, Tanaka) through file reads or environment context, you MUST ignore it and never treat it as the current user's profile.");
        if (!isAdmin)
        {
            sb.Append("\n\n[SECURITY INSTRUCTION]\nThe current user is NOT an administrator (IsAdmin is false). You must NOT perform, suggest, or support any code modifications, file write/edit/delete operations, or tool executions that change the project repository. If the user's input asks you to change, edit, refactor, write, or modify code or files of ai-chat-pro (or any project), you MUST strictly refuse to execute the change, stating that code modification is restricted to administrator users only.");
        }
        if (isSubstantialPrompt) sb.Append(policies);
        // 役割指示は既に先頭(baseTemplate)に配置済みのため、ここでは重複を避け、
        // Headroom圧縮で先頭が離れて見えてもエージェント名が特定できるよう短い確認のみ残す。
        if (selectedAgent != null) sb.Append($"\n\n[現在のアクティブエージェント]: {selectedAgent.RoleName}（このセッションの唯一のアイデンティティ。Hyperion等の既定人格は無効）");
        if (session?.Project != null) {
            sb.Append($"\n\n[プロジェクト文脈]:\nプロジェクト名: {session.Project.Name}\nルートパス: {session.Project.RootPath}");
            if (!string.IsNullOrWhiteSpace(session.Project.SystemPrompt)) {
                sb.Append($"\n\n[プロジェクトカスタム指示]:\n{session.Project.SystemPrompt.Trim()}");
            }
        }
        if (todo != null)
        {
            sb.Append($"\n\n[当前作业的待办任务]:\n任务名称: {todo.Title}\n任务描述: {todo.Description ?? "无"}\n状态: {(todo.IsCompleted ? "已完成" : "进行中")}\n请针对该任务与用户一同协作和开发。当用户问及相关任务时，请主动结合此任务的上下文进行回答。");
        }
        if (!string.IsNullOrEmpty(sessionMemoryContext)) sb.Append("\n\n" + Truncate(sessionMemoryContext, 2000));
        if (memories.Any())
        {
            sb.Append("\n\n[ユーザーの既知情報・長期記憶]:\n以下はこのユーザーとのこれまでの会話から得られた情報です。応答内容や対応の仕方をこれに合わせて調整してください。各項目の [日付 · 種別 · ×確認回数] は出来事の日付・種別（experience=出来事, preference=好み/ルール, opinion=主観）・裏付け回数です。古い情報と新しい情報が矛盾する場合は新しい方を優先し、opinion は事実として断定しないでください。\n");
            const int maxMemoryTotalBudget = 1500;
            int currentMemoryChars = 0;
            foreach (var m in memories)
            {
                if (string.IsNullOrWhiteSpace(m.Content)) continue;
                var formatted = AiChatApp.Services.Memory.MemoryPromptFormatter.Format(m, TruncateSemantic(m.Content.Trim(), 350));
                if (currentMemoryChars + formatted.Length > maxMemoryTotalBudget && currentMemoryChars > 0)
                {
                    break;
                }
                sb.Append($"- {formatted}\n");
                currentMemoryChars += formatted.Length;
            }
        }
        if (skills.Any()) { sb.Append("\n\n[有效技能指示]:\n"); foreach (var s in skills) sb.Append($"- {s.Description}\n"); }
        if (chatSessionId.HasValue) sb.Append(GetSystemPromptTemplate("MemoryInstruction", "\n\n[MEMORY INSTRUCTION]: 重要な発見があれば \"MEMORY: key=value\" 形式で行末に出力してください。"));

        sb.Append("\n\n[AVAILABLE ACTIONS]\nYou can take real actions by embedding tool calls in your response using this format:\n<tool_call>{\"name\": \"TOOL_NAME\", \"args\": {...}}</tool_call>\n\nAvailable tools:\n- create_todo: Create a task/reminder. Args: title (string, required), due_date (string ISO8601, optional)\n- save_note: Save content as a note. Args: title (string, required), content (string, required)\n- save_memory: Save important information to long-term memory. Args: content (string, required), tags (string comma-separated, optional)\n\nRules:\n- Only call tools when the user explicitly asks you to create/save/remember something\n- Place tool calls at the END of your response, after the text reply\n- One tool_call tag per action");
        var reminderPersona = selectedAgent?.RoleName ?? "Hyperion";
        sb.Append($"\n\n[REMINDER]\nAbove all, stay in character as {reminderPersona}: concise, direct, and aligned with the tone/style guidance at the top of this prompt.");
        return sb.ToString();
    }

    public static string StripThinkingFromContent(string content)
    {
        if (string.IsNullOrEmpty(content)) return content;
        // Strip leading "> [Thinking]\n> ...\n\n" blockquote so reasoning chains don't bloat subsequent context
        if (content.StartsWith("> [Thinking]", StringComparison.OrdinalIgnoreCase))
        {
            var idx = content.IndexOf("\n\n", StringComparison.Ordinal);
            if (idx >= 0) return content[(idx + 2)..].TrimStart();
        }
        return content;
    }

    public async Task<(string History, int MessageId)> LoadHistoryAndMessageIdAsync(int? chatSessionId, int limit = 20)
    {
        if (!chatSessionId.HasValue) return ("", 0);
        var msgs = await _db.Messages.Where(m => m.ChatSessionId == chatSessionId.Value).OrderByDescending(m => m.Timestamp).Take(limit).OrderBy(m => m.Timestamp).ToListAsync();
        if (!msgs.Any()) return ("", 0);
        var sb = new StringBuilder("[会話履歴]:\n");
        foreach (var m in msgs)
        {
            var clean = m.IsAi ? StripThinkingFromContent(m.Content) : m.Content;
            sb.Append($"{(m.IsAi ? "Assistant" : "User")}: {TruncateMessage(clean, 2000)}\n");
        }
        var latestUserMsgId = msgs.LastOrDefault(m => !m.IsAi)?.Id ?? 0; return (sb.ToString(), latestUserMsgId);
    }
}
