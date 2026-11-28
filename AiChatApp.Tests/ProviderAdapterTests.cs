using AiChatApp.Services.Infrastructure;
using AiChatApp.Services.Infrastructure.Adapters;

namespace AiChatApp.Tests;

public class ProviderAdapterTests
{
    [Fact]
    public void CodexProviderAdapter_CanHandle_MatchesCodex()
    {
        var adapter = new CodexProviderAdapter();
        Assert.True(adapter.CanHandle("codex"));
        Assert.True(adapter.CanHandle("CODEX"));
        Assert.False(adapter.CanHandle("claude"));
    }

    [Fact]
    public void OpenCodeProviderAdapter_CanHandle_MatchesVariants()
    {
        var adapter = new OpenCodeProviderAdapter();
        Assert.True(adapter.CanHandle("opencode"));
        Assert.True(adapter.CanHandle("open-code"));
        Assert.False(adapter.CanHandle("gemini"));
    }

    [Fact]
    public void ClaudeProviderAdapter_CanHandle_MatchesClaudeVariants()
    {
        var adapter = new ClaudeProviderAdapter();
        Assert.True(adapter.CanHandle("claude"));
        Assert.True(adapter.CanHandle("claudecode"));
        Assert.False(adapter.CanHandle("opencode"));
    }

    [Fact]
    public void AntigravityProviderAdapter_CanHandle_MatchesGeminiAndAntigravity()
    {
        var adapter = new AntigravityProviderAdapter();
        Assert.True(adapter.CanHandle("antigravity"));
        Assert.True(adapter.CanHandle("gemini"));
        Assert.False(adapter.CanHandle("codex"));
    }

    [Fact]
    public void CodexProviderAdapter_CreatesCorrectArguments_ForReadOnlyAndWorkspace()
    {
        var adapter = new CodexProviderAdapter();

        var readOnlyCtx = new ProviderLaunchContext(
            Provider: "codex",
            WorkingDirectory: "/tmp",
            OutputFormat: "json",
            AgentMode: false,
            Persistent: false,
            Model: "o3-mini",
            Variant: null,
            Thinking: false,
            SystemPrompt: null,
            Profile: ExecutionProfile.ReadOnly,
            DefaultProvider: "opencode"
        );

        var psiReadOnly = adapter.CreateProcessStartInfo(readOnlyCtx);
        Assert.Contains("--sandbox", psiReadOnly.ArgumentList);
        Assert.Contains("read-only", psiReadOnly.ArgumentList);
        Assert.Contains("--model", psiReadOnly.ArgumentList);
        Assert.Contains("o3-mini", psiReadOnly.ArgumentList);
        Assert.DoesNotContain("--dangerously-bypass-approvals-and-sandbox", psiReadOnly.ArgumentList);

        var wsCtx = readOnlyCtx with { Profile = ExecutionProfile.Workspace };
        var psiWs = adapter.CreateProcessStartInfo(wsCtx);
        Assert.Contains("--dangerously-bypass-approvals-and-sandbox", psiWs.ArgumentList);
        Assert.DoesNotContain("--sandbox", psiWs.ArgumentList);
    }

    [Fact]
    public void DshProviderAdapter_CanHandle_AndCreatesHeadlessArguments()
    {
        var adapter = new DshProviderAdapter();
        Assert.True(adapter.CanHandle("dsh"));
        Assert.True(adapter.CanHandle("deepseek-dsh"));
        Assert.False(adapter.CanHandle("deepseek"));
        Assert.False(adapter.CanHandle("opencode"));

        var readOnlyCtx = new ProviderLaunchContext(
            Provider: "dsh",
            WorkingDirectory: "/tmp",
            OutputFormat: "json",
            AgentMode: false,
            Persistent: false,
            Model: "deepseek-v4-pro",
            Variant: "high",
            Thinking: false,
            SystemPrompt: null,
            Profile: ExecutionProfile.ReadOnly,
            DefaultProvider: "antigravity"
        );

        var psiRo = adapter.CreateProcessStartInfo(readOnlyCtx);
        Assert.Equal("dsh", psiRo.FileName);
        Assert.Equal(new[] { "--profile", "headless", "--json", "--permission-mode", "read-only", "--approval-policy", "never", "-" }, psiRo.ArgumentList);
        Assert.Equal("deepseek-v4-pro", psiRo.EnvironmentVariables["DSH_MODEL"]);
        Assert.Equal("disabled", psiRo.EnvironmentVariables["DSH_THINKING"]);
        Assert.Equal("off", psiRo.EnvironmentVariables["DSH_REASONING_EFFORT"]);

        var wsCtx = readOnlyCtx with { Profile = ExecutionProfile.Workspace, Thinking = true };
        var psiWs = adapter.CreateProcessStartInfo(wsCtx);
        Assert.Equal(new[] { "--profile", "headless", "--json", "--permission-mode", "danger-full-access", "--approval-policy", "never", "-" }, psiWs.ArgumentList);
        Assert.Equal("enabled", psiWs.EnvironmentVariables["DSH_THINKING"]);
        Assert.Equal("high", psiWs.EnvironmentVariables["DSH_REASONING_EFFORT"]);
    }
}
