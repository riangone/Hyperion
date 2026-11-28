using System.Diagnostics;

namespace AiChatApp.Services.Infrastructure.Adapters;

public class GenericFallbackProviderAdapter : BaseProviderAdapter
{
    public override bool CanHandle(string provider) => true;

    public override ProcessStartInfo CreateProcessStartInfo(ProviderLaunchContext context)
    {
        var targetProvider = context.Provider.ToLowerInvariant();
        var fileName = targetProvider switch
        {
            "copilot" => "copilot",
            "claudecode" => "claudecode",
            "claude" => "claude",
            "codex" => "codex",
            "opencode" => "opencode",
            "antigravity" => "antigravity",
            "gemini" => "antigravity",
            _ => (context.DefaultProvider.ToLowerInvariant() is "gemini" or "antigravity") ? "antigravity" : context.DefaultProvider.ToLowerInvariant()
        };

        var psi = CreateBaseProcessStartInfo(fileName, context.WorkingDirectory);
        var readOnly = context.Profile == ExecutionProfile.ReadOnly;

        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add("");
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add(context.OutputFormat ?? "json");
        if (!readOnly)
            psi.ArgumentList.Add("--yolo");
        return psi;
    }
}
