using System.Diagnostics;

namespace AiChatApp.Services.Infrastructure.Adapters;

public class OpenCodeProviderAdapter : BaseProviderAdapter
{
    public override bool CanHandle(string provider) =>
        provider.Equals("opencode", StringComparison.OrdinalIgnoreCase) ||
        provider.Equals("open-code", StringComparison.OrdinalIgnoreCase);

    public override ProcessStartInfo CreateProcessStartInfo(ProviderLaunchContext context)
    {
        var psi = CreateBaseProcessStartInfo("opencode", context.WorkingDirectory);
        var readOnly = context.Profile == ExecutionProfile.ReadOnly;

        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("--format");
        psi.ArgumentList.Add("json");
        if (!readOnly)
            psi.ArgumentList.Add("--dangerously-skip-permissions");
        if (!string.IsNullOrEmpty(context.Model))
        {
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add(context.Model);
        }
        if (!string.IsNullOrEmpty(context.Variant))
        {
            psi.ArgumentList.Add("--variant");
            psi.ArgumentList.Add(context.Variant);
        }
        if (context.Thinking)
        {
            psi.ArgumentList.Add("--thinking");
        }
        return psi;
    }
}
