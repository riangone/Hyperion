using System.Runtime.CompilerServices;
using Hyperion.Services.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Hyperion.Tests;

/// <summary>Scriptable inner executor: per-provider canned outputs, records every call.</summary>
internal sealed class FakeCliExecutor : ICliExecutor
{
    public Dictionary<string, Func<string>> Outputs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Func<IEnumerable<string>>> Streams { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string Provider, string? Model, ExecutionProfile Profile)> Calls { get; } = new();
    public List<string> Prompts { get; } = new();

    public Task<CliResult> ExecuteAsync(string prompt, string provider, string? systemPrompt = null, string? userPrompt = null, string? workingDirectory = null, bool agentMode = false, string? outputFormat = null, string? model = null, string? variant = null, bool thinking = false, Action<string>? onProgress = null, CancellationToken ct = default, ExecutionProfile profile = ExecutionProfile.Workspace)
    {
        Calls.Add((provider, model, profile));
        Prompts.Add(prompt);
        var output = Outputs.TryGetValue(provider, out var f) ? f() : "";
        return Task.FromResult(new CliResult(output, provider, 0, 0, 0));
    }

    public async IAsyncEnumerable<StreamChunk> ExecuteStreamAsync(string prompt, string provider, string? systemPrompt = null, string? userPrompt = null, string? workingDirectory = null, bool agentMode = false, string? outputFormat = null, string? model = null, string? variant = null, bool thinking = false, [EnumeratorCancellation] CancellationToken ct = default, ExecutionProfile profile = ExecutionProfile.Workspace)
    {
        Calls.Add((provider, model, profile));
        if (!Streams.TryGetValue(provider, out var f)) yield break;
        foreach (var t in f())
        {
            await Task.Yield();
            yield return new StreamChunk(t, null, 0, 0, 0);
        }
    }
}

public class ResilienceTests
{
    private static IConfiguration Config(Dictionary<string, string?>? extra = null)
    {
        var d = new Dictionary<string, string?>
        {
            ["AiSettings:DefaultProvider"] = "opencode",
            ["AiSettings:FallbackProvider"] = "claude",
            ["AiSettings:Resilience:FailureThreshold"] = "2",
            ["AiSettings:Resilience:CooldownSeconds"] = "60",
            ["AiSettings:Resilience:QuotaCooldownSeconds"] = "600",
        };
        foreach (var kv in extra ?? new()) d[kv.Key] = kv.Value;
        return new ConfigurationBuilder().AddInMemoryCollection(d).Build();
    }

    private static (ResilientCliExecutor Exec, FakeCliExecutor Inner, ProviderHealthService Health, Func<DateTime> SetNow, Action<TimeSpan> Advance)
        Create(Dictionary<string, string?>? extra = null)
    {
        var now = new DateTime(2026, 10, 27, 0, 0, 0, DateTimeKind.Utc);
        var cfg = Config(extra);
        var health = new ProviderHealthService(cfg, () => now);
        var inner = new FakeCliExecutor();
        var exec = new ResilientCliExecutor(inner, health, cfg, NullLogger<ResilientCliExecutor>.Instance);
        return (exec, inner, health, () => now, d => now += d);
    }

    private static async Task<string> Collect(IAsyncEnumerable<StreamChunk> s)
    {
        var sb = new System.Text.StringBuilder();
        await foreach (var c in s) sb.Append(c.Text);
        return sb.ToString();
    }

    [Fact]
    public async Task Execute_Success_DoesNotTouchFallback()
    {
        var (exec, inner, health, _, _) = Create();
        inner.Outputs["opencode"] = () => "hello";
        var r = await exec.ExecuteAsync("p", "opencode", model: "m1");
        Assert.Equal("hello", r.Output);
        Assert.Single(inner.Calls);
        Assert.Equal(ProviderHealthState.Healthy, health.Snapshot("opencode").State);
    }

    [Fact]
    public async Task Execute_Failure_FallsBack_DropsModel_KeepsReadOnlyProfile()
    {
        var (exec, inner, _, _, _) = Create();
        inner.Outputs["opencode"] = () => "[Error: opencode 执行失败: boom]";
        inner.Outputs["claude"] = () => "from claude";
        var r = await exec.ExecuteAsync("p", "opencode", model: "opencode-model", profile: ExecutionProfile.ReadOnly);

        Assert.Equal("from claude", r.Output);
        Assert.Equal(2, inner.Calls.Count);
        Assert.Equal(("claude", (string?)null, ExecutionProfile.ReadOnly), inner.Calls[1]);
    }

