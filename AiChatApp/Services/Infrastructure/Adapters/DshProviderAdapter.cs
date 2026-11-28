using System.Diagnostics;

namespace AiChatApp.Services.Infrastructure.Adapters;

public class DshProviderAdapter : BaseProviderAdapter
{
    private readonly IConfiguration? _config;

    public DshProviderAdapter(IConfiguration? config = null)
    {
        _config = config;
    }

    public override bool CanHandle(string provider) =>
        provider.Equals("dsh", StringComparison.OrdinalIgnoreCase) ||
        provider.Equals("deepseek-dsh", StringComparison.OrdinalIgnoreCase);

    public override ProcessStartInfo CreateProcessStartInfo(ProviderLaunchContext context)
    {
        var psi = CreateBaseProcessStartInfo("dsh", context.WorkingDirectory);
        var readOnly = context.Profile == ExecutionProfile.ReadOnly;

        var apiKey = _config?["DeepSeek:ApiKey"];
        if (!string.IsNullOrWhiteSpace(apiKey))
            psi.EnvironmentVariables["DEEPSEEK_API_KEY"] = apiKey;

        var defaultModel = _config?["AiSettings:DshDefaultModel"] ?? _config?["DeepSeek:DefaultModel"] ?? "deepseek-flash";
        var effectiveModel = string.IsNullOrWhiteSpace(context.Model) ? defaultModel : context.Model;

        psi.EnvironmentVariables["DSH_PROVIDER"] = "deepseek-official";
        psi.EnvironmentVariables["DSH_MODEL"] = effectiveModel;
        psi.EnvironmentVariables["DSH_THINKING"] = context.Thinking ? "enabled" : "disabled";
        psi.EnvironmentVariables["DSH_REASONING_EFFORT"] = context.Thinking
            ? (!string.IsNullOrWhiteSpace(context.Variant) ? context.Variant : "low")
            : "off";

        psi.ArgumentList.Add("--profile");
        psi.ArgumentList.Add("headless");
        psi.ArgumentList.Add("--json");
        psi.ArgumentList.Add("--permission-mode");
        psi.ArgumentList.Add(readOnly ? "read-only" : "danger-full-access");
        psi.ArgumentList.Add("--approval-policy");
        psi.ArgumentList.Add("never");
        psi.ArgumentList.Add("-");

        return psi;
    }
}
