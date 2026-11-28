using System.Diagnostics;

namespace AiChatApp.Services.Infrastructure.Adapters;

public class CodexProviderAdapter : BaseProviderAdapter
{
    public override bool CanHandle(string provider) =>
        provider.Equals("codex", StringComparison.OrdinalIgnoreCase);

    public override ProcessStartInfo CreateProcessStartInfo(ProviderLaunchContext context)
    {
        var psi = CreateBaseProcessStartInfo("codex", context.WorkingDirectory);
        var readOnly = context.Profile == ExecutionProfile.ReadOnly;

        psi.ArgumentList.Add("exec");
        if (readOnly)
        {
            psi.ArgumentList.Add("--sandbox");
            psi.ArgumentList.Add("read-only");
        }
        else
        {
            psi.ArgumentList.Add("--dangerously-bypass-approvals-and-sandbox");
        }
        psi.ArgumentList.Add("--color");
        psi.ArgumentList.Add("never");
        psi.ArgumentList.Add("--json");
        if (!string.IsNullOrEmpty(context.Model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(context.Model);
        }
        return psi;
    }
}
