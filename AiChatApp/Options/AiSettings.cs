namespace AiChatApp.Options;

public class AiSettings
{
    public const string SectionName = "AiSettings";

    public string DefaultProvider { get; set; } = "opencode";
    public string FallbackProvider { get; set; } = "opencode";
    public int TimeoutSeconds { get; set; } = 300;
    public int AgentTimeoutSeconds { get; set; } = 1800;
    public SystemPromptSettings SystemPrompts { get; set; } = new();
}

public class SystemPromptSettings
{
    public string Default { get; set; } = "";
    public string TitleGenerator { get; set; } = "";
    public string MemoryInstruction { get; set; } = "";
    /// <summary>Optional persona name used in the closing [REMINDER]; set it with a named persona in appsettings.Local.json.</summary>
    public string AssistantName { get; set; } = "";
}
