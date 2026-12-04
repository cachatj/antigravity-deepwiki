using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Models.Admin;
using OpenDeepWiki.Services.Admin;
using OpenDeepWiki.Sqlite;
using Xunit;

namespace OpenDeepWiki.Tests.Services.Admin;

public class AdminToolsConnectionTestTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteDbContext _db;

    public AdminToolsConnectionTestTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<SqliteDbContext>()
            .UseSqlite(_connection)
            .Options;

        _db = new SqliteDbContext(options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task TestModelConnectionAsync_Gemini_UsesGoogleEndpointAndKeyHeaderAndStripsModelsPrefix()
    {
        HttpRequestMessage? captured = null;
        string? capturedHeader = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            captured = req;
            if (req.Headers.TryGetValues("x-goog-api-key", out var values))
            {
                capturedHeader = values.FirstOrDefault();
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"models":[{"name":"models/gemini-4-neon"},{"name":"models/gemini-2.5-flash"}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var service = CreateService(handler);
        var result = await service.TestModelConnectionAsync(new ModelConnectionTestRequest
        {
            Provider = "Google",
            ApiKey = "gemini-secret"
        });

        Assert.True(result.Connected);
        Assert.NotNull(captured);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models", captured!.RequestUri!.ToString());
        Assert.Equal("gemini-secret", capturedHeader);
        Assert.Contains("gemini-4-neon", result.Models);
        Assert.Contains("gemini-2.5-flash", result.Models);
    }

    [Fact]
    public async Task TestModelConnectionAsync_Anthropic_StripsMessagesSuffixAndUsesAnthropicHeaders()
    {
        HttpRequestMessage? captured = null;
        string? apiKeyHeader = null;
        string? versionHeader = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            captured = req;
            if (req.Headers.TryGetValues("x-api-key", out var k)) apiKeyHeader = k.FirstOrDefault();
            if (req.Headers.TryGetValues("anthropic-version", out var v)) versionHeader = v.FirstOrDefault();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"data":[{"id":"claude-sonnet-4-20250514"}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var service = CreateService(handler);
        var result = await service.TestModelConnectionAsync(new ModelConnectionTestRequest
        {
            Provider = "Anthropic",
            Endpoint = "https://api.anthropic.com/v1/messages",
            ApiKey = "anthropic-secret"
        });

        Assert.True(result.Connected);
        Assert.NotNull(captured);
        Assert.Equal("https://api.anthropic.com/v1/models", captured!.RequestUri!.ToString());
        Assert.Equal("anthropic-secret", apiKeyHeader);
        Assert.Equal("2023-06-01", versionHeader);
        Assert.Contains("claude-sonnet-4-20250514", result.Models);
    }

    [Fact]
    public async Task TestModelConnectionAsync_AzureOpenAI_UsesApiKeyHeaderAndAzureModelsUrl()
    {
        HttpRequestMessage? captured = null;
        string? apiKeyHeader = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            captured = req;
            if (req.Headers.TryGetValues("api-key", out var k)) apiKeyHeader = k.FirstOrDefault();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"gpt-4o"}]}""", Encoding.UTF8, "application/json")
            };
        });

        var service = CreateService(handler);
        var result = await service.TestModelConnectionAsync(new ModelConnectionTestRequest
        {
            Provider = "AzureOpenAI",
            Endpoint = "https://my-resource.openai.azure.com",
            ApiKey = "azure-secret"
        });

        Assert.True(result.Connected);
        Assert.NotNull(captured);
        Assert.Equal("https://my-resource.openai.azure.com/openai/models?api-version=2024-10-21", captured!.RequestUri!.ToString());
        Assert.Equal("azure-secret", apiKeyHeader);
    }

    [Fact]
    public async Task TestModelConnectionAsync_WithModelConfigId_UsesStoredApiKeyWhenOmitted()
    {
        _db.ModelConfigs.Add(new ModelConfig
        {
            Id = "saved-model-1",
            Name = "Saved Anthropic",
            Provider = "Anthropic",
            ModelId = "claude-sonnet-4-20250514",
            Endpoint = "https://api.anthropic.com/v1",
            ApiKey = "stored-secret-key",
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();

        string? capturedKey = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.Headers.TryGetValues("x-api-key", out var k)) capturedKey = k.FirstOrDefault();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"claude-sonnet-4-20250514"}]}""", Encoding.UTF8, "application/json")
            };
        });

        var service = CreateService(handler);
        var result = await service.TestModelConnectionAsync(new ModelConnectionTestRequest
        {
            ModelConfigId = "saved-model-1"
        });

        Assert.True(result.Connected);
        Assert.Equal("stored-secret-key", capturedKey);
    }

    private AdminToolsService CreateService(HttpMessageHandler handler)
    {
        return new AdminToolsService(
            _db,
            NullLogger<AdminToolsService>.Instance,
            new ConfigurationBuilder().Build(),
            new StubHttpClientFactory(handler));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new HttpClient(handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
