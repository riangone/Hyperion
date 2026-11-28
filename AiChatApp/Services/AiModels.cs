namespace AiChatApp.Services;

public enum ContextDepth { Light, Standard, Full }

public record AgentDefinition(string Name, string DisplayName, string Description, string SystemPrompt, string Goal = "", string Backstory = "", string? PreferredProvider = null, string? PreferredModel = null, string? PreferredVariant = null);
