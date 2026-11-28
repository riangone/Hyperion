using System.Diagnostics;

namespace AiChatApp.Services.Infrastructure.Adapters;

public class AntigravityProviderAdapter : BaseProviderAdapter
{
    public override bool CanHandle(string provider)
    {
        var p = provider.ToLowerInvariant();
        return p is "antigravity" or "gemini";
    }

    public override ProcessStartInfo CreateProcessStartInfo(ProviderLaunchContext context)
    {
        var psi = CreateBaseProcessStartInfo("antigravity", context.WorkingDirectory);
        var readOnly = context.Profile == ExecutionProfile.ReadOnly;

        if (!readOnly)
            psi.ArgumentList.Add("--dangerously-skip-permissions");
        psi.ArgumentList.Add("--print-timeout");
        psi.ArgumentList.Add("120m");
        if (!string.IsNullOrEmpty(context.Model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(context.Model);
        }
        return psi;
    }
}
