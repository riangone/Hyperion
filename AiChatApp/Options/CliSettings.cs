namespace AiChatApp.Options;

public class CliSettings
{
    public const string SectionName = "CliSettings";
    
    public int PreWarmPoolSize { get; set; } = 2;
    public int MaxConcurrentProcesses { get; set; } = 4;
    public int MaxConcurrentBackgroundProcesses { get; set; } = 2;
    public int WarmProcessTtlSeconds { get; set; } = 300;
}