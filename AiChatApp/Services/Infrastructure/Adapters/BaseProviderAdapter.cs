using System.Diagnostics;

namespace AiChatApp.Services.Infrastructure.Adapters;

public abstract class BaseProviderAdapter : IProviderAdapter
{
    public abstract bool CanHandle(string provider);
    public abstract ProcessStartInfo CreateProcessStartInfo(ProviderLaunchContext context);

    protected static ProcessStartInfo CreateBaseProcessStartInfo(string fileName, string? workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? Directory.GetCurrentDirectory()
        };

        psi.EnvironmentVariables["GEMINI_SANDBOX"] = "false";
        psi.EnvironmentVariables["GEMINI_CLI_TRUST_WORKSPACE"] = "true";
        psi.EnvironmentVariables["ANTIGRAVITY_SANDBOX"] = "false";
        psi.EnvironmentVariables["ANTIGRAVITY_CLI_TRUST_WORKSPACE"] = "true";

        return psi;
    }
}
