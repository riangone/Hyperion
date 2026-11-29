using AiChatApp.Data;
using AiChatApp.Extensions;
using AiChatApp.Models;
using AiChatApp.Services;
using AiChatApp.Services.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiChatApp.Tests;

public class ProgressOnlyReplyDetectorTests
{
    [Theory]
    [InlineData("测试正在运行，稍等片刻获取结果。")]
    [InlineData("构建已经开始。接下来我会检查输出。")]
    [InlineData("> ⚡ `claude` 调用失败，已自动切换到 `dsh`。\n\n测试正在运行，稍等片刻。")]
    [InlineData("テストを実行中です。少々お待ちください。")]
    [InlineData("Running the test suite now, please wait.")]
    [InlineData("Let me run the tests and I'll report back.")]
    [InlineData("테스트 실행 중입니다. 잠시만 기다려 주세요.")]
    public void ProgressNotes_AreDetected(string reply) => Assert.True(ProgressOnlyReplyDetector.IsProgressOnly(reply));

    [Theory]
    [InlineData("")]
    [InlineData("好的。")]
    [InlineData("测试全部通过：383 passed / 0 failed。")]
    [InlineData("要从 P1 开始做吗？")]                            // question back to the user
    [InlineData("[Error: AI タイムアウト。もう一度お試しください。]")]
    [InlineData("⚠️ [opencode] CLI exited with code 1 and no output.")]
    [InlineData("正在运行的命令：\n```bash\ndotnet test\n```")]       // contains code → real content
    public void RealAnswers_AreNotDetected(string reply) => Assert.False(ProgressOnlyReplyDetector.IsProgressOnly(reply));

    [Fact]
    public void LongReplies_AreNotDetected_EvenWithProgressWords()
    {
        var reply = "测试正在运行。" + new string('结', 400);
        Assert.False(ProgressOnlyReplyDetector.IsProgressOnly(reply));
        Assert.True(ProgressOnlyReplyDetector.IsProgressOnly(reply, maxChars: 1000));
    }
}

public class ShutdownCoordinatorTests
{
    [Fact]
    public void BeginReply_TracksUntilDisposed_AndDoubleDisposeIsSafe()
    {
        var c = new ShutdownCoordinator();
        var a = c.BeginReply(1, 10, "stream");
        var b = c.BeginReply(1, 11, "background");
        Assert.Equal(2, c.ActiveReplies);
        a.Dispose();
        a.Dispose();
        Assert.Equal(1, c.ActiveReplies);
        b.Dispose();
        Assert.Equal(0, c.ActiveReplies);
    }

    [Fact]
    public void AnnotateIfInterrupted_OnlyAfterShutdown()
    {
        var c = new ShutdownCoordinator();
        Assert.Equal("partial", c.AnnotateIfInterrupted("partial"));
        c.SignalShutdown();
        Assert.True(c.ShutdownToken.IsCancellationRequested);
        Assert.Equal("partial\n\n" + ShutdownCoordinator.InterruptedNotice, c.AnnotateIfInterrupted("partial  "));
        Assert.Equal(ShutdownCoordinator.InterruptedNotice, c.AnnotateIfInterrupted(""));
    }

    [Fact]
    public async Task SignalShutdownAndWait_WaitsForRepliesToFinish()
    {
        var c = new ShutdownCoordinator();
        var reply = c.BeginReply(1, 1, "stream");
        c.ShutdownToken.Register(() => _ = Task.Delay(200).ContinueWith(_ => reply.Dispose()));
        var drained = await Task.Run(() => c.SignalShutdownAndWait(TimeSpan.FromSeconds(5)));
        Assert.True(drained);
        Assert.Equal(0, c.ActiveReplies);
    }

    [Fact]
    public void SignalShutdownAndWait_GivesUpAfterTimeout()
    {
        var c = new ShutdownCoordinator();
        using var stuck = c.BeginReply(1, 1, "stream");
        Assert.False(c.SignalShutdownAndWait(TimeSpan.FromMilliseconds(300)));
    }
}

public class DeferredRestartServiceTests
{
    [Theory]
    [InlineData(0, 0, true)]     // idle → restart now
    [InlineData(2, 5, false)]    // replies running → wait
    [InlineData(1, 30, true)]    // waited too long → force
    public void ShouldRestart(int active, int ageMinutes, bool expected) =>
        Assert.Equal(expected, DeferredRestartService.ShouldRestart(active, TimeSpan.FromMinutes(ageMinutes), TimeSpan.FromMinutes(30)));

