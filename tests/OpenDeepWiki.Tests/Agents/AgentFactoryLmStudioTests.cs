using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenDeepWiki.Agents;
using OpenDeepWiki.Models.Admin;
using OpenDeepWiki.Services.Admin;
using OpenDeepWiki.Services.Wiki;
using OpenDeepWiki.Tests.Chat.Config;
using Xunit;

namespace OpenDeepWiki.Tests.Agents;

public class AgentFactoryLmStudioTests
{
    [Theory]
    [InlineData(null, "http://127.0.0.1:1234/v1")]
    [InlineData("", "http://127.0.0.1:1234/v1")]
    [InlineData("   ", "http://127.0.0.1:1234/v1")]
    [InlineData("http://127.0.0.1:1234", "http://127.0.0.1:1234/v1")]
    [InlineData("http://127.0.0.1:1234/", "http://127.0.0.1:1234/v1")]
    [InlineData("http://host.docker.internal:1234", "http://host.docker.internal:1234/v1")]
    [InlineData("http://host.docker.internal:1234/", "http://host.docker.internal:1234/v1")]
    [InlineData("http://127.0.0.1:1234/v1", "http://127.0.0.1:1234/v1")]
    [InlineData("http://127.0.0.1:1234/v1/", "http://127.0.0.1:1234/v1")]
    public void NormalizeLmStudioEndpoint_NormalizesExpectedUrls(string? input, string expected)
    {
        var normalized = AgentFactory.NormalizeLmStudioEndpoint(input);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("LMStudio", AiRequestType.LMStudio)]
    [InlineData("lmstudio", AiRequestType.LMStudio)]
    [InlineData("lm-studio", AiRequestType.LMStudio)]
    [InlineData("lm_studio", AiRequestType.LMStudio)]
    [InlineData("LM Studio", AiRequestType.LMStudio)]
    [InlineData("OpenAI", AiRequestType.OpenAI)]
    [InlineData("Gemini", AiRequestType.Gemini)]
    [InlineData("google", AiRequestType.Gemini)]
    public void TryParseRequestType_ParsesKnownVariants(string input, AiRequestType expected)
    {
        var parsed = AgentFactory.TryParseRequestType(input);
        Assert.Equal(expected, parsed);
    }

    [Fact]
    public void ResolveModel_UsesExpectedDefaults()
    {
        Assert.Equal("google/gemma-4-e4b", AgentFactory.ResolveModel("", AiRequestType.LMStudio));
        Assert.Equal("google/gemma-4-e4b", AgentFactory.ResolveModel(null, AiRequestType.LMStudio));
        Assert.Equal("custom/model", AgentFactory.ResolveModel("custom/model", AiRequestType.LMStudio));
        Assert.Equal("gemini-4-neon", AgentFactory.ResolveModel("", AiRequestType.Gemini));
    }

    [Fact]
    public void ResolveOptions_OpenAiUsesOfficialDefaultEndpoint()
    {
        var resolved = AgentFactory.ResolveOptions(
            new AiRequestOptions { RequestType = AiRequestType.OpenAI },
            allowEnvironmentFallback: false);

        Assert.Equal(AiRequestType.OpenAI, resolved.RequestType);
        Assert.Equal("https://api.openai.com/v1", resolved.Endpoint);
        Assert.DoesNotContain("routin.ai", resolved.Endpoint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveOptions_LmStudioHandlesEmptyApiKeyAndNormalizesEndpoint()
    {
        var resolved = AgentFactory.ResolveOptions(
            new AiRequestOptions
            {
                RequestType = AiRequestType.LMStudio,
                Endpoint = "http://host.docker.internal:1234",
                ApiKey = ""
            },
            allowEnvironmentFallback: false);

        Assert.Equal(AiRequestType.LMStudio, resolved.RequestType);
        Assert.Equal("http://host.docker.internal:1234/v1", resolved.Endpoint);
        Assert.Equal("lm-studio", resolved.ApiKey);
    }

    [Fact]
    public void ResolveOptions_LmStudioPreservesExplicitApiKey()
    {
        var resolved = AgentFactory.ResolveOptions(
            new AiRequestOptions
            {
                RequestType = AiRequestType.LMStudio,
                Endpoint = "http://127.0.0.1:1234",
                ApiKey = "my-local-token"
            },
            allowEnvironmentFallback: false);

        Assert.Equal("http://127.0.0.1:1234/v1", resolved.Endpoint);
        Assert.Equal("my-local-token", resolved.ApiKey);
    }

    [Fact]
    public void CreateChatClientInternal_LmStudioWithEmptyApiKeyAndEmptyModel_DoesNotThrow()
    {
        var client = AgentFactory.CreateChatClientInternal(
            string.Empty,
            new AiRequestOptions
            {
                RequestType = AiRequestType.LMStudio,
                Endpoint = "http://127.0.0.1:1234",
                ApiKey = ""
            });

        Assert.NotNull(client);
    }

    [Fact]
    public void SystemSettingDefaults_ApplySettingToOption_ParsesLmStudioVariants()
    {
        var options = new WikiGeneratorOptions();

        SystemSettingDefaults.ApplySettingToOption(options, "WIKI_CATALOG_REQUEST_TYPE", "lm-studio");
        SystemSettingDefaults.ApplySettingToOption(options, "WIKI_CONTENT_REQUEST_TYPE", "lmstudio");

        Assert.Equal(AiRequestType.LMStudio, options.CatalogRequestType);
        Assert.Equal(AiRequestType.LMStudio, options.ContentRequestType);
    }

    [Fact]
    public async Task AdminToolsService_CreateModelConfig_AcceptsLmStudioWithEmptyApiKey()
    {
        var dbOptions = new DbContextOptionsBuilder<TestConfigDbContext>()
            .UseInMemoryDatabase($"lmstudio-model-test-{Guid.NewGuid()}")
            .Options;

        await using var context = new TestConfigDbContext(dbOptions);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Skills:BasePath"] = Path.Combine(Path.GetTempPath(), $"skills-{Guid.NewGuid()}")
            })
            .Build();

        var service = new AdminToolsService(context, NullLogger<AdminToolsService>.Instance, config);

        var created = await service.CreateModelConfigAsync(new ModelConfigRequest
        {
            Name = "Local Gemma 4",
            Provider = "lm-studio",
            ModelId = "",
            Endpoint = "http://127.0.0.1:1234",
            ApiKey = "",
            IsActive = true
        });

        Assert.Equal("LMStudio", created.Provider);
        Assert.Equal("google/gemma-4-e4b", created.ModelId);
        Assert.Equal("http://127.0.0.1:1234/v1", created.Endpoint);
        Assert.False(created.HasApiKey);
    }

