using Microsoft.EntityFrameworkCore;

namespace AiChatApp.Models;

[Index(nameof(UserId), nameof(SourceFile))]
public class LongTermMemory
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Content { get; set; } = string.Empty;
    public string Tags { get; set; } = string.Empty;
    public string? Relations { get; set; }
    public int RelevanceScore { get; set; } = 100;
    public int AccessCount { get; set; } = 0;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastAccessedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Point in time up to which decay has already been charged. Decay is computed from
    /// max(LastAccessedAt, LastDecayedAt), so repeated prune runs never charge the same days twice.</summary>
    public DateTime? LastDecayedAt { get; set; }
    public string? BoundAgentRole { get; set; }

    /// <summary>Backing markdown file under memory/user_{id}/ (files are the source of truth). Null for DB-only memories
    /// (save_memory tool, session-memory promotion). Was [NotMapped] until 2026-11, which silently broke file↔DB sync.</summary>
    public string? SourceFile { get; set; }

    /// <summary>Hindsight-style fact kind: world (objective fact), experience (something that happened with/to the user),
    /// preference (likes/rules/how to respond), opinion (subjective judgement, may change). Null for legacy rows.</summary>
    public string? FactType { get; set; }

    /// <summary>When the described event happened (not when it was recorded). Null for timeless facts; temporal recall
    /// falls back to CreatedAt.</summary>
    public DateTime? OccurredAt { get; set; }

    /// <summary>How many independent extractions/merges confirmed this memory (Hindsight "proof count").
    /// Bumped on near-duplicate merges instead of silently overwriting.</summary>
    public int EvidenceCount { get; set; } = 1;

    public User? User { get; set; }
}