    [Fact]
    public void MarkerPath_DefaultsToContentRoot_AndIsConfigurable()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.Equal(Path.Combine("/app", ".restart-requested"), DeferredRestartService.ResolveMarkerPath(empty, "/app"));
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Restart:MarkerPath"] = "/tmp/m" }).Build();
        Assert.Equal("/tmp/m", DeferredRestartService.ResolveMarkerPath(cfg, "/app"));
    }
}

public class ResilientShutdownTests
{
    [Fact]
    public async Task Stream_NoOutputDuringShutdown_DoesNotFallBackOrRecordFailure()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AiSettings:DefaultProvider"] = "antigravity",
            ["AiSettings:Resilience:FallbackChain:0"] = "claude",
        }).Build();
        var health = new ProviderHealthService(cfg);
        var inner = new FakeCliExecutor();
        inner.Streams["antigravity"] = () => Array.Empty<string>();
        inner.Streams["claude"] = () => new[] { "should not run" };
        var shutdown = new ShutdownCoordinator();
        shutdown.SignalShutdown();
        var exec = new ResilientCliExecutor(inner, health, cfg, NullLogger<ResilientCliExecutor>.Instance, shutdown);

        var text = "";
        await foreach (var c in exec.ExecuteStreamAsync("p", "antigravity")) text += c.Text;

        Assert.Equal("", text);
        Assert.Single(inner.Calls);
        Assert.Equal(ProviderHealthState.Healthy, health.Snapshot("antigravity").State);
    }
}

public class AiServiceAutoContinueTests
{
    private sealed class ScriptedCli : ICliExecutor
    {
        public Queue<string> Replies { get; } = new();
        public List<string> Prompts { get; } = new();

        public Task<CliResult> ExecuteAsync(string prompt, string provider, string? systemPrompt = null, string? userPrompt = null, string? workingDirectory = null, bool agentMode = false, string? outputFormat = null, string? model = null, string? variant = null, bool thinking = false, Action<string>? onProgress = null, CancellationToken ct = default, ExecutionProfile profile = ExecutionProfile.Workspace)
            => Task.FromResult(new CliResult("title", provider, 0, 0, 0));

        public async IAsyncEnumerable<StreamChunk> ExecuteStreamAsync(string prompt, string provider, string? systemPrompt = null, string? userPrompt = null, string? workingDirectory = null, bool agentMode = false, string? outputFormat = null, string? model = null, string? variant = null, bool thinking = false, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default, ExecutionProfile profile = ExecutionProfile.Workspace)
        {
            Prompts.Add(prompt);
            await Task.Yield();
            if (Replies.Count > 0) yield return new StreamChunk(Replies.Dequeue(), null, 0, 0, 0);
        }
    }

    private static async Task<(string Text, ScriptedCli Cli)> RunAsync(bool enabled, params string[] replies)
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "DataSource=:memory:",
            ["AiSettings:DefaultProvider"] = "fake",
            ["AiSettings:AutoContinue:Enabled"] = enabled ? "true" : "false",
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddProjectServices(config);
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(conn));
        var cli = new ScriptedCli();
        foreach (var r in replies) cli.Replies.Enqueue(r);
        services.AddSingleton<ICliExecutor>(cli);
        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Users.Add(new User { Id = 1, Username = "u", PasswordHash = "h", IsAdmin = true });
        await db.SaveChangesAsync();

        var ai = scope.ServiceProvider.GetRequiredService<AiService>();
        var sb = new System.Text.StringBuilder();
        await foreach (var t in ai.GetResponseStreamAsync("跑一下测试", 1, null, "fake")) sb.Append(t);
        return (sb.ToString(), cli);
    }

    [Fact]
    public async Task ProgressOnlyReply_IsContinuedOnce()
    {
        var (text, cli) = await RunAsync(true, "测试正在运行，稍等片刻。", "测试正在运行，稍等片刻。", "never");
        Assert.Equal(2, cli.Prompts.Count);                                    // at most one continuation
        Assert.Contains(ProgressOnlyReplyDetector.ContinuePrompt, cli.Prompts[1]);
        Assert.Contains("Assistant: 测试正在运行，稍等片刻。", cli.Prompts[1]); // the stub is in the context
        Assert.DoesNotContain("never", text);
    }

    [Fact]
    public async Task RealAnswer_IsNotContinued()
    {
        var (text, cli) = await RunAsync(true, "383 passed / 0 failed。", "never");
        Assert.Single(cli.Prompts);
        Assert.Equal("383 passed / 0 failed。", text.Trim());
    }

    [Fact]
    public async Task Disabled_DoesNotContinue()
    {
        var (_, cli) = await RunAsync(false, "测试正在运行，稍等片刻。", "never");
        Assert.Single(cli.Prompts);
    }
}
