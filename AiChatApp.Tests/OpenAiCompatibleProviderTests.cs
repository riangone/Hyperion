using System.Net;
using System.Text;
using System.Text.Json;
using AiChatApp.Services.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiChatApp.Tests;

public class OpenAiCompatibleProviderTests
{
    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = (req, _) => Task.FromResult(handler(req));
        }

        public FakeHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    private sealed class FakeHttpClientFactory : IHttpClientFactory
    {
        private readonly Func<string, HttpClient> _factory;

        public FakeHttpClientFactory(Func<string, HttpClient> factory)
        {
            _factory = factory;
        }

        public HttpClient CreateClient(string name) => _factory(name);
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void IsConfigured_ReturnsFalse_WhenDeepSeekApiKeyIsEmpty()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "",
            ["DeepSeek:Enabled"] = "true"
        });

        var client = new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var provider = new OpenAiCompatibleProvider(
            client, config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);

        Assert.False(provider.IsConfigured);
    }

    [Fact]
    public void IsConfigured_ReturnsFalse_WhenDisabled()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "test-key",
            ["DeepSeek:Enabled"] = "false",
            ["LmStudio:Enabled"] = "false"
        });

        var client = new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var ds = new OpenAiCompatibleProvider(
            client, config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);
        var lms = new OpenAiCompatibleProvider(
            client, config, OpenAiCompatibleProviderOptions.LmStudio, NullLogger<OpenAiCompatibleProvider>.Instance);

        Assert.False(ds.IsEnabled);
        Assert.False(ds.IsConfigured);
        Assert.False(lms.IsEnabled);
        Assert.False(lms.IsConfigured);
    }

    [Fact]
    public void ApiKey_FallsBackToEnvironmentVariable_WhenConfigKeyIsEmpty()
    {
        const string envVar = "TEST_OPENAICOMPAT_DEEPSEEK_KEY";
        var previous = Environment.GetEnvironmentVariable(envVar);
        try
        {
            Environment.SetEnvironmentVariable(envVar, "env-secret-key");
            var config = BuildConfig(new Dictionary<string, string?>
            {
                ["DeepSeek:ApiKey"] = "",
                ["DeepSeek:Enabled"] = "true"
            });

            var options = OpenAiCompatibleProviderOptions.DeepSeek with
            {
                ApiKeyEnvVars = new[] { envVar }
            };

            var client = new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
            var provider = new OpenAiCompatibleProvider(client, config, options, NullLogger<OpenAiCompatibleProvider>.Instance);

            Assert.True(provider.IsConfigured);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, previous);
        }
    }

    [Fact]
    public void DynamicConfig_ReflectsRuntimeChanges_WithoutRecreatingProvider()
    {
        var values = new Dictionary<string, string?>
        {
            ["LmStudio:BaseUrl"] = "http://localhost:1234",
            ["LmStudio:DefaultModel"] = "model-a",
            ["LmStudio:Enabled"] = "true"
        };
        var config = BuildConfig(values);
        var client = new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var provider = new OpenAiCompatibleProvider(
            client, config, OpenAiCompatibleProviderOptions.LmStudio, NullLogger<OpenAiCompatibleProvider>.Instance);

        Assert.Equal("http://localhost:1234/v1", provider.BaseUrl);
        Assert.Equal("model-a", provider.DefaultModel);
        Assert.True(provider.IsEnabled);

        config["LmStudio:BaseUrl"] = "http://127.0.0.1:9999/v1/";
        config["LmStudio:DefaultModel"] = "model-b";
        config["LmStudio:Enabled"] = "false";

        Assert.Equal("http://127.0.0.1:9999/v1", provider.BaseUrl);
        Assert.Equal("model-b", provider.DefaultModel);
        Assert.False(provider.IsEnabled);
    }

    [Theory]
    [InlineData("http://localhost:1234", "http://localhost:1234/v1", "http://localhost:1234/v1")]
    [InlineData("http://localhost:1234/", "http://localhost:1234/v1", "http://localhost:1234/v1")]
    [InlineData("http://localhost:1234/v1", "http://localhost:1234/v1", "http://localhost:1234/v1")]
    [InlineData("http://localhost:1234/v1/", "http://localhost:1234/v1", "http://localhost:1234/v1")]
    [InlineData("http://localhost:8080", "http://localhost:8080/v1", "http://localhost:8080/v1")]
    [InlineData("http://localhost:8080/v1/", "http://localhost:8080/v1", "http://localhost:8080/v1")]
    [InlineData("https://api.deepseek.com", "https://api.deepseek.com", "https://api.deepseek.com/v1")]
    [InlineData("https://api.deepseek.com/", "https://api.deepseek.com", "https://api.deepseek.com/v1")]
    [InlineData("https://api.deepseek.com/v1/", "https://api.deepseek.com", "https://api.deepseek.com/v1")]
    [InlineData(null, "https://api.deepseek.com", "https://api.deepseek.com/v1")]
    public void NormalizeBaseUrl_HandlesV1AndTrailingSlashes(string? raw, string defaultUrl, string expected)
    {
        Assert.Equal(expected, OpenAiCompatibleProvider.NormalizeBaseUrl(raw, defaultUrl));
    }

    [Fact]
    public async Task LmStudio_And_LlamaCpp_SendRequestsToNormalizedEndpoints_WithoutAuthOrThinkingField()
    {
        var requestedUris = new List<string>();
        var authHeaders = new List<string?>();
        string? capturedChatPayload = null;

        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            requestedUris.Add(req.RequestUri!.ToString());
            authHeaders.Add(req.Headers.Authorization?.ToString());

            if (req.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"qwen2.5-coder"}]}""", Encoding.UTF8, "application/json")
                };
            }

            capturedChatPayload = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"local ok"}}]}""", Encoding.UTF8, "application/json")
            };
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["LmStudio:BaseUrl"] = "http://localhost:1234/",
            ["LlamaCpp:BaseUrl"] = "http://localhost:8080/v1/"
        });

        var lmStudio = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.LmStudio, NullLogger<OpenAiCompatibleProvider>.Instance);
        var llamaCpp = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.LlamaCpp, NullLogger<OpenAiCompatibleProvider>.Instance);

        var lmsModels = await lmStudio.GetModelsAsync();
        var lmsChat = await lmStudio.ChatAsync("hello");
        var llamaModels = await llamaCpp.GetModelsAsync();
        var llamaChat = await llamaCpp.ChatAsync("hello", model: "llama-3");

        Assert.Equal(new[] { "qwen2.5-coder" }, lmsModels);
        Assert.Equal("local ok", lmsChat.Output);
        Assert.Equal(new[] { "qwen2.5-coder" }, llamaModels);
        Assert.Equal("local ok", llamaChat.Output);
        Assert.Equal("llama-3", llamaChat.Model);

        Assert.Equal(new[]
        {
            "http://localhost:1234/v1/models",
            "http://localhost:1234/v1/chat/completions",
            "http://localhost:8080/v1/models",
            "http://localhost:8080/v1/chat/completions"
        }, requestedUris);

        Assert.All(authHeaders, h => Assert.Null(h));
        Assert.NotNull(capturedChatPayload);
        Assert.DoesNotContain("\"thinking\"", capturedChatPayload);
    }

    [Fact]
    public async Task GetModelsAsync_DeepSeek_ParsesModelsFromApiResponse_WithBearerAuth()
    {
        var jsonResponse = @"{
            ""object"": ""list"",
            ""data"": [
                { ""id"": ""deepseek-flash"" },
                { ""id"": ""deepseek-v4-pro"" }
            ]
        }";

        Uri? requestUri = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            requestUri = req.RequestUri;
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal("test-key", req.Headers.Authorization?.Parameter);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonResponse, Encoding.UTF8, "application/json")
            };
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "test-key",
            ["DeepSeek:BaseUrl"] = "https://api.deepseek.com",
            ["DeepSeek:Enabled"] = "true"
        });

        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);
        var models = await provider.GetModelsAsync();

        Assert.Equal("https://api.deepseek.com/v1/models", requestUri?.ToString());
        Assert.Equal(2, models.Count);
        Assert.Contains("deepseek-flash", models);
        Assert.Contains("deepseek-v4-pro", models);
    }

    [Fact]
    public async Task GetModelsAsync_UsesShortCache_AndRefreshesAfterInvalidation()
    {
        int callCount = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"data\":[{{\"id\":\"model-v{callCount}\"}}]}}", Encoding.UTF8, "application/json")
            };
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["LmStudio:BaseUrl"] = "http://localhost:1234/v1"
        });

        var options = OpenAiCompatibleProviderOptions.LmStudio with
        {
            ModelsCacheDuration = TimeSpan.FromMinutes(1)
        };
        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, options, NullLogger<OpenAiCompatibleProvider>.Instance);

        var first = await provider.GetModelsAsync();
        var second = await provider.GetModelsAsync();

        Assert.Equal(1, callCount);
        Assert.Equal(new[] { "model-v1" }, first);
        Assert.Equal(new[] { "model-v1" }, second);

        provider.InvalidateModelsCache();
        var third = await provider.GetModelsAsync();

        Assert.Equal(2, callCount);
        Assert.Equal(new[] { "model-v2" }, third);
    }

    [Fact]
    public async Task GetModelsAsync_FallsBackToStaticModels_ForDeepSeek_AndEmptyForLocal()
    {
        var failingHandler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var dsConfig = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "",
            ["DeepSeek:Enabled"] = "true"
        });
        var lmsConfig = BuildConfig(new Dictionary<string, string?>
        {
            ["LmStudio:Enabled"] = "true"
        });

        var ds = new OpenAiCompatibleProvider(
            new HttpClient(failingHandler), dsConfig, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);
        var lms = new OpenAiCompatibleProvider(
            new HttpClient(failingHandler), lmsConfig, OpenAiCompatibleProviderOptions.LmStudio, NullLogger<OpenAiCompatibleProvider>.Instance);

        var dsModels = await ds.GetModelsAsync();
        var lmsModels = await lms.GetModelsAsync();

        Assert.Equal(new[] { "deepseek-flash", "deepseek-v4-pro", "deepseek-chat", "deepseek-reasoner" }, dsModels);
        Assert.Empty(lmsModels);
    }

    [Fact]
    public async Task GetModelsWithDetailsAsync_DeepSeek_ReturnsLabelsDefaultAndCapabilities()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "test-key",
            ["DeepSeek:Enabled"] = "true"
        });

        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);

        var details = await provider.GetModelsWithDetailsAsync();
        var json = JsonSerializer.Serialize(details);
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(4, doc.RootElement.GetArrayLength());
        var flash = doc.RootElement[0];
        Assert.Equal("deepseek-flash", flash.GetProperty("value").GetString());
        Assert.Equal("DeepSeek V4.1 Flash", flash.GetProperty("label").GetString());
        Assert.True(flash.GetProperty("isDefault").GetBoolean());
        Assert.True(flash.GetProperty("capabilities").GetProperty("Thinking").GetBoolean());
        Assert.True(flash.GetProperty("capabilities").GetProperty("Streaming").GetBoolean());
    }

    [Fact]
    public async Task IsAvailableAsync_ChecksConfiguredAndEndpointStatus()
    {
        var unconfiguredConfig = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "",
            ["DeepSeek:Enabled"] = "true"
        });

        bool calledWhenUnconfigured = false;
        var unconfiguredProvider = new OpenAiCompatibleProvider(
            new HttpClient(new FakeHttpMessageHandler(_ =>
            {
                calledWhenUnconfigured = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            })),
            unconfiguredConfig,
            OpenAiCompatibleProviderOptions.DeepSeek,
            NullLogger<OpenAiCompatibleProvider>.Instance);

        Assert.False(await unconfiguredProvider.IsAvailableAsync());
        Assert.False(calledWhenUnconfigured);

        var lmsConfig = BuildConfig(new Dictionary<string, string?>());
        var okProvider = new OpenAiCompatibleProvider(
            new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            lmsConfig,
            OpenAiCompatibleProviderOptions.LmStudio,
            NullLogger<OpenAiCompatibleProvider>.Instance);
        var downProvider = new OpenAiCompatibleProvider(
            new HttpClient(new FakeHttpMessageHandler(_ => throw new HttpRequestException("connection refused"))),
            lmsConfig,
            OpenAiCompatibleProviderOptions.LlamaCpp,
            NullLogger<OpenAiCompatibleProvider>.Instance);

        Assert.True(await okProvider.IsAvailableAsync());
        Assert.False(await downProvider.IsAvailableAsync());
    }

    [Fact]
    public async Task ChatAsync_DeepSeek_ReturnsContentAndTokens()
    {
        var jsonResponse = @"{
            ""id"": ""ds-123"",
            ""model"": ""deepseek-flash"",
            ""choices"": [
                {
                    ""index"": 0,
                    ""message"": {
                        ""role"": ""assistant"",
                        ""content"": ""Hello from DeepSeek!""
                    }
                }
            ],
            ""usage"": {
                ""prompt_tokens"": 10,
                ""completion_tokens"": 5,
                ""total_tokens"": 15
            }
        }";

        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(jsonResponse, Encoding.UTF8, "application/json")
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "test-key",
            ["DeepSeek:Enabled"] = "true"
        });

        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);
        var result = await provider.ChatAsync("hi", "system prompt", "deepseek-flash", thinking: false);

        Assert.Equal("Hello from DeepSeek!", result.Output);
        Assert.Equal("deepseek-flash", result.Model);
        Assert.Equal(10, result.PromptTokens);
        Assert.Equal(5, result.CompletionTokens);
        Assert.Equal(15, result.TotalTokens);
    }

    [Fact]
    public async Task ChatAsync_DefaultThinkingIsDisabledInPayload_AndStripsReasoning()
    {
        string? capturedPayload = null;
        var jsonResponse = @"{
            ""id"": ""ds-456"",
            ""model"": ""deepseek-flash"",
            ""choices"": [
                {
                    ""index"": 0,
                    ""message"": {
                        ""role"": ""assistant"",
                        ""reasoning_content"": ""secret chain of thought"",
                        ""content"": ""Final answer""
                    }
                }
            ]
        }";

        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            capturedPayload = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonResponse, Encoding.UTF8, "application/json")
            };
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "test-key",
            ["DeepSeek:Enabled"] = "true"
        });

        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);
        var result = await provider.GetResponseAsync("hi");

        Assert.NotNull(capturedPayload);
        Assert.Contains("\"thinking\":{\"type\":\"disabled\"}", capturedPayload);
        Assert.Equal("Final answer", result.Output);
        Assert.DoesNotContain("secret chain of thought", result.Output);
    }

    [Fact]
    public async Task ChatAsync_ThinkingEnabled_FormatsReasoningAndInlineThinkTags()
    {
        string? capturedPayload = null;
        var jsonResponse = @"{
            ""model"": ""deepseek-reasoner"",
            ""choices"": [
                {
                    ""message"": {
                        ""reasoning_content"": ""line 1\nline 2"",
                        ""content"": ""<think>inline thought</think>\n\nFinal answer""
                    }
                }
            ]
        }";

        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            capturedPayload = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonResponse, Encoding.UTF8, "application/json")
            };
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "test-key"
        });

        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);

        var enabledResult = await provider.ChatAsync("hi", model: "deepseek-reasoner", thinking: true);
        Assert.Contains("\"thinking\":{\"type\":\"enabled\"}", capturedPayload);
        Assert.StartsWith("> [Thinking]", enabledResult.Output);
        Assert.Contains("> line 1", enabledResult.Output);
        Assert.Contains("> line 2", enabledResult.Output);
        Assert.Contains("> inline thought", enabledResult.Output);
        Assert.EndsWith("Final answer", enabledResult.Output);

        var disabledResult = await provider.ChatAsync("hi", model: "deepseek-reasoner", thinking: false);
        Assert.Equal("Final answer", disabledResult.Output);
    }

    [Fact]
    public async Task GetResponseStreamAsync_StreamsDeltas()
    {
        var sseData = "data: {\"choices\":[{\"delta\":{\"content\":\"Hello \"}}]}\n\n" +
                      "data: {\"choices\":[{\"delta\":{\"content\":\"World!\"}}],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":4,\"total_tokens\":12}}\n\n" +
                      "data: [DONE]\n\n";

        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sseData, Encoding.UTF8, "text/event-stream")
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "test-key",
            ["DeepSeek:Enabled"] = "true"
        });

        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);
        var chunks = new List<StreamChunk>();

        await foreach (var chunk in provider.GetResponseStreamAsync("hi"))
        {
            chunks.Add(chunk);
        }

        var fullText = string.Concat(chunks.Where(c => c.Text != null).Select(c => c.Text));
        Assert.Equal("Hello World!", fullText);
        Assert.Equal(12, chunks.Last().TotalTokens);
    }

    [Fact]
    public async Task StreamChatAsync_StreamsReasoningAndContent_AndInvokesCallback()
    {
        var sseData = "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"step 1\\nstep 2\"}}]}\n\n" +
                      "data: {\"choices\":[{\"delta\":{\"content\":\"Answer: \"}}]}\n\n" +
                      "data: {\"choices\":[{\"delta\":{\"content\":\"42\"}}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":7,\"total_tokens\":12}}\n\n" +
                      "data: [DONE]\n\n";

        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sseData, Encoding.UTF8, "text/event-stream")
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "test-key"
        });

        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);

        var receivedChunks = new List<string>();
        var result = await provider.StreamChatAsync(
            "what is the answer?",
            thinking: true,
            onChunk: chunk =>
            {
                receivedChunks.Add(chunk);
                return Task.CompletedTask;
            });

        Assert.Equal("> [Thinking]\n> step 1\n> step 2\n\nAnswer: 42", result.Output);
        Assert.Equal(result.Output, string.Concat(receivedChunks));
        Assert.Equal(5, result.PromptTokens);
        Assert.Equal(7, result.CompletionTokens);
        Assert.Equal(12, result.TotalTokens);
    }

    [Fact]
    public async Task GetResponseStreamAsync_HandlesInlineThinkTagsSplitAcrossChunks()
    {
        var sseData = "data: {\"choices\":[{\"delta\":{\"content\":\"<thi\"}}]}\n\n" +
                      "data: {\"choices\":[{\"delta\":{\"content\":\"nk>hidden\"}}]}\n\n" +
                      "data: {\"choices\":[{\"delta\":{\"content\":\" step</thi\"}}]}\n\n" +
                      "data: {\"choices\":[{\"delta\":{\"content\":\"nk>\\n\\nVisible\"}}]}\n\n" +
                      "data: [DONE]\n\n";

        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sseData, Encoding.UTF8, "text/event-stream")
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "test-key"
        });

        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);

        var thinkingOn = await provider.StreamChatAsync("q", thinking: true);
        var thinkingOff = await provider.StreamChatAsync("q", thinking: false);

        Assert.Equal("> [Thinking]\n> hidden step\n\nVisible", thinkingOn.Output);
        Assert.Equal("Visible", thinkingOff.Output);
    }

    [Fact]
    public async Task ChatAsync_And_Stream_ReturnError_WhenDeepSeekApiKeyMissing()
    {
        bool httpCalled = false;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            httpCalled = true;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "",
            ["DeepSeek:Enabled"] = "true"
        });

        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);

        var chatRes = await provider.ChatAsync("hi");
        var streamRes = await provider.StreamChatAsync("hi");

        Assert.False(httpCalled);
        Assert.StartsWith("[Error:", chatRes.Output);
        Assert.Contains("DeepSeek", chatRes.Output);
        Assert.StartsWith("[Error:", streamRes.Output);
    }

    [Fact]
    public async Task ChatAsync_And_Stream_ReturnError_OnHttpFailure()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("rate limit exceeded", Encoding.UTF8, "text/plain")
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "test-key"
        });

        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.DeepSeek, NullLogger<OpenAiCompatibleProvider>.Instance);

        var chatRes = await provider.ChatAsync("hi");
        var streamRes = await provider.StreamChatAsync("hi");

        Assert.Contains("HTTP 429", chatRes.Output);
        Assert.Contains("rate limit exceeded", chatRes.Output);
        Assert.Contains("HTTP 429", streamRes.Output);
    }

    [Fact]
    public async Task ChatAsync_ReturnsTimeoutError_WhenRequestTimesOut()
    {
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["LmStudio:BaseUrl"] = "http://localhost:1234/v1"
        });

        var options = OpenAiCompatibleProviderOptions.LmStudio with
        {
            RequestTimeout = TimeSpan.FromMilliseconds(50)
        };
        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, options, NullLogger<OpenAiCompatibleProvider>.Instance);

        var res = await provider.ChatAsync("hi");
        Assert.StartsWith("[Error:", res.Output);
        Assert.Contains("超时", res.Output);
    }

    [Fact]
    public async Task ChatAsync_PropagatesCallerCancellation()
    {
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["LmStudio:BaseUrl"] = "http://localhost:1234/v1"
        });
        var provider = new OpenAiCompatibleProvider(
            new HttpClient(handler), config, OpenAiCompatibleProviderOptions.LmStudio, NullLogger<OpenAiCompatibleProvider>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.ChatAsync("hi", ct: cts.Token));
    }

    [Fact]
    public void Registry_ResolvesBuiltInProviders_AndHandlesUnknown()
    {
        var requestedClientNames = new List<string>();
        var factory = new FakeHttpClientFactory(name =>
        {
            requestedClientNames.Add(name);
            return new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        });

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DeepSeek:ApiKey"] = "ds-key"
        });

        var registry = new OpenAiCompatibleProviderRegistry(factory, config, NullLoggerFactory.Instance);

        Assert.True(registry.TryGet("lmstudio", out var lms));
        Assert.True(registry.TryGet("LM-Studio", out var lmsAlias));
        Assert.Same(lms, lmsAlias);
        Assert.Equal("lmstudio", lms!.ProviderId);

        Assert.True(registry.TryGet("llamacpp", out var llama));
        Assert.True(registry.TryGet("llama.cpp", out var llamaAlias));
        Assert.Same(llama, llamaAlias);
        Assert.Equal("llamacpp", llama!.ProviderId);

        var ds = registry.Get("deepseek");
        Assert.Equal("deepseek", ds.ProviderId);
        Assert.True(ds.IsConfigured);

        Assert.False(registry.TryGet("unknown-provider", out var missing));
        Assert.Null(missing);
        Assert.Throws<KeyNotFoundException>(() => registry.Get("unknown-provider"));
        Assert.Equal(new[] { "lmstudio", "llamacpp", "deepseek" }, requestedClientNames);
    }
}
