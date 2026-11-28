using Microsoft.Extensions.Configuration;
using AiChatApp.Services.Infrastructure;

namespace AiChatApp.Tests;

public class ProviderRegistryTests
{
    [Theory]
    [InlineData("gemini", null, "Antigravity")]
    [InlineData("antigravity", null, "Antigravity")]
    [InlineData("claude", null, "Claude")]
    [InlineData("claudecode", null, "Claude")]
    [InlineData("codex", null, "Codex")]
    [InlineData("opencode", null, "OpenCode")]
    [InlineData("dsh", null, "Dsh")]
    [InlineData("deepseek-dsh", null, "Dsh")]
    [InlineData("copilot", null, "Copilot")]
    [InlineData("lmstudio", null, "LmStudio")]
    [InlineData("llamacpp", null, "LlamaCpp")]
    [InlineData("unknown_provider", null, "Other")]
    public void NormalizeProvider_IdentifiesProviderCorrectly(string provider, string? model, string expected)
    {
        var result = ProviderRegistry.NormalizeProvider(provider, model);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Quotas_ContainsDefinitionsForCoreProviders()
    {
        Assert.True(ProviderRegistry.Quotas.ContainsKey("Antigravity"));
        Assert.True(ProviderRegistry.Quotas.ContainsKey("Claude"));
        Assert.True(ProviderRegistry.Quotas.ContainsKey("OpenCode"));
        Assert.True(ProviderRegistry.Quotas["Antigravity"] > 0);
    }

    [Fact]
    public void GetQuota_ConfigOverridesDefault_AndNullProviderIsSafe()
    {
        var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AiSettings:Quotas:Claude"] = "123" }).Build();
        Assert.Equal(123, ProviderRegistry.GetQuota(cfg, "Claude"));
        Assert.Equal(ProviderRegistry.Quotas["Codex"], ProviderRegistry.GetQuota(cfg, "Codex"));
        Assert.Equal(1_000_000, ProviderRegistry.GetQuota(null, "NoSuchProvider"));
        Assert.Equal("Other", ProviderRegistry.NormalizeProvider(null));
    }

    [Fact]
    public void IsSubscriptionProvider_IdentifiesCliAndLocalProviders()
    {
        Assert.True(ProviderRegistry.IsSubscriptionProvider("Claude"));
        Assert.True(ProviderRegistry.IsSubscriptionProvider("Antigravity"));
        Assert.True(ProviderRegistry.IsSubscriptionProvider("Codex"));
        Assert.True(ProviderRegistry.IsSubscriptionProvider("Copilot"));
        Assert.True(ProviderRegistry.IsSubscriptionProvider("OpenCode"));
        Assert.True(ProviderRegistry.IsSubscriptionProvider("LmStudio"));
        Assert.True(ProviderRegistry.IsSubscriptionProvider("LlamaCpp"));
        Assert.False(ProviderRegistry.IsSubscriptionProvider("OpenAI"));
        Assert.False(ProviderRegistry.IsSubscriptionProvider("DeepSeek"));
        Assert.False(ProviderRegistry.IsSubscriptionProvider("Other"));
    }

    [Fact]
    public void GetEffectiveQuota_AbolishesInAppTokenLimitsForSubscriptionModels()
    {
        // Without explicit config override, subscription models have null quota (unlimited by in-app tokens)
        Assert.Null(ProviderRegistry.GetEffectiveQuota(null, "Claude"));
        Assert.Null(ProviderRegistry.GetEffectiveQuota(null, "Antigravity"));
        Assert.Null(ProviderRegistry.GetEffectiveQuota(null, "OpenCode"));

        // Non-subscription models still get default quota if unconfigured
        Assert.Equal(2_000_000, ProviderRegistry.GetEffectiveQuota(null, "OpenAI"));

        // Explicit config override is respected even for subscription models
        var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AiSettings:Quotas:Claude"] = "999" }).Build();
        Assert.Equal(999, ProviderRegistry.GetEffectiveQuota(cfg, "Claude"));
    }

    [Theory]
    [InlineData("deepseek", "deepseek-flash", true)]
    [InlineData("dsh", "deepseek-flash", true)]
    [InlineData("opencode", "opencode/deepseek-v4.1-flash-free", true)]
    [InlineData("antigravity", "gemini-3.8-flash-medium", false)]
    [InlineData("claude", "claude-sonnet-4-6", false)]
    [InlineData("claude", "sonnet", false)]
    [InlineData("claude", "claude-sonnet-5-5", false)]
    [InlineData("codex", "o4-mini", false)]
    [InlineData("lmstudio", "local-model", false)]
    public void GetCapabilities_ReturnsUnifiedModelCapabilities(string provider, string model, bool expectedThinking)
    {
        var cap = ProviderRegistry.GetCapabilities(provider, model);
        Assert.True(cap.Streaming);
        Assert.Equal(expectedThinking, cap.Thinking);
    }

    [Fact]
    public void GetClaudeKnownModels_ContainsAliasesAndVersion55()
    {
        var models = ProviderRegistry.GetClaudeKnownModels();
        Assert.NotEmpty(models);

        var modelValues = models.Select(m => m.Value).ToHashSet();
        Assert.Contains("sonnet", modelValues);
        Assert.Contains("opus", modelValues);
        Assert.Contains("haiku", modelValues);
        Assert.Contains("claude-sonnet-5-5", modelValues);
        Assert.Contains("claude-opus-5-5", modelValues);
        Assert.Contains("claude-haiku-5-5", modelValues);
        Assert.Contains("claude-sonnet-4-6", modelValues);

        var sonnet = models.First(m => m.Value == "sonnet");
        Assert.Contains("medium", sonnet.Variants);
        Assert.False(sonnet.Thinking);
    }
}
