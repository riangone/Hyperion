using AiChatApp.Options;
using AiChatApp.Services.Infrastructure;
using AiChatApp.Services.Infrastructure.Adapters;
using AiChatApp.Services.Infrastructure.Parsing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiChatApp.Tests;

public class CliExecutorServiceTests
{
    private static CliExecutorService CreateCliExecutorService(Dictionary<string, string?>? configValues = null)
    {
        var configBuilder = new ConfigurationBuilder();
        if (configValues != null)
            configBuilder.AddInMemoryCollection(configValues);
        var config = configBuilder.Build();

        var cliOptions = Microsoft.Extensions.Options.Options.Create(new CliSettings());
        var serviceProvider = new ServiceCollection().BuildServiceProvider();

        return new CliExecutorService(
            NullLogger<CliExecutorService>.Instance,
            config,
            serviceProvider,
            cliOptions,
            Array.Empty<ICliOutputParser>()
        );
    }

    [Fact]
    public void SetupProcessInfo_Codex_ReadOnly_EnforcesSandbox()
    {
        using var service = CreateCliExecutorService();

        var psi = service.SetupProcessInfo(
            provider: "codex",
            workingDirectory: "/tmp",
            profile: ExecutionProfile.ReadOnly
        );

        Assert.Equal("codex", psi.FileName);
        Assert.Contains("--sandbox", psi.ArgumentList);
        Assert.Contains("read-only", psi.ArgumentList);
        Assert.DoesNotContain("--dangerously-bypass-approvals-and-sandbox", psi.ArgumentList);
    }

    [Fact]
    public void SetupProcessInfo_Codex_Workspace_BypassesSandbox()
    {
        using var service = CreateCliExecutorService();

        var psi = service.SetupProcessInfo(
            provider: "codex",
            workingDirectory: "/tmp",
            profile: ExecutionProfile.Workspace
        );

        Assert.Equal("codex", psi.FileName);
        Assert.Contains("--dangerously-bypass-approvals-and-sandbox", psi.ArgumentList);
        Assert.DoesNotContain("--sandbox", psi.ArgumentList);
    }

    [Fact]
    public void SetupProcessInfo_OpenCode_ReadOnly_DoesNotSkipPermissions()
    {
        using var service = CreateCliExecutorService();

        var psi = service.SetupProcessInfo(
            provider: "opencode",
            workingDirectory: "/tmp",
            profile: ExecutionProfile.ReadOnly
        );

        Assert.Equal("opencode", psi.FileName);
        Assert.Contains("run", psi.ArgumentList);
        Assert.DoesNotContain("--dangerously-skip-permissions", psi.ArgumentList);
    }

    [Fact]
    public void SetupProcessInfo_OpenCode_Workspace_SkipsPermissions()
    {
        using var service = CreateCliExecutorService();

        var psi = service.SetupProcessInfo(
            provider: "opencode",
            workingDirectory: "/tmp",
            profile: ExecutionProfile.Workspace
        );

        Assert.Equal("opencode", psi.FileName);
        Assert.Contains("--dangerously-skip-permissions", psi.ArgumentList);
    }

    [Fact]
    public void SetupProcessInfo_Claude_ReadOnly_EnforcesPlanMode()
    {
        using var service = CreateCliExecutorService();

        var psi = service.SetupProcessInfo(
            provider: "claude",
            workingDirectory: "/tmp",
            profile: ExecutionProfile.ReadOnly
        );

        Assert.Equal("claude", psi.FileName);
        Assert.Contains("--permission-mode", psi.ArgumentList);
        Assert.Contains("plan", psi.ArgumentList);
        Assert.DoesNotContain("--dangerously-skip-permissions", psi.ArgumentList);
    }

    [Fact]
    public void SetupProcessInfo_Claude_Workspace_SkipsPermissions()
    {
        using var service = CreateCliExecutorService();

        var psi = service.SetupProcessInfo(
            provider: "claude",
            workingDirectory: "/tmp",
            profile: ExecutionProfile.Workspace
        );

        Assert.Equal("claude", psi.FileName);
        Assert.Contains("--dangerously-skip-permissions", psi.ArgumentList);
        Assert.DoesNotContain("--permission-mode", psi.ArgumentList);
    }

