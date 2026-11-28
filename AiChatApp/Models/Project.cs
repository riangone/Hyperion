using System.ComponentModel.DataAnnotations;

namespace AiChatApp.Models;

public class Project
{
    public int Id { get; set; }
    
    [Required]
    public string Name { get; set; } = string.Empty;
    
    [Required]
    public string RootPath { get; set; } = string.Empty;
    
    public int UserId { get; set; }

    // Loop Engineering "/goal": プロジェクトの長期目標。設定されている場合、
    // ProjectPulseService/PulseActionService はこの目標を達成するまで
    // （EvalThreshold を満たす1回の変更だけで終わらせず）同一 worktree 内で
    // 独立した判定役（Goal Judge）が「達成した」と確認するまでイテレーションを続ける。
    public string? PulseGoal { get; set; }

    // ===== Goal 生命周期(loop-gaps ⑤)=====
    // PulseGoal 非空時的状态机: "active" | "achieved" | "abandoned"。
    // null/空 = 无目标。goal 循环只在 active 时进入。
    public string? PulseGoalStatus { get; set; }

    // 目标生命周期内累计消耗的迭代次数(每次 CooperateAsync 调用 = 1)。
    // 在昂贵调用【之前】自增并落库,进程崩溃不产生免费迭代。
    public int PulseGoalIterationsUsed { get; set; }

    // 目标专属分支。首次 goal pulse 时创建(goal/{projectId}-{yyyyMMddHHmmss}),
    // 之后所有 goal pulse / resume 复用,保证进度跨 pulse 累积。
    public string? PulseGoalBranch { get; set; }

    // 最近一次独立 judge 的意见。跨 pulse 传递反馈用(resume 时作为首轮 lastJudgeNotes 种子)。
    public string? PulseGoalLastNotes { get; set; }

    public DateTime? PulseGoalSetAt { get; set; }
    public DateTime? PulseGoalCompletedAt { get; set; }   // achieved/abandoned 的时刻

    /// <summary>
    /// Comma-separated list of pulse sources enabled for this project (null = all defaults).
    /// e.g., "git_commit,webhook"
    /// </summary>
    public string? EnabledPulseSources { get; set; }

    // Project-level AI configuration (replaces per-project multi-role AgentProfiles)
    public string? SystemPrompt { get; set; }
    public string? PreferredProvider { get; set; }
    public string? PreferredModel { get; set; }
    public string? PreferredVariant { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // Navigation properties
    public List<AgentProfile> Agents { get; set; } = new();
    public List<ChatSession> ChatSessions { get; set; } = new();
}
