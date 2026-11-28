using System.Diagnostics;

namespace AiChatApp.Services.Infrastructure.Adapters;

public class ClaudeProviderAdapter : BaseProviderAdapter
{
    public override bool CanHandle(string provider)
    {
        var p = provider.ToLowerInvariant();
        return p is "claude" or "claudecode";
    }

    public override ProcessStartInfo CreateProcessStartInfo(ProviderLaunchContext context)
    {
        var fileName = context.Provider.ToLowerInvariant() == "claudecode" ? "claudecode" : "claude";
        var psi = CreateBaseProcessStartInfo(fileName, context.WorkingDirectory);
        var readOnly = context.Profile == ExecutionProfile.ReadOnly;

        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add("");
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add(context.OutputFormat ?? "json");

        if (readOnly)
        {
            psi.ArgumentList.Add("--permission-mode");
            psi.ArgumentList.Add("plan");
        }
        else
        {
            psi.ArgumentList.Add("--dangerously-skip-permissions");
        }
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add(context.OutputFormat ?? "json");
        if (context.OutputFormat == "stream-json") psi.ArgumentList.Add("--verbose");
        if (!string.IsNullOrEmpty(context.Model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(context.Model);
        }
        if (!string.IsNullOrEmpty(context.SystemPrompt))
        {
            psi.ArgumentList.Add("--system-prompt");
            psi.ArgumentList.Add(context.SystemPrompt);
        }
        return psi;
    }
}