    [Fact]
    public async Task AdminToolsService_UpdateModelConfig_PreservesExistingLmStudioApiKeyWhenBlankOnEdit()
    {
        var dbOptions = new DbContextOptionsBuilder<TestConfigDbContext>()
            .UseInMemoryDatabase($"lmstudio-update-key-test-{Guid.NewGuid()}")
            .Options;

        await using var context = new TestConfigDbContext(dbOptions);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Skills:BasePath"] = Path.Combine(Path.GetTempPath(), $"skills-{Guid.NewGuid()}")
            })
            .Build();

        var service = new AdminToolsService(context, NullLogger<AdminToolsService>.Instance, config);

        var created = await service.CreateModelConfigAsync(new ModelConfigRequest
        {
            Name = "Protected LM Studio",
            Provider = "LMStudio",
            ModelId = "google/gemma-4-e4b",
            Endpoint = "http://127.0.0.1:1234",
            ApiKey = "existing-lm-token",
            IsActive = true
        });

        Assert.True(created.HasApiKey);

        var updated = await service.UpdateModelConfigAsync(created.Id, new ModelConfigRequest
        {
            Name = "Protected LM Studio Renamed",
            Provider = "LMStudio",
            ModelId = "qwen2.5-coder-7b",
            Endpoint = "http://host.docker.internal:1234",
            ApiKey = "",
            IsActive = true
        });

        Assert.True(updated);

        var saved = await context.ModelConfigs.FirstAsync(m => m.Id == created.Id);
        Assert.Equal("Protected LM Studio Renamed", saved.Name);
        Assert.Equal("qwen2.5-coder-7b", saved.ModelId);
        Assert.Equal("http://host.docker.internal:1234/v1", saved.Endpoint);
        Assert.Equal("existing-lm-token", saved.ApiKey);
    }

    [Fact]
    public async Task AdminToolsService_TestModelConnection_NormalizesEndpointAndParsesModels()
    {
        var dbOptions = new DbContextOptionsBuilder<TestConfigDbContext>()
            .UseInMemoryDatabase($"lmstudio-conn-test-{Guid.NewGuid()}")
            .Options;

        await using var context = new TestConfigDbContext(dbOptions);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Skills:BasePath"] = Path.Combine(Path.GetTempPath(), $"skills-{Guid.NewGuid()}")
            })
            .Build();

        Uri? capturedUri = null;
        bool hadAuthHeader = false;

        var handler = new StubHttpMessageHandler(request =>
        {
            capturedUri = request.RequestUri;
            hadAuthHeader = request.Headers.Authorization != null;
            var json = """
                       {
                         "object": "list",
                         "data": [
                           { "id": "google/gemma-4-e4b", "object": "model" },
                           { "id": "qwen2.5-coder-7b-instruct", "object": "model" }
                         ]
                       }
                       """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var factory = new StubHttpClientFactory(new HttpClient(handler));
        var service = new AdminToolsService(context, NullLogger<AdminToolsService>.Instance, config, factory);

        var result = await service.TestModelConnectionAsync(new ModelConnectionTestRequest
        {
            Provider = "LMStudio",
            Endpoint = "http://127.0.0.1:1234",
            ApiKey = ""
        });

        Assert.True(result.Connected);
        Assert.Equal("http://127.0.0.1:1234/v1", result.Endpoint);
        Assert.Equal("http://127.0.0.1:1234/v1/models", capturedUri?.ToString());
        Assert.False(hadAuthHeader);
        Assert.Contains("google/gemma-4-e4b", result.Models);
        Assert.Contains("qwen2.5-coder-7b-instruct", result.Models);
    }

    [Fact]
    public void CreateChatClientInternal_LmStudio_PropagatesNetworkTimeoutToPipeline()
    {
        var chatClient = AgentFactory.CreateChatClientInternal(
            "google/gemma-4-e4b",
            new AiRequestOptions
            {
                RequestType = AiRequestType.LMStudio,
                Endpoint = "http://127.0.0.1:1234",
                ApiKey = ""
            });

        var innerChatClient = Microsoft.Extensions.AI.ChatClientExtensions.GetService<OpenAI.Chat.ChatClient>(chatClient);
        Assert.NotNull(innerChatClient);

        using var msg = innerChatClient!.Pipeline.CreateMessage();
        var expected = AgentFactory.ResolveNetworkTimeout(AiRequestType.LMStudio);
        Assert.Equal(expected, msg.NetworkTimeout);
    }

    [Fact]
    public void WikiGenerator_ResolveDocumentParallelism_CapsLmStudioToOneByDefault()
    {
        var lmOptions = new WikiGeneratorOptions
        {
            ContentRequestType = AiRequestType.LMStudio,
            ParallelCount = 3
        };
        var geminiOptions = new WikiGeneratorOptions
        {
            ContentRequestType = AiRequestType.Gemini,
            ParallelCount = 3
        };

        Assert.Equal(1, WikiGenerator.ResolveDocumentParallelism(lmOptions));
        Assert.Equal(3, WikiGenerator.ResolveDocumentParallelism(geminiOptions));
    }

    [Fact]
    public async Task OpenAiStreaming_ZeroSdkRetries_FailsImmediatelyOnTimeoutWithoutHiddenRetries()
    {
        var handler = new DelayedHttpMessageHandler(TimeSpan.FromSeconds(2));
        using var httpClient = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        var options = new OpenAI.OpenAIClientOptions
        {
            Endpoint = new Uri("http://127.0.0.1:1234/v1"),
            NetworkTimeout = TimeSpan.FromMilliseconds(200),
            RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(maxRetries: 0),
            Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(httpClient)
        };
        var client = new OpenAI.OpenAIClient(new System.ClientModel.ApiKeyCredential("lm-studio"), options)
            .GetChatClient("test-model")
            .AsIChatClient();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hi")]))
            {
            }
        });

        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task OpenAiStreaming_UsesConfiguredNetworkTimeoutNotDefault100s()
    {
        var handler = new DelayedHttpMessageHandler(TimeSpan.FromSeconds(2));
        using var httpClient = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        var options = new OpenAI.OpenAIClientOptions
        {
            Endpoint = new Uri("http://127.0.0.1:1234/v1"),
            NetworkTimeout = TimeSpan.FromMilliseconds(250),
            Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(httpClient)
        };
        var client = new OpenAI.OpenAIClient(new System.ClientModel.ApiKeyCredential("lm-studio"), options)
            .GetChatClient("test-model")
            .AsIChatClient();

        var ex = await Assert.ThrowsAsync<AggregateException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hi")]))
            {
            }
        });

        Assert.Contains("0:00:00.25", ex.ToString());
    }

    [Fact]
    public async Task OpenAiStreaming_SlowSseBodyRead_UsesConfiguredNetworkTimeout()
    {
        var handler = new SlowSseBodyHttpMessageHandler(TimeSpan.FromSeconds(2));
        using var httpClient = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        var options = new OpenAI.OpenAIClientOptions
        {
            Endpoint = new Uri("http://127.0.0.1:1234/v1"),
            NetworkTimeout = TimeSpan.FromMilliseconds(250),
            Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(httpClient)
        };
        var client = new OpenAI.OpenAIClient(new System.ClientModel.ApiKeyCredential("lm-studio"), options)
            .GetChatClient("test-model")
            .AsIChatClient();

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hi")]))
            {
            }
        });

        Assert.Contains("0:00:00.25", ex.ToString());
    }

    private sealed class SlowSseBodyHttpMessageHandler(TimeSpan chunkDelay) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new DelayedReadStream(chunkDelay))
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(response);
        }
    }

    private sealed class DelayedReadStream(TimeSpan delay) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DelayedHttpMessageHandler(TimeSpan delay) : HttpMessageHandler
    {
        public int CallCount => _callCount;
        private int _callCount;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            await Task.Delay(delay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
