using System.Diagnostics;
using AiChatApp.Options;
using AiChatApp.Services.Infrastructure;
using AiChatApp.Services.Infrastructure.Adapters;
using AiChatApp.Services.Infrastructure.Parsing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiChatApp.Tests;

/// <summary>
/// Golden test for the IProviderAdapter refactor: the adapter-based SetupProcessInfo must produce
/// byte-identical FileName + ArgumentList to the pre-refactor switch (copied verbatim below as Legacy)
/// for every known provider. This is the security boundary (ReadOnly flags), so drift is not OK.
/// </summary>
public class ProviderAdapterGoldenTests
{
    private static CliExecutorService Create(string defaultProvider, IEnumerable<IProviderAdapter>? adapters = null) =>
        new(NullLogger<CliExecutorService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AiSettings:DefaultProvider"] = defaultProvider }).Build(),
            new ServiceCollection().BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(new CliSettings()),
            Array.Empty<ICliOutputParser>(),
            adapters);

    public static IEnumerable<object?[]> Matrix()
    {
        foreach (var p in new[] { "codex", "opencode", "claude", "claudecode", "copilot", "antigravity", "gemini", "CLAUDE" })
        foreach (var prof in new[] { ExecutionProfile.ReadOnly, ExecutionProfile.Workspace })
        foreach (var fmt in new string?[] { null, "json", "stream-json" })
        foreach (var model in new string?[] { null, "m1" })
            yield return new object?[] { p, prof, fmt, model };
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Adapter_MatchesLegacy_ForKnownProviders(string provider, ExecutionProfile profile, string? fmt, string? model)
    {
        using var svc = Create("opencode");
        var actual = svc.SetupProcessInfo(provider, "/tmp", fmt, model: model, variant: "v", thinking: true, systemPrompt: "SYS", profile: profile);
        var expected = Legacy("opencode", provider, "/tmp", fmt, model: model, variant: "v", thinking: true, systemPrompt: "SYS", profile: profile);
        Assert.Equal(expected.FileName, actual.FileName);
        Assert.Equal(expected.ArgumentList.ToArray(), actual.ArgumentList.ToArray());
        Assert.Equal(expected.WorkingDirectory, actual.WorkingDirectory);
        Assert.Equal("false", actual.EnvironmentVariables["ANTIGRAVITY_SANDBOX"]);
    }

    [Theory]
    [InlineData("claude", "claude")]
    [InlineData("antigravity", "antigravity")]
    [InlineData("codex", "codex")]
    public void UnknownProvider_FallsBackToDefaultProviderAdapter(string defaultProvider, string expectedFile)
    {
        using var svc = Create(defaultProvider);
        var psi = svc.SetupProcessInfo("some-unknown", "/tmp", profile: ExecutionProfile.ReadOnly);
        Assert.Equal(expectedFile, psi.FileName);
        Assert.DoesNotContain("--yolo", psi.ArgumentList); // never auto-approve for ReadOnly
        Assert.DoesNotContain("--dangerously-skip-permissions", psi.ArgumentList);
        Assert.DoesNotContain("--dangerously-bypass-approvals-and-sandbox", psi.ArgumentList);
    }

    [Fact]
    public void GenericAdapterRegisteredFirst_DoesNotShadowSpecificAdapters()
    {
        // DI registration order must not matter: Generic.CanHandle is always true.
        var adapters = new IProviderAdapter[] { new GenericFallbackProviderAdapter(), new ClaudeProviderAdapter(), new CodexProviderAdapter() };
        using var svc = Create("opencode", adapters);
        var psi = svc.SetupProcessInfo("claude", "/tmp", profile: ExecutionProfile.ReadOnly);
        Assert.Contains("plan", psi.ArgumentList);
        Assert.Contains("--permission-mode", psi.ArgumentList);
    }

    // ---- verbatim pre-refactor implementation (git 2457a4d), DefaultProvider lifted to a parameter ----
    private static ProcessStartInfo Legacy(string DefaultProvider, string provider, string? workingDirectory, string? outputFormat = null, bool agentMode = false, bool persistent = false, string? model = null, string? variant = null, bool thinking = false, string? systemPrompt = null, ExecutionProfile profile = ExecutionProfile.Workspace)
    {
        var targetProvider = provider.ToLowerInvariant();
        // ReadOnly (non-admin): launch WITHOUT the provider's auto-approve / bypass-sandbox flags so
        // the CLI itself blocks any filesystem mutation. This is the real enforcement boundary — the
        // upstream IsCodeModificationRequest regex is only a UX pre-check and is trivially bypassable.
        var readOnly = profile == ExecutionProfile.ReadOnly;
        string fileName = targetProvider switch
        {
            "copilot" => "copilot",
            "claudecode" => "claudecode",
            "claude" => "claude",
            "codex" => "codex",
            "opencode" => "opencode",
            "antigravity" => "antigravity",
            "gemini" => "antigravity",
            _ => (DefaultProvider.ToLowerInvariant() == "gemini" || DefaultProvider.ToLowerInvariant() == "antigravity") ? "antigravity" : DefaultProvider.ToLowerInvariant()
        };

        var processInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? Directory.GetCurrentDirectory()
        };

        processInfo.EnvironmentVariables["GEMINI_SANDBOX"] = "false";
        processInfo.EnvironmentVariables["GEMINI_CLI_TRUST_WORKSPACE"] = "true";
        processInfo.EnvironmentVariables["ANTIGRAVITY_SANDBOX"] = "false";
        processInfo.EnvironmentVariables["ANTIGRAVITY_CLI_TRUST_WORKSPACE"] = "true";

        if (targetProvider == "codex")
        {
            processInfo.ArgumentList.Add("exec");
            if (readOnly)
            {
                processInfo.ArgumentList.Add("--sandbox");
                processInfo.ArgumentList.Add("read-only");
            }
            else
            {
                processInfo.ArgumentList.Add("--dangerously-bypass-approvals-and-sandbox");
            }
            processInfo.ArgumentList.Add("--color");
            processInfo.ArgumentList.Add("never");
            processInfo.ArgumentList.Add("--json");
            if (!string.IsNullOrEmpty(model))
            {
                processInfo.ArgumentList.Add("--model");
                processInfo.ArgumentList.Add(model);
            }
        }
        else if (targetProvider == "opencode")
        {
            processInfo.ArgumentList.Add("run");
            processInfo.ArgumentList.Add("--format");
            processInfo.ArgumentList.Add("json");
            // Without this flag, opencode blocks indefinitely on "ask" permission prompts
            // (e.g. external_directory edit/write) that can never be answered on a piped,
            // non-interactive subprocess — the process hangs forever and the HTTP/SSE
            // request times out or waits until the parent process is killed.
            // ReadOnly omits it deliberately: a non-admin must not get auto-approved writes. A
            // write attempt then surfaces as a denied/failed tool call rather than silently mutating
            // the repo. (Read-only chat should not be triggering write tools in the first place.)
            if (!readOnly)
                processInfo.ArgumentList.Add("--dangerously-skip-permissions");
            if (!string.IsNullOrEmpty(model))
            {
                processInfo.ArgumentList.Add("-m");
                processInfo.ArgumentList.Add(model);
            }
            if (!string.IsNullOrEmpty(variant))
            {
                processInfo.ArgumentList.Add("--variant");
                processInfo.ArgumentList.Add(variant);
            }
            if (thinking)
            {
                processInfo.ArgumentList.Add("--thinking");
            }
        }
        else if (targetProvider == "copilot")
        {
            if (!readOnly)
                processInfo.ArgumentList.Add("--allow-all-tools");
            processInfo.ArgumentList.Add("--output-format");
            processInfo.ArgumentList.Add(outputFormat ?? "json");
        }
        else if (targetProvider == "antigravity" || targetProvider == "gemini" || fileName == "antigravity")
        {
            if (!readOnly)
                processInfo.ArgumentList.Add("--dangerously-skip-permissions");
            processInfo.ArgumentList.Add("--print-timeout");
            processInfo.ArgumentList.Add("120m");
            if (!string.IsNullOrEmpty(model))
            {
                processInfo.ArgumentList.Add("--model");
                processInfo.ArgumentList.Add(model);
            }
        }
        else
        {
            processInfo.ArgumentList.Add("-p");
            processInfo.ArgumentList.Add("");
            processInfo.ArgumentList.Add("--output-format");
            processInfo.ArgumentList.Add(outputFormat ?? "json");

            if (targetProvider == "claude" || fileName == "claude" || targetProvider == "claudecode" || fileName == "claudecode")
            {
                // ReadOnly → plan mode (can read/analyze but cannot edit/write/run mutating tools).
                // Workspace/Privileged → full bypass, matching the prior always-on behavior.
                if (readOnly)
                {
                    processInfo.ArgumentList.Add("--permission-mode");
                    processInfo.ArgumentList.Add("plan");
                }
                else
                {
                    processInfo.ArgumentList.Add("--dangerously-skip-permissions");
                }
                processInfo.ArgumentList.Add("--output-format");
                processInfo.ArgumentList.Add(outputFormat ?? "json");
                if (outputFormat == "stream-json") processInfo.ArgumentList.Add("--verbose");
                if (!string.IsNullOrEmpty(model))
                {
                    processInfo.ArgumentList.Add("--model");
                    processInfo.ArgumentList.Add(model);
                }
                // Pass the persona/tool instructions as a genuine system prompt instead of faking
                // "System: ...\n\nUser: ..." text in stdin — the latter reads as an embedded prompt
                // injection attempt to the model and triggers its injection-detection disclosure.
                // Use --system-prompt (full replace), not --append-system-prompt: appending keeps the
                // default Claude Code system prompt active, which still flags the persona/tool override
                // as an injection attempt even when delivered as genuine system-role content.
                if (!string.IsNullOrEmpty(systemPrompt))
                {
                    processInfo.ArgumentList.Add("--system-prompt");
                    processInfo.ArgumentList.Add(systemPrompt);
                }
            }
            else
            {
                if (!readOnly)
                    processInfo.ArgumentList.Add("--yolo");

                if (targetProvider != "gemini" && fileName == "gemini")
                {
                    processInfo.ArgumentList.Add("-m");
                    processInfo.ArgumentList.Add(provider);
                }
            }
        }

        return processInfo;
    }
}
