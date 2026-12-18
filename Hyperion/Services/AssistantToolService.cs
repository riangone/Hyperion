using System.Text.Json;
using System.Text.RegularExpressions;
using Hyperion.Data;
using Hyperion.Models;
using Hyperion.Services.Memory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Hyperion.Services;

public record ToolCallResult(string ToolName, bool Success, string Message, string? HtmlBadge = null);

public class AssistantToolService
{
    private readonly AppDbContext _db;
    private readonly MemoryFileService? _fileService;
    private readonly ILogger<AssistantToolService> _logger;

    private static readonly Regex ToolCallRegex = new(@"<tool_call>(.*?)</tool_call>", RegexOptions.Singleline | RegexOptions.Compiled);

    public AssistantToolService(AppDbContext db, ILogger<AssistantToolService> logger, MemoryFileService? fileService = null)
    {
        _db = db;
        _logger = logger;
        _fileService = fileService;
    }

    public (string CleanResponse, List<ToolCallResult> Results) ExtractAndStrip(string response)
    {
        var results = new List<ToolCallResult>();
        var clean = ToolCallRegex.Replace(response, m =>
        {
            results.Add(new ToolCallResult(m.Value, false, "pending"));
            return "";
        });
        results.Clear();
        var toolCalls = ToolCallRegex.Matches(response);
        foreach (Match match in toolCalls)
        {
            try
            {
                var json = match.Groups[1].Value.Trim();
                var doc = JsonDocument.Parse(json);
                var name = doc.RootElement.GetProperty("name").GetString() ?? "";
                var args = doc.RootElement.TryGetProperty("args", out var a) ? a : default;
                results.Add(new ToolCallResult(name, false, json));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse tool_call: {Raw}", match.Value);
            }
        }
        return (ToolCallRegex.Replace(response, "").Trim(), results);
    }

    public async Task<List<ToolCallResult>> ExecuteToolCallsAsync(string response, int userId, bool isAdmin = false)
    {
        var results = new List<ToolCallResult>();
        var toolCalls = ToolCallRegex.Matches(response);

        foreach (Match match in toolCalls)
        {
            try
            {
                var json = match.Groups[1].Value.Trim();
                var doc = JsonDocument.Parse(json);
                var name = doc.RootElement.GetProperty("name").GetString() ?? "";
                var args = doc.RootElement.TryGetProperty("args", out var a) ? a : default;

                var result = name switch
                {
                    "create_todo" => await CreateTodoAsync(args, userId),
                    "save_note" => await SaveNoteAsync(args, userId),
                    "save_memory" => await SaveMemoryAsync(args, userId),
                    "propose_skill" => await ProposeSkillAsync(args, userId),
                    "update_skill" => await UpdateSkillAsync(args, userId),
                    _ => new ToolCallResult(name, false, $"Unknown tool: {name}")
                };
                results.Add(result);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Tool call execution failed for: {Raw}", match.Value);
                results.Add(new ToolCallResult("unknown", false, $"Error: {ex.Message}"));
            }
        }

        return results;
    }

    private async Task<ToolCallResult> CreateTodoAsync(JsonElement args, int userId)
    {
        var title = args.TryGetProperty("title", out var t) ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(title))
            return new ToolCallResult("create_todo", false, "Missing title");

        var dueDate = args.TryGetProperty("due_date", out var dd) ? dd.GetString() : null;
        DateTime? parsedDue = null;
        if (!string.IsNullOrEmpty(dueDate) && DateTime.TryParse(dueDate, out var d)) parsedDue = d.ToUniversalTime();

        var item = new TodoItem
        {
            Title = title,
            UserId = userId,
            CreatedAt = DateTime.UtcNow,
            DueDate = parsedDue
        };
        _db.TodoItems.Add(item);
        await _db.SaveChangesAsync();

