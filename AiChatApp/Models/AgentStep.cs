namespace AiChatApp.Models;

public class AgentStep
{
    public int Id { get; set; }
    public int MessageId { get; set; }                      // 紐づくAIメッセージ
    public string Role { get; set; } = string.Empty;        // "Orchestrator" | "Executor" | "Reviewer"
    public string Model { get; set; } = string.Empty;       // 使用したモデル名 (e.g. gemini-1.5-pro, claude-3-opus)
    public string Provider { get; set; } = string.Empty;     // 実際に実行したプロバイダー (gemini/claude/copilot/codex/opencode)
    public int PromptTokens { get; set; }                   // プロンプトToken
    public int CompletionTokens { get; set; }               // 回答Token
    public int TotalTokens { get; set; }                    // 合計Token
    public string Persona { get; set; } = string.Empty;     // 使用したシステムプロンプト
    public string Input { get; set; } = string.Empty;       // このエージェントへの入力
    public string Output { get; set; } = string.Empty;      // このエージェントの出力
    public int AttemptNumber { get; set; } = 1;             // 差し戻し時は 2, 3...
    public bool WasAccepted { get; set; } = true;           // Reviewerが承認したか
    public int DurationMs { get; set; }                     // 実行時間（ミリ秒）
    public int? PromptVariantId { get; set; }               // 使用したプロンプト変体 (null = ベースラインテンプレート)
    public int? PipelineVariantId { get; set; }             // 使用したパイプライン構造変体 (Loop 3)
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Message? Message { get; set; }
}
