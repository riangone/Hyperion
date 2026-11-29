using AiChatApp.Data;
using AiChatApp.Models;
using Microsoft.EntityFrameworkCore;
using System.Text;

namespace AiChatApp.Services;

public class SessionMemoryService
{
    private readonly AppDbContext _db;
    private readonly MemoryFileService? _fileService;

    public SessionMemoryService(AppDbContext db, MemoryFileService? fileService = null)
    {
        _db = db;
        _fileService = fileService;
    }

    /// <summary>
    /// エージェントがメモリに書き込む
    /// </summary>
    public async Task WriteAsync(int sessionId, string agentName, string key, string value)
    {
        var entry = await _db.SessionMemories
            .FirstOrDefaultAsync(m => m.ChatSessionId == sessionId && m.Key == key);

        if (entry != null)
        {
            entry.Value = value;
            entry.AgentName = agentName;
            entry.CreatedAt = DateTime.UtcNow;
        }
        else
        {
            _db.SessionMemories.Add(new SessionMemory
            {
                ChatSessionId = sessionId,
                AgentName = agentName,
                Key = key,
                Value = value
            });
        }

        await _db.SaveChangesAsync();
    }

    private const int SessionMemoryContextLimit = 30;

    /// <summary>
    /// 全エージェントからメモリを読む（プロンプト注入用）。最新 30 件のみ取得してコンテキスト肥大を防ぐ。
    /// 顕式エージェント記憶（非 fact:*）を優先して枠を確保する。
    /// </summary>
    public async Task<string> ReadAllAsContextAsync(int sessionId)
    {
        // "__"-prefixed keys are internal bookkeeping (e.g. the rolling conversation summary, which is
        // injected into the history instead) and must not be duplicated into the system prompt.
        var rawMemories = await _db.SessionMemories
            .Where(m => m.ChatSessionId == sessionId && !m.Key.StartsWith("__"))
            .OrderByDescending(m => m.CreatedAt)
            .Take(SessionMemoryContextLimit * 2)
            .ToListAsync();

        if (rawMemories.Count == 0) return "";

        // Prioritize explicit agent memories over auto-extracted facts
        var explicitMemories = rawMemories.Where(m => !m.Key.StartsWith("fact:")).Take(SessionMemoryContextLimit).ToList();
        var remainingSlots = SessionMemoryContextLimit - explicitMemories.Count;
        var factMemories = remainingSlots > 0
            ? rawMemories.Where(m => m.Key.StartsWith("fact:")).Take(remainingSlots).ToList()
            : new List<SessionMemory>();

        var memories = explicitMemories.Concat(factMemories)
            .OrderBy(m => m.CreatedAt)
            .ToList();

        var sb = new StringBuilder("\n[SHARED SESSION MEMORY]:\n");
        foreach (var m in memories)
        {
            sb.AppendLine($"- {m.Key}: {m.Value} (by {m.AgentName})");
        }

        return sb.ToString();
    }

    private static readonly HashSet<string> LowValueKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "ok", "done", "acknowledged", "progress", "step", "result_summary", "note"
    };

    public async Task PromoteToLongTermAsync(int sessionId, int userId)
    {
        var memories = await _db.SessionMemories
            .Where(m => m.ChatSessionId == sessionId && !m.IsPromoted && !m.Key.StartsWith("__"))
            .ToListAsync();

        foreach (var m in memories)
        {
            if (LowValueKeys.Contains(m.Key)) continue;
            if (string.IsNullOrWhiteSpace(m.Value) || m.Value.Length < 10) continue;

            var newMem = new LongTermMemory
            {
                UserId = userId,
                Content = $"[Session:{sessionId}] {m.Key}: {m.Value}",
                Tags = $"session_{sessionId},{m.Key}",
                BoundAgentRole = m.AgentName,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            if (_fileService != null)
            {
                await _fileService.WriteAsync(newMem);
            }
            else
            {
                _db.LongTermMemories.Add(newMem);
            }
            m.IsPromoted = true;
        }

        await _db.SaveChangesAsync();
    }
}