    [Fact]
    public async Task Execute_AllFail_ReturnsLastError()
    {
        var (exec, inner, _, _, _) = Create();
        inner.Outputs["opencode"] = () => "";
        inner.Outputs["claude"] = () => "⚠️ [claude] auth failed";
        var r = await exec.ExecuteAsync("p", "opencode");
        Assert.Equal("⚠️ [claude] auth failed", r.Output);
    }

    [Fact]
    public async Task CircuitOpens_AfterThreshold_ThenPrimaryIsSkipped_ThenHalfOpenAfterCooldown()
    {
        var (exec, inner, health, _, advance) = Create();
        inner.Outputs["opencode"] = () => "[Error: x]";
        inner.Outputs["claude"] = () => "ok";

        await exec.ExecuteAsync("p", "opencode");
        await exec.ExecuteAsync("p", "opencode"); // 2nd failure → open (threshold 2)
        Assert.False(health.IsAvailable("opencode"));
        Assert.Equal(ProviderHealthState.Down, health.Snapshot("opencode").State);

        inner.Calls.Clear();
        await exec.ExecuteAsync("p", "opencode");
        Assert.Equal(new[] { "claude" }, inner.Calls.Select(c => c.Provider)); // routed straight to fallback

        advance(TimeSpan.FromSeconds(61));
        Assert.True(health.IsAvailable("opencode")); // half-open
        inner.Outputs["opencode"] = () => "recovered";
        inner.Calls.Clear();
        var r = await exec.ExecuteAsync("p", "opencode");
        Assert.Equal("recovered", r.Output);
        Assert.Equal(ProviderHealthState.Healthy, health.Snapshot("opencode").State);
    }

    [Fact]
    public async Task QuotaFailure_OpensCircuitImmediately()
    {
        var (exec, inner, health, _, advance) = Create();
        inner.Outputs["opencode"] = () => "⚠️ [opencode] 429 RESOURCE_EXHAUSTED: quota exceeded";
        inner.Outputs["claude"] = () => "ok";
        await exec.ExecuteAsync("p", "opencode");
        Assert.False(health.IsAvailable("opencode"));
        advance(TimeSpan.FromSeconds(120));
        Assert.False(health.IsAvailable("opencode")); // quota cooldown (600s) > normal cooldown
    }

    [Fact]
    public async Task FailedProbe_MakesProviderUnavailable_UntilGoodProbe()
    {
        var (exec, inner, health, _, _) = Create();
        health.RecordProbe("opencode", false, "'opencode' not found on PATH");
        inner.Outputs["claude"] = () => "ok";
        await exec.ExecuteAsync("p", "opencode");
        Assert.Equal(new[] { "claude" }, inner.Calls.Select(c => c.Provider));
        health.RecordProbe("opencode", true, "/usr/local/bin/opencode");
        Assert.True(health.IsAvailable("opencode"));
    }

    [Fact]
    public async Task Stream_FailsBeforeOutput_FallsBack_WithNotice()
    {
        var (exec, inner, _, _, _) = Create();
        inner.Streams["opencode"] = () => new[] { "  ", "⚠️ [opencode] CLI exited with code 1 and no output." };
        inner.Streams["claude"] = () => new[] { "Hel", "lo" };
        var text = await Collect(exec.ExecuteStreamAsync("p", "opencode"));
        Assert.Contains("已自动切换到 `claude`", text);
        Assert.EndsWith("Hello", text);
        Assert.DoesNotContain("CLI exited", text);
    }

    [Fact]
    public async Task Stream_FailsAfterOutput_DoesNotFallBack()
    {
        var (exec, inner, _, _, _) = Create();
        inner.Streams["opencode"] = () => new[] { "partial answer" };
        inner.Streams["claude"] = () => new[] { "should not appear" };
        var text = await Collect(exec.ExecuteStreamAsync("p", "opencode"));
        Assert.Equal("partial answer", text);
        Assert.Single(inner.Calls);
    }

    [Fact]
    public async Task Stream_AgentMode_FallsBackSilently()
    {
        var (exec, inner, _, _, _) = Create();
        inner.Streams["opencode"] = () => Array.Empty<string>();
        inner.Streams["claude"] = () => new[] { "ok" };
        var text = await Collect(exec.ExecuteStreamAsync("p", "opencode", agentMode: true));
        Assert.Equal("ok", text);
    }

