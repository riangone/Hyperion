using System.Diagnostics;

namespace AiChatApp.Services.Infrastructure.Adapters;

public record ProviderLaunchContext(
    string Provider,
    string? WorkingDirectory,
    string? OutputFormat,
    bool AgentMode,
    bool Persistent,
    string? Model,
    string? Variant,
    bool Thinking,
    string? SystemPrompt,
    ExecutionProfile Profile,
    string DefaultProvider
);

public interface IProviderAdapter
{
    bool CanHandle(string provider);
    ProcessStartInfo CreateProcessStartInfo(ProviderLaunchContext context);
}
