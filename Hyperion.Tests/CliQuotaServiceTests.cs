using System.Text.Json;
using Hyperion.Services.Infrastructure;

namespace Hyperion.Tests;

public class CliQuotaServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 31, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ParseClaudeUsage_ExtractsWindowsFromSlashUsageOutput()
    {
        const string text = """
            You are currently using your subscription to power your Claude Code usage

            Current session: 0% used
            Current week (all models): 100% used · resets Nov 2, 6:59am (Asia/Tokyo)

            What's contributing to your usage?
            Last 24h · 256 requests · 74 sessions
              39%  Give simple subagents a cheaper model
            """;
        var snap = CliQuotaService.ParseClaudeUsage(text, Now);

        Assert.Equal("ok", snap.Status);
        Assert.Equal(2, snap.Windows.Count);
        Assert.Equal("Current session", snap.Windows[0].Name);
        Assert.Equal(0, snap.Windows[0].UsedPercent);
        Assert.Equal("Current week (all models)", snap.Windows[1].Name);
        Assert.Equal(100, snap.Windows[1].UsedPercent);
        Assert.Equal("Nov 2, 6:59am (Asia/Tokyo)", snap.Windows[1].ResetsText);
    }

    [Fact]
    public void ParseClaudeUsage_HandlesElapsedWindowSegmentBeforeResets()
    {
        const string text = """
            You are currently using your subscription to power your Claude Code usage

            Current session: 66% used · 1h 48m of 5h · resets Dec 16, 12:30am (Asia/Tokyo)
            Current week (all models): 38% used · day 2 of 7 · resets Dec 21, 7am (Asia/Tokyo)
            Current week (Sonnet only): 12% used · day 2 of 7
            """;
        var snap = CliQuotaService.ParseClaudeUsage(text, Now);

        Assert.Equal("ok", snap.Status);
        Assert.Equal("subscription", snap.Plan);
        Assert.Equal(3, snap.Windows.Count);
        Assert.Equal("Current session", snap.Windows[0].Name);
        Assert.Equal(66, snap.Windows[0].UsedPercent);
        Assert.Equal("Dec 16, 12:30am (Asia/Tokyo)", snap.Windows[0].ResetsText);
        Assert.Equal("Current week (all models)", snap.Windows[1].Name);
        Assert.Equal(38, snap.Windows[1].UsedPercent);
        Assert.Equal("Dec 21, 7am (Asia/Tokyo)", snap.Windows[1].ResetsText);
        Assert.Equal("Current week (Sonnet only)", snap.Windows[2].Name);
        Assert.Equal(12, snap.Windows[2].UsedPercent);
        Assert.Null(snap.Windows[2].ResetsText);
    }

    [Fact]
    public void ParseClaudeUsage_NoWindows_ReportsAuthRequiredOnLoginHint()
    {
        var snap = CliQuotaService.ParseClaudeUsage("Invalid API key · Please run /login", Now);
        Assert.Equal("auth_required", snap.Status);
        Assert.Empty(snap.Windows);
    }

    [Fact]
    public void ParseCodexRateLimits_ReadsPrimaryAndSecondaryWindows()
    {
        using var doc = JsonDocument.Parse("""
            {"rateLimits":{"limitId":"codex","planType":"plus",
              "primary":{"usedPercent":42,"windowDurationMins":300,"resetsAt":1793425800},
              "secondary":{"usedPercent":7,"windowDurationMins":10080,"resetsAt":1793570400}}}
            """);
        var snap = CliQuotaService.ParseCodexRateLimits(doc.RootElement, Now);

        Assert.Equal("ok", snap.Status);
        Assert.Equal("plus", snap.Plan);
        Assert.Equal(2, snap.Windows.Count);
        Assert.Equal("5h", snap.Windows[0].Name);
        Assert.Equal(42, snap.Windows[0].UsedPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1793425800), snap.Windows[0].ResetsAt);
        Assert.Equal("7d", snap.Windows[1].Name);
    }

    [Fact]
    public void ParseCodexRateLimits_PrefersMultiBucketView()
    {
        using var doc = JsonDocument.Parse("""
            {"rateLimits":{"primary":{"usedPercent":1}},
             "rateLimitsByLimitId":{
               "codex":{"primary":{"usedPercent":10,"windowDurationMins":300}},
               "codex_spark":{"limitName":"GPT-5-Codex-Spark","primary":{"usedPercent":55,"windowDurationMins":300}}}}
            """);
        var snap = CliQuotaService.ParseCodexRateLimits(doc.RootElement, Now);

        Assert.Equal(2, snap.Windows.Count);
        Assert.Equal("codex · 5h", snap.Windows[0].Name);
        Assert.Equal("GPT-5-Codex-Spark · 5h", snap.Windows[1].Name);
        Assert.Equal(55, snap.Windows[1].UsedPercent);
    }

    [Fact]
    public void ParseCopilotPremiumUsage_AggregatesPerModel()
    {
        using var doc = JsonDocument.Parse("""
            {"timePeriod":{"year":2026,"month":10},"user":"riangone","usageItems":[
              {"product":"Copilot","sku":"Copilot Premium Request","model":"Claude Sonnet 4.5","unitType":"requests","grossQuantity":30},
              {"product":"Copilot","sku":"Copilot Premium Request","model":"Claude Sonnet 4.5","unitType":"requests","grossQuantity":15},
              {"product":"Copilot","sku":"Copilot Premium Request","model":"GPT-5","unitType":"requests","grossQuantity":5}]}
            """);
        var snap = CliQuotaService.ParseCopilotPremiumUsage(doc.RootElement, 300, Now);

        Assert.Equal("ok", snap.Status);
        Assert.Equal(50, snap.Windows[0].UsedCount);
        Assert.Equal(16.7, snap.Windows[0].UsedPercent);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), snap.Windows[0].ResetsAt);
        Assert.Contains(snap.Windows, w => w.Name == "Claude Sonnet 4.5" && w.UsedCount == 45);
    }

    [Fact]
    public void ParseCopilotPremiumUsage_WithoutAllowance_HasNoPercent()
    {
        using var doc = JsonDocument.Parse("""{"usageItems":[]}""");
        var snap = CliQuotaService.ParseCopilotPremiumUsage(doc.RootElement, null, Now);
        Assert.Null(snap.Windows[0].UsedPercent);
        Assert.Equal(0, snap.Windows[0].UsedCount);
    }

    [Fact]
    public void ParseAntigravityUsage_ExtractsGroupsAndBucketsFromRealOutput()
    {
        const string json = """
        {
          "status": "SUCCESS",
          "command": {
            "name": "usage",
            "data": {
              "groups": [
                {
                  "name": "Gemini Models",
                  "buckets": [
                    {
                      "window": "weekly",
                      "remaining_fraction": 0.3257509469985962,
                      "reset_time": "2026-11-02T06:11:51Z"
                    },
                    {
                      "window": "5h",
                      "remaining_fraction": 0.9633885622024536,
                      "reset_time": "2026-10-31T04:17:44Z"
                    }
                  ]
                },
                {
                  "name": "Claude and GPT models",
                  "buckets": [
                    {
                      "window": "weekly",
                      "remaining_fraction": 0.4978787899017334,
                      "reset_time": "2026-11-07T00:37:51Z"
                    },
                    {
                      "window": "5h",
                      "remaining_fraction": 0.0,
                      "reset_time": "2026-10-31T05:49:54Z"
                    }
                  ]
                },
                {
                  "name": "Gemini 4 Argon",
                  "buckets": [
                    {
                      "window": "weekly",
                      "remaining_fraction": 0.0,
                      "reset_time": "2026-11-04T08:06:28Z"
                    }
                  ]
                }
              ]
            }
          }
        }
        """;

        var snap = CliQuotaService.ParseAntigravityUsage(json, Now);

        Assert.Equal("ok", snap.Status);
        Assert.Equal(5, snap.Windows.Count);

        Assert.Equal("Gemini Models · Weekly", snap.Windows[0].Name);
        Assert.Equal(67.4, snap.Windows[0].UsedPercent);
        Assert.Equal(DateTimeOffset.Parse("2026-11-02T06:11:51Z"), snap.Windows[0].ResetsAt);

        Assert.Equal("Gemini Models · 5h", snap.Windows[1].Name);
        Assert.Equal(3.7, snap.Windows[1].UsedPercent);

        Assert.Equal("Claude and GPT models · Weekly", snap.Windows[2].Name);
        Assert.Equal(50.2, snap.Windows[2].UsedPercent);

        Assert.Equal("Claude and GPT models · 5h", snap.Windows[3].Name);
        Assert.Equal(100.0, snap.Windows[3].UsedPercent);

        Assert.Equal("Gemini 4 Argon · Weekly", snap.Windows[4].Name);
        Assert.Equal(100.0, snap.Windows[4].UsedPercent);
        Assert.Equal(DateTimeOffset.Parse("2026-11-04T08:06:28Z"), snap.Windows[4].ResetsAt);
    }

    [Fact]
    public void ParseAntigravityUsage_ErrorStatus_ReportsError()
    {
        const string json = """{"status":"ERROR","response":"Authentication failed"}""";
        var snap = CliQuotaService.ParseAntigravityUsage(json, Now);

        Assert.Equal("error", snap.Status);
        Assert.Empty(snap.Windows);
        Assert.Equal("Authentication failed", snap.Message);
    }

    [Fact]
    public void ParseOpenCodeLogContent_DetectsFreeUsageLimitReached()
    {
        const string sampleLog = """
            timestamp=2026-10-31T00:50:00.000Z level=INFO message="stream ok"
            timestamp=2026-10-31T00:55:00.000Z level=ERROR message="stream error" error.error="AI_APICallError: Free usage limit reached. Free models work in OpenCode (https://opencode.ai); subscribe to OpenCode Go to keep going: https://opencode.ai/go"
            """;

        var status = CliQuotaService.ParseOpenCodeLogContent(sampleLog, Now);

        Assert.True(status.IsExhausted);
        Assert.Equal(DateTimeOffset.Parse("2026-10-31T00:55:00.000Z"), status.Timestamp);
        Assert.Contains("Free usage limit reached", status.ErrorMessage);

        var snap = CliQuotaService.BuildOpenCodeSnapshot(status.IsExhausted, status.Timestamp, Now, status.ErrorMessage);
        Assert.Equal("exhausted", snap.Status);
        Assert.Single(snap.Windows);
        Assert.Equal(100.0, snap.Windows[0].UsedPercent);
        Assert.Contains("已达上限", snap.Windows[0].ResetsText);
    }

    [Fact]
    public void ParseOpenCodeLogContent_IgnoresInfoLinesQuotingTheError()
    {
        const string sampleLog = """
            timestamp=2026-10-30T00:00:00.000Z level=ERROR message="stream error" error.error="AI_APICallError: Free usage limit reached"
            timestamp=2026-10-31T00:56:58.327Z level=INFO message="spawning process" command=/bin/bash args="[\"-c\",\"grep -n Free usage limit reached opencode.log\"]"
            """;

        var status = CliQuotaService.ParseOpenCodeLogContent(sampleLog, Now);

        Assert.False(status.IsExhausted);
    }

    [Fact]
    public void ParseOpenCodeLogContent_IgnoresStaleQuotaErrors()
    {
        const string sampleLog = """
            timestamp=2026-10-29T00:00:00.000Z level=ERROR message="stream error" error.error="AI_APICallError: Free usage limit reached"
            """;

        var status = CliQuotaService.ParseOpenCodeLogContent(sampleLog, Now);

        Assert.False(status.IsExhausted);
    }

    [Fact]
    public void ParseOpenCodeLogContent_WhenNormal_ReportsAvailable()
    {
        const string sampleLog = """
            timestamp=2026-10-31T00:50:00.000Z level=INFO message="stream ok"
            timestamp=2026-10-31T00:55:00.000Z level=INFO message="session status=completed"
            """;

        var status = CliQuotaService.ParseOpenCodeLogContent(sampleLog, Now);

        Assert.False(status.IsExhausted);

        var snap = CliQuotaService.BuildOpenCodeSnapshot(false, null, Now);
        Assert.Equal("ok", snap.Status);
        Assert.Single(snap.Windows);
        Assert.Equal(0.0, snap.Windows[0].UsedPercent);
    }

    [Fact]
    public void ParseOpenCodeLogContent_WithRealWorldAPICallError_DetectsExhausted()
    {
        const string realLog = """
            timestamp=2026-10-31T07:38:53.784Z level=INFO run=788029de message="llm runtime selected" llm.runtime=ai-sdk llm.provider=opencode llm.model=deepseek-v4.1-flash-free
            timestamp=2026-10-31T07:38:54.259Z level=ERROR run=788029de message="stream error" providerID=opencode modelID=deepseek-v4.1-flash-free error.error="AI_APICallError: Free usage limit reached. Free models work in OpenCode (https://opencode.ai); subscribe to OpenCode Go to keep going: https://opencode.ai/go"
            """;

        var status = CliQuotaService.ParseOpenCodeLogContent(realLog, DateTimeOffset.Parse("2026-10-31T08:00:00Z"));
        Assert.True(status.IsExhausted);
        Assert.Equal(DateTimeOffset.Parse("2026-10-31T07:38:54.259Z"), status.Timestamp);

        var snap = CliQuotaService.BuildOpenCodeSnapshot(status.IsExhausted, status.Timestamp, DateTimeOffset.Parse("2026-10-31T08:00:00Z"), status.ErrorMessage);
        Assert.Equal("exhausted", snap.Status);
        Assert.Equal(100.0, snap.Windows[0].UsedPercent);
        Assert.Contains("已达上限", snap.Windows[0].ResetsText);
        Assert.Contains("Free usage limit reached", snap.Message);
    }
}