    [Fact]
    public async Task Stream_LastCandidateFails_SurfacesHeldError()
    {
        var (exec, inner, _, _, _) = Create(new() { ["AiSettings:Resilience:Enabled"] = "true", ["AiSettings:Resilience:AnnounceFallback"] = "false" });
        inner.Streams["opencode"] = () => new[] { "⚠️ [opencode] down" };
        inner.Streams["claude"] = () => new[] { "⚠️ [claude] down too" };
        var text = await Collect(exec.ExecuteStreamAsync("p", "opencode"));
        Assert.Equal("⚠️ [claude] down too", text);
    }

    [Fact]
    public async Task Stream_ErrorPrefixWithTrailingDetail_FallsBack_WithNotice()
    {
        var (exec, inner, health, _, _) = Create();
        inner.Streams["opencode"] = () => new[]
        {
            "[Error: authentication_failed]",
            "Failed to authenticate: OAuth session expired and could not be refreshed"
        };
        inner.Streams["claude"] = () => new[] { "Recovered" };
        var text = await Collect(exec.ExecuteStreamAsync("p", "opencode"));
        Assert.Contains("已自动切换到 `claude`", text);
        Assert.EndsWith("Recovered", text);
        Assert.DoesNotContain("authentication_failed", text);
        Assert.DoesNotContain("OAuth session expired", text);
        Assert.Equal(1, health.Snapshot("opencode").ConsecutiveFailures);
    }

    [Fact]
    public async Task Stream_AllCandidatesReturnErrorPrefix_SurfacesFullError()
    {
        var (exec, inner, _, _, _) = Create(new() { ["AiSettings:Resilience:Enabled"] = "true", ["AiSettings:Resilience:AnnounceFallback"] = "false" });
        inner.Streams["opencode"] = () => new[] { "[Error: authentication_failed]", "OAuth expired" };
        inner.Streams["claude"] = () => new[] { "[Error: rate_limit]", " try later" };
        var text = await Collect(exec.ExecuteStreamAsync("p", "opencode"));
        Assert.Equal("[Error: rate_limit] try later", text);
    }

    [Fact]
    public void Candidates_Deduplicate_AliasesAndRequestedProvider()
    {
        var (exec, _, _, _, _) = Create(new() { ["AiSettings:Resilience:FallbackChain:0"] = "claudecode", ["AiSettings:Resilience:FallbackChain:1"] = "codex" });
        Assert.Equal(new[] { "claude", "codex" }, exec.BuildCandidates("claude"));
        Assert.Equal(new[] { "opencode", "claudecode", "codex" }, exec.BuildCandidates(null));
    }

    [Fact]
    public void Disabled_PassesThrough()
    {
        var (exec, inner, _, _, _) = Create(new() { ["AiSettings:Resilience:Enabled"] = "false" });
        inner.Outputs["opencode"] = () => "[Error: x]";
        var r = exec.ExecuteAsync("p", "opencode").Result;
        Assert.Equal("[Error: x]", r.Output);
        Assert.Single(inner.Calls);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("[Error: x]", true)]
    [InlineData("⚠️ [opencode] x", true)]
    [InlineData("normal answer mentioning [Error: in text]", false)]
    public void IsFailureOutput_RecognisesExecutorFormats(string output, bool expected) =>
        Assert.Equal(expected, ResilientCliExecutor.IsFailureOutput(output));

    [Fact]
    public async Task Probe_DetectsMissingBinary()
    {
        var cfg = Config(new() { ["AiSettings:DefaultProvider"] = "opencode", ["AiSettings:FallbackProvider"] = "definitely-not-a-provider" });
        var health = new ProviderHealthService(cfg);
        var probe = new ProviderHealthProbeService(health, cfg, new NoHttp(), NullLogger<ProviderHealthProbeService>.Instance);
        probe.SearchPath = "/nonexistent-dir";
        await probe.ProbeOnceAsync(CancellationToken.None);
        Assert.False(health.IsAvailable("opencode"));
        Assert.Contains("not found", health.Snapshot("opencode").ProbeDetail);
        Assert.True(health.IsAvailable("definitely-not-a-provider")); // unknown kind: not probed
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