    [Fact]
    public void SetupProcessInfo_Claude_IncludesSystemPromptCorrectly()
    {
        using var service = CreateCliExecutorService();

        var psi = service.SetupProcessInfo(
            provider: "claude",
            workingDirectory: "/tmp",
            systemPrompt: "You are a specialized test bot.",
            profile: ExecutionProfile.Workspace
        );

        Assert.Contains("--system-prompt", psi.ArgumentList);
        Assert.Contains("You are a specialized test bot.", psi.ArgumentList);
    }

    [Fact]
    public void SetupProcessInfo_Copilot_Workspace_AllowsAllTools()
    {
        using var service = CreateCliExecutorService();

        var psi = service.SetupProcessInfo(
            provider: "copilot",
            workingDirectory: "/tmp",
            profile: ExecutionProfile.Workspace
        );

        Assert.Equal("copilot", psi.FileName);
        Assert.Contains("--allow-all-tools", psi.ArgumentList);
    }

    [Fact]
    public void SetupProcessInfo_Copilot_ReadOnly_DoesNotAllowAllTools()
    {
        using var service = CreateCliExecutorService();

        var psi = service.SetupProcessInfo(
            provider: "copilot",
            workingDirectory: "/tmp",
            profile: ExecutionProfile.ReadOnly
        );

        Assert.Equal("copilot", psi.FileName);
        Assert.DoesNotContain("--allow-all-tools", psi.ArgumentList);
    }

    [Fact]
    public void SetupProcessInfo_SetsEnvironmentVariablesCorrectly()
    {
        using var service = CreateCliExecutorService();

        var psi = service.SetupProcessInfo(
            provider: "antigravity",
            workingDirectory: "/tmp",
            profile: ExecutionProfile.Workspace
        );

        Assert.Equal("false", psi.EnvironmentVariables["GEMINI_SANDBOX"]);
        Assert.Equal("true", psi.EnvironmentVariables["GEMINI_CLI_TRUST_WORKSPACE"]);
        Assert.Equal("false", psi.EnvironmentVariables["ANTIGRAVITY_SANDBOX"]);
        Assert.Equal("true", psi.EnvironmentVariables["ANTIGRAVITY_CLI_TRUST_WORKSPACE"]);
    }

    /// <summary>Runs a real shell process: <c>model == "fast"</c> exits at once, anything else runs <paramref name="script"/>.</summary>
    private sealed class ShellAdapter(string script) : BaseProviderAdapter
    {
        private int _launches;
        public int Launches => Volatile.Read(ref _launches);

        public override bool CanHandle(string provider) => true;

        public override System.Diagnostics.ProcessStartInfo CreateProcessStartInfo(ProviderLaunchContext context)
        {
            Interlocked.Increment(ref _launches);
            var psi = CreateBaseProcessStartInfo("/bin/sh", null);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("cat >/dev/null; " + (context.Model == "fast" ? "echo ok" : script));
            return psi;
        }
    }

    private static CliExecutorService CreateShellService(ShellAdapter adapter, int? opencodeFirstOutputSeconds = null, CliSettings? settings = null)
    {
        var values = new Dictionary<string, string?>();
        if (opencodeFirstOutputSeconds is { } seconds)
            values["AiSettings:FirstOutputTimeoutSeconds:opencode"] = seconds.ToString();

        return new CliExecutorService(
            NullLogger<CliExecutorService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(),
            new ServiceCollection().BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(settings ?? new CliSettings()),
            Array.Empty<ICliOutputParser>(),
            new IProviderAdapter[] { adapter });
    }

