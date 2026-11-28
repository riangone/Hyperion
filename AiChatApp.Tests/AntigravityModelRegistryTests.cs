using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using AiChatApp.Services.Infrastructure;

namespace AiChatApp.Tests;

public class AntigravityModelRegistryTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Theory]
    [InlineData("gemini-4-argon-medium", "Gemini 4 Argon", true)]
    [InlineData("gemini-4-argon-high", "Gemini 4 Argon", true)]
    [InlineData("gemini-4-argon-low", "Gemini Models", false)]
    [InlineData("gemini-3.8-flash-high", "Gemini Models", true)]
    [InlineData("gemini-3.8-flash-medium", "Gemini Models", true)]
    [InlineData("claude-opus-5-5-medium", "Claude and GPT models", true)]
    [InlineData("claude-sonnet-5-5-high", "Claude and GPT models", true)]
    [InlineData("gpt-oss-120b-medium", "Claude and GPT models", true)]
    [InlineData("gpt-oss-120b-medium", "Gemini Models", false)]
    public void ModelMatchesGroup_CorrectlyIdentifiesGroup(string model, string group, bool expected)
    {
        var matches = AntigravityModelRegistry.ModelMatchesGroup(model, group);
        Assert.Equal(expected, matches);
    }

    [Fact]
    public void ApplyQuotaSnapshot_ExhaustedGroup_MarksModelsUnusableUntilReset()
    {
        var config = new ConfigurationBuilder().Build();
        var reg = new AntigravityModelRegistry(NullLogger<AntigravityModelRegistry>.Instance, config);

        var resetTime = DateTimeOffset.UtcNow.AddHours(3);
        var snap = new CliQuotaSnapshot(
            Provider: "Antigravity",
            Status: "ok",
            Source: "test",
            Windows: new[]
            {
                new CliQuotaWindow("Gemini Models · Weekly", 60.0, resetTime),
                new CliQuotaWindow("Claude and GPT models · 5h", 100.0, resetTime),
                new CliQuotaWindow("Gemini 4 Argon · Weekly", 100.0, resetTime)
            },
            FetchedAt: DateTimeOffset.UtcNow
        );

        reg.ApplyQuotaSnapshot(snap);

        // Argon is exhausted
        Assert.False(reg.IsUsable("gemini-4-argon-medium"));
        Assert.False(reg.IsUsable("gemini-4-argon-high"));

        // Claude / GPT 5h window is 100% used -> exhausted
        Assert.False(reg.IsUsable("claude-opus-5-5-medium"));
        Assert.False(reg.IsUsable("claude-sonnet-5-5-low"));
        Assert.False(reg.IsUsable("gpt-oss-120b-medium"));

        // Gemini Flash/Pro has remaining quota -> usable
        Assert.True(reg.IsUsable("gemini-3.8-flash-high"));
        Assert.True(reg.IsUsable("gemini-3.8-flash-medium"));
    }

    [Fact]
    public async Task GetNextCandidateAsync_SkipsExhaustedGroupsAndPicksHealthyModel()
    {
        var inMemory = new Dictionary<string, string?>
        {
            ["AiSettings:AntigravityFallbackModels:0"] = "claude-opus-5-5-medium",
            ["AiSettings:AntigravityFallbackModels:1"] = "claude-sonnet-5-5-medium",
            ["AiSettings:AntigravityFallbackModels:2"] = "gemini-3.8-flash-high",
            ["AiSettings:AntigravityFallbackModels:3"] = "gpt-oss-120b-medium"
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(inMemory).Build();
        var reg = new AntigravityModelRegistry(NullLogger<AntigravityModelRegistry>.Instance, config);

        var snap = new CliQuotaSnapshot(
            Provider: "Antigravity",
            Status: "ok",
            Source: "test",
            Windows: new[]
            {
                new CliQuotaWindow("Gemini Models · Weekly", 50.0, DateTimeOffset.UtcNow.AddDays(2)),
                new CliQuotaWindow("Claude and GPT models · 5h", 100.0, DateTimeOffset.UtcNow.AddHours(2)),
                new CliQuotaWindow("Gemini 4 Argon · Weekly", 100.0, DateTimeOffset.UtcNow.AddDays(3))
            },
            FetchedAt: DateTimeOffset.UtcNow
        );

        reg.ApplyQuotaSnapshot(snap);

        // Requested argon (exhausted), should skip Argon and skip Claude, landing on Gemini Flash High directly
        var next = await reg.GetNextCandidateAsync(new[] { "gemini-4-argon-high" });
        Assert.Equal("gemini-3.8-flash-high", next);
    }
}
