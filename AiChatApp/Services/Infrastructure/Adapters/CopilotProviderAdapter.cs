using System.Diagnostics;

namespace AiChatApp.Services.Infrastructure.Adapters;

public class CopilotProviderAdapter : BaseProviderAdapter
{
    public override bool CanHandle(string provider) =>
        provider.Equals("copilot", StringComparison.OrdinalIgnoreCase);

    public override ProcessStartInfo CreateProcessStartInfo(ProviderLaunchContext context)
    {
        var psi = CreateBaseProcessStartInfo("copilot", context.WorkingDirectory);
        var readOnly = context.Profile == ExecutionProfile.ReadOnly;

        if (!readOnly)
            psi.ArgumentList.Add("--allow-all-tools");
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add(context.OutputFormat ?? "json");
        return psi;
    }
}