    [Fact]
    public async Task ExecuteAsync_SilentProcess_IsKilledAtFirstOutputTimeout()
    {
        using var service = CreateShellService(new ShellAdapter("sleep 60"), opencodeFirstOutputSeconds: 1);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await service.ExecuteAsync("hi", "opencode");

        Assert.StartsWith("[Error:", result.Output);
        Assert.Contains("produced no output within 1s", result.Output);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task ExecuteStreamAsync_SilentProcess_IsKilledAtFirstOutputTimeout()
    {
        using var service = CreateShellService(new ShellAdapter("sleep 60"), opencodeFirstOutputSeconds: 1);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var chunks = new List<string?>();
        await foreach (var chunk in service.ExecuteStreamAsync("hi", "opencode"))
            chunks.Add(chunk.Text);

        var error = Assert.Single(chunks);
        Assert.StartsWith("⚠️ [opencode]", error);
        Assert.Contains("no output within 1s", error);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task ExecuteAsync_ProcessThatAlreadyProducedOutput_IsNotKilledByFirstOutputTimeout()
    {
        using var service = CreateShellService(new ShellAdapter("""echo '{"type":"step_start"}'; sleep 3; echo done"""), opencodeFirstOutputSeconds: 1);

        var result = await service.ExecuteAsync("hi", "opencode");

        Assert.DoesNotContain("no output within", result.Output);
        Assert.DoesNotContain("[Error:", result.Output);
    }

    [Fact]
    public async Task ExecuteAsync_ProviderWithoutFirstOutputTimeout_MayStaySilent()
    {
        using var service = CreateShellService(new ShellAdapter("sleep 3; echo done"), opencodeFirstOutputSeconds: 1);

        var result = await service.ExecuteAsync("hi", "copilot");

        Assert.DoesNotContain("[Error:", result.Output);
        Assert.Contains("done", result.Output);
    }

    [Fact]
    public async Task BackgroundWork_CannotOccupyEverySlot_AndReleasesItsSlotWhenCancelled()
    {
        var adapter = new ShellAdapter("sleep 60");
        using var service = CreateShellService(adapter, settings: new CliSettings { MaxConcurrentProcesses = 3, MaxConcurrentBackgroundProcesses = 2 });
        using var hung = new CancellationTokenSource();

        var background = new List<Task>();
        using (CliWorkload.Background())
        {
            for (int i = 0; i < 3; i++)
                background.Add(service.ExecuteAsync("hi", "copilot", ct: hung.Token));
        }

        for (int i = 0; i < 50 && adapter.Launches < 2; i++) await Task.Delay(100);
        await Task.Delay(500);
        Assert.Equal(2, adapter.Launches); // the third background job is queued, not running

        var chat = await service.ExecuteAsync("hi", "copilot", model: "fast").WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Contains("ok", chat.Output);
        Assert.Equal(3, adapter.Launches);

        hung.Cancel();
        await Task.WhenAll(background.Select(t => t.ContinueWith(_ => { })));

        using (CliWorkload.Background())
        {
            var afterRelease = await service.ExecuteAsync("hi", "copilot", model: "fast").WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Contains("ok", afterRelease.Output);
        }
    }

    [Fact]
    public async Task CliWorkload_Scope_RestoresPreviousValue()
    {
        Assert.False(CliWorkload.IsBackground);
        using (CliWorkload.Background())
        {
            Assert.True(CliWorkload.IsBackground);
            await Task.Yield();
            Assert.True(CliWorkload.IsBackground);
        }
        Assert.False(CliWorkload.IsBackground);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Theory]
    [InlineData("lmstudio", "http://localhost:1234/v1/chat/completions")]
    [InlineData("lm-studio", "http://localhost:1234/v1/chat/completions")]
    [InlineData("llamacpp", "http://localhost:8080/v1/chat/completions")]
    [InlineData("llama-cpp", "http://localhost:8080/v1/chat/completions")]
    [InlineData("llama.cpp", "http://localhost:8080/v1/chat/completions")]
    [InlineData("deepseek", "https://api.deepseek.com/v1/chat/completions")]
    public async Task ExecuteAsync_RoutesOpenAiCompatibleProviders_ViaRegistry(string providerAlias, string expectedUrl)
    {
        string? requestedUrl = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            requestedUrl = req.RequestUri?.ToString();
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"compat ok"}}],"model":"m1"}""", System.Text.Encoding.UTF8, "application/json")
            };
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DeepSeek:ApiKey"] = "test-key",
                ["LmStudio:Enabled"] = "true",
                ["LlamaCpp:Enabled"] = "true",
                ["DeepSeek:Enabled"] = "true"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(handler));
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddSingleton<OpenAiCompatibleProviderRegistry>();
        using var sp = services.BuildServiceProvider();

        using var cli = new CliExecutorService(
            NullLogger<CliExecutorService>.Instance,
            config,
            sp,
            Microsoft.Extensions.Options.Options.Create(new CliSettings()),
            Array.Empty<ICliOutputParser>());

        var result = await cli.ExecuteAsync("hello", providerAlias);
        Assert.Equal("compat ok", result.Output);
        Assert.Equal(expectedUrl, requestedUrl);
    }
}
