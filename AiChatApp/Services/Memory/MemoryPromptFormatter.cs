using AiChatApp.Models;

namespace AiChatApp.Services.Memory;

/// <summary>
/// Renders a memory for prompt injection with its time anchor, kind and corroboration, e.g.
/// "[2026-11-03 · preference · ×3] 回复要简洁". Without the date the model cannot tell a stale decision from a current
/// one, and without the type it treats opinions as facts (Hindsight keeps these separate for the same reason).
/// </summary>
public static class MemoryPromptFormatter
{
    public static readonly string[] FactTypes = { "world", "experience", "preference", "opinion" };

    public static string? NormalizeFactType(string? t)
    {
        if (string.IsNullOrWhiteSpace(t)) return null;
        t = t.Trim().ToLowerInvariant();
        return FactTypes.Contains(t) ? t : t switch
        {
            "fact" or "knowledge" => "world",
            "event" or "episode" or "decision" => "experience",
            "rule" or "instruction" or "constraint" => "preference",
            "belief" or "judgement" or "judgment" => "opinion",
            _ => null,
        };
    }

    public static string Prefix(LongTermMemory m)
    {
        var parts = new List<string> { (m.OccurredAt ?? m.CreatedAt).ToString("yyyy-MM-dd") };
        if (m.FactType is { Length: > 0 } t && t != "world") parts.Add(t);
        if (m.EvidenceCount > 1) parts.Add($"×{m.EvidenceCount}");
        return "[" + string.Join(" · ", parts) + "] ";
    }

    public static string Format(LongTermMemory m, string content) => Prefix(m) + content;
}