        var badge = $"<div class=\"tool-action-badge\"><span class=\"badge badge-success gap-1\">✓ タスク作成: {System.Net.WebUtility.HtmlEncode(title)}</span></div>";
        return new ToolCallResult("create_todo", true, $"Created todo: {title}", badge);
    }

    private async Task<ToolCallResult> SaveNoteAsync(JsonElement args, int userId)
    {
        var title = args.TryGetProperty("title", out var t) ? t.GetString() : "AI Note";
        var content = args.TryGetProperty("content", out var c) ? c.GetString() : "";

        var note = new Note
        {
            Title = title ?? "AI Note",
            Content = content ?? "",
            UserId = userId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _db.Notes.Add(note);
        await _db.SaveChangesAsync();

        var badge = $"<div class=\"tool-action-badge\"><span class=\"badge badge-info gap-1\">✓ ノート保存: {System.Net.WebUtility.HtmlEncode(title)}</span></div>";
        return new ToolCallResult("save_note", true, $"Saved note: {title}", badge);
    }

    private async Task<ToolCallResult> SaveMemoryAsync(JsonElement args, int userId)
    {
        var content = args.TryGetProperty("content", out var c) ? c.GetString() : null;
        if (string.IsNullOrWhiteSpace(content))
            return new ToolCallResult("save_memory", false, "Missing content");

        var tags = args.TryGetProperty("tags", out var tg) ? tg.GetString() : "";
        var tagList = string.IsNullOrEmpty(tags) ? new List<string>() : tags.Split(',').Select(t => t.Trim()).Where(t => !string.IsNullOrEmpty(t)).ToList();
        var incomingGrams = MemorySimilarity.Trigrams(content);

        LongTermMemory? existing = null;
        double bestScore = 0;
        double newInOld = 0;

        List<LongTermMemory> userMemories;
        if (_fileService != null)
        {
            userMemories = (await _fileService.GetMemoriesForUserAsync(userId)).Where(m => m.UserId == userId).ToList();
        }
        else
        {
            userMemories = await _db.LongTermMemories.Where(m => m.UserId == userId).ToListAsync();
        }

        foreach (var m in userMemories)
        {
            var g = MemorySimilarity.Trigrams(m.Content);
            if (!MemorySimilarity.IsNearDuplicate(incomingGrams, g)) continue;
            var (j, containment) = MemorySimilarity.Compare(incomingGrams, g);
            var score = Math.Max(j, containment);
            if (score > bestScore)
            {
                bestScore = score;
                existing = m;
                newInOld = incomingGrams.Count <= g.Count ? containment : 0;
            }
        }

        if (_fileService != null)
        {
            var memory = existing ?? new LongTermMemory
            {
                UserId = userId,
                Tags = string.Join(",", tagList),
                CreatedAt = DateTime.UtcNow
            };
            if (existing != null)
            {
                if (newInOld < MemorySimilarity.DefaultContainment)
                    memory.Content = content;
                if (tagList.Any())
                {
                    var existingTags = (memory.Tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).ToHashSet();
                    foreach (var t in tagList) existingTags.Add(t);
                    memory.Tags = string.Join(",", existingTags);
                }
            }
            else
            {
                memory.Content = content;
            }
            memory.UpdatedAt = DateTime.UtcNow;
            await _fileService.WriteAsync(memory);
        }
        else
        {
            if (existing != null)
            {
                if (newInOld < MemorySimilarity.DefaultContainment)
                    existing.Content = content;
                if (tagList.Any())
                {
                    var existingTags = (existing.Tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).ToHashSet();
                    foreach (var t in tagList) existingTags.Add(t);
                    existing.Tags = string.Join(",", existingTags);
                }
                existing.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                var memory = new LongTermMemory
                {
                    Content = content,
                    Tags = string.Join(",", tagList),
                    UserId = userId,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                _db.LongTermMemories.Add(memory);
            }
            await _db.SaveChangesAsync();
        }

        var badge = $"<div class=\"tool-action-badge\"><span class=\"badge badge-warning gap-1\">✓ 記憶保存完了</span></div>";
        return new ToolCallResult("save_memory", true, "Memory saved", badge);
    }

    private async Task<ToolCallResult> ProposeSkillAsync(JsonElement args, int userId)
    {
        var name = args.TryGetProperty("name", out var n) ? n.GetString()?.Trim() : null;
        var description = args.TryGetProperty("description", out var d) ? d.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(description))
            return new ToolCallResult("propose_skill", false, "Missing name or description");

        var triggerKeywords = args.TryGetProperty("trigger_keywords", out var tk) ? tk.GetString()?.Trim() ?? "" : "";
        var boundRole = args.TryGetProperty("bound_agent_role", out var br) ? br.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(boundRole)) boundRole = null;

        var existing = await _db.Skills.FirstOrDefaultAsync(s => s.UserId == userId && s.Name == name);
        if (existing != null)
        {
            existing.Description = description;
            if (!string.IsNullOrWhiteSpace(triggerKeywords)) existing.TriggerKeywords = triggerKeywords;
            if (boundRole != null) existing.BoundAgentRole = boundRole;
            await _db.SaveChangesAsync();
            var updBadge = $"<div class=\"tool-action-badge\"><span class=\"badge badge-secondary gap-1\">✓ Skill 更新: {System.Net.WebUtility.HtmlEncode(name)}</span></div>";
            return new ToolCallResult("propose_skill", true, $"Updated skill: {name}", updBadge);
        }

        var skill = new Skill
        {
            UserId = userId,
            Name = name,
            Description = description,
            TriggerKeywords = triggerKeywords,
            BoundAgentRole = boundRole,
            IsEnabled = true,
            IsAutoGenerated = true,
            IsApproved = false
        };
        _db.Skills.Add(skill);
        await _db.SaveChangesAsync();

        var badge = $"<div class=\"tool-action-badge\"><span class=\"badge badge-accent gap-1\">★ Skill 草稿生成 (待审批): {System.Net.WebUtility.HtmlEncode(name)}</span></div>";
        return new ToolCallResult("propose_skill", true, $"Proposed draft skill: {name}", badge);
    }

    private async Task<ToolCallResult> UpdateSkillAsync(JsonElement args, int userId)
    {
        var name = args.TryGetProperty("name", out var n) ? n.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(name))
            return new ToolCallResult("update_skill", false, "Missing name");

        var skill = await _db.Skills.FirstOrDefaultAsync(s => s.UserId == userId && s.Name == name);
        if (skill == null)
            return new ToolCallResult("update_skill", false, $"Skill not found: {name}");

        var description = args.TryGetProperty("description", out var d) ? d.GetString()?.Trim() : null;
        var appendNote = args.TryGetProperty("append_note", out var an) ? an.GetString()?.Trim() : null;
        var triggerKeywords = args.TryGetProperty("trigger_keywords", out var tk) ? tk.GetString()?.Trim() : null;

        if (!string.IsNullOrWhiteSpace(description))
        {
            skill.Description = description;
        }
        else if (!string.IsNullOrWhiteSpace(appendNote))
        {
            skill.Description = string.IsNullOrWhiteSpace(skill.Description)
                ? appendNote
                : $"{skill.Description.TrimEnd()}\n- {appendNote}";
        }

        if (!string.IsNullOrWhiteSpace(triggerKeywords))
        {
            var merged = (skill.TriggerKeywords ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(k => k.Trim())
                .Concat(triggerKeywords.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(k => k.Trim()))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            skill.TriggerKeywords = string.Join(", ", merged);
        }

        await _db.SaveChangesAsync();
        var badge = $"<div class=\"tool-action-badge\"><span class=\"badge badge-secondary gap-1\">✓ Skill 迭代更新: {System.Net.WebUtility.HtmlEncode(name)}</span></div>";
        return new ToolCallResult("update_skill", true, $"Updated skill: {name}", badge);
    }

    public static string StripToolCalls(string response) =>
        ToolCallRegex.Replace(response, "").Trim();

    public static string BuildResultsHtml(List<ToolCallResult> results)
    {
        if (!results.Any(r => r.Success)) return "";
        var badges = results.Where(r => r.Success && r.HtmlBadge != null).Select(r => r.HtmlBadge!);
        return string.Join("", badges);
    }
}
