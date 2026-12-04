using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenDeepWiki.Agents;
using OpenDeepWiki.EFCore;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Infrastructure;
using OpenDeepWiki.Services.Chat;
using OpenDeepWiki.Services.Repositories;
using OpenDeepWiki.Services.Wiki;
using OpenDeepWiki.Sqlite;
using Xunit;

namespace OpenDeepWiki.Tests.Services.Chat;

public class ChatAssistantModelResolutionTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteDbContext _db;

    public ChatAssistantModelResolutionTests()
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

    private ChatAssistantService CreateService(
        WikiGeneratorOptions? wikiOptions = null,
        AiRequestOptions? aiOptions = null)
    {
        return new ChatAssistantService(
            _db,
            new StubContextFactory(_db),
            new AgentFactory(Options.Create(aiOptions ?? new AiRequestOptions())),
            new StubMcpToolConverter(),
            new StubSkillToolConverter(),
            Options.Create(new RepositoryAnalyzerOptions()),
            new StubChatLogService(),
            NullLogger<ChatAssistantService>.Instance,
            Options.Create(wikiOptions ?? new WikiGeneratorOptions()),
            Options.Create(aiOptions ?? new AiRequestOptions()));
    }

    [Fact]
    public async Task GetConfigAsync_WhenNoConfigRowExistsAndActiveModelExists_AutoEnables()
    {
        _db.ModelConfigs.Add(new ModelConfig
        {
            Id = "model-1",
            Name = "Primary Model",
            Provider = "Anthropic",
            ModelId = "claude-sonnet-4-20250514",
            ApiKey = "test-key",
            IsDefault = true,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();

        var service = CreateService();
        var config = await service.GetConfigAsync();

        Assert.True(config.IsEnabled);
        Assert.Equal("model-1", config.DefaultModelId);
        Assert.Contains("model-1", config.EnabledModelIds);
    }

    [Fact]
    public async Task GetConfigAsync_WhenExplicitlyDisabledByAdmin_RespectsDisabledState()
    {
        _db.ChatAssistantConfigs.Add(new ChatAssistantConfig
        {
            Id = Guid.NewGuid(),
            IsEnabled = false,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        _db.ModelConfigs.Add(new ModelConfig
        {
            Id = "model-1",
            Name = "Primary Model",
            Provider = "OpenAI",
            ModelId = "gpt-4o",
            ApiKey = "test-key",
            IsDefault = true,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();

        var service = CreateService();
        var config = await service.GetConfigAsync();

        Assert.False(config.IsEnabled);
    }

    [Fact]
    public async Task GetConfigAndModels_WhenOnlyAiRequestOptionsConfigured_AutoEnablesWithChatEnvFallback()
    {
        var aiOptions = new AiRequestOptions
        {
            RequestType = AiRequestType.Anthropic,
            ApiKey = "claude-test-key",
            Endpoint = "https://api.anthropic.com/v1/messages"
        };
        var service = CreateService(new WikiGeneratorOptions(), aiOptions);

        var config = await service.GetConfigAsync();
        var models = await service.GetAvailableModelsAsync();

        Assert.True(config.IsEnabled);
        Assert.Equal(ChatAssistantService.EnvDefaultModelId, config.DefaultModelId);
        var model = Assert.Single(models);
        Assert.Equal("Anthropic", model.Provider);
        Assert.Equal(AgentFactory.DefaultAnthropicModel, model.ModelId);
    }

    [Fact]
    public async Task ResolveCandidateModelsAsync_OrdersPrimaryThenBackupDbThenEnvFallbacks()
    {
        _db.ModelConfigs.AddRange(
            new ModelConfig
            {
                Id = "backup-db",
                Name = "Backup DB",
                Provider = "OpenAI",
                ModelId = "gpt-4o",
                ApiKey = "openai-key",
                IsDefault = false,
                IsActive = true,
                CreatedAt = DateTime.UtcNow.AddMinutes(-5)
            },
            new ModelConfig
            {
                Id = "primary-db",
                Name = "Primary DB",
                Provider = "Anthropic",
                ModelId = "claude-sonnet-4-20250514",
                ApiKey = "anthropic-key",
                IsDefault = true,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
        await _db.SaveChangesAsync();

        var wikiOptions = new WikiGeneratorOptions
        {
            ContentModel = "gemini-4-neon",
            ContentApiKey = "gemini-key",
            ContentRequestType = AiRequestType.Gemini
        };
        var aiOptions = new AiRequestOptions
        {
            RequestType = AiRequestType.LMStudio,
            Endpoint = "http://127.0.0.1:1234/v1"
        };

        var service = CreateService(wikiOptions, aiOptions);
        var config = new ChatAssistantConfigDto
        {
            IsEnabled = true,
            EnabledModelIds = new List<string> { "primary-db" },
            DefaultModelId = "primary-db"
        };

        var candidates = await service.ResolveCandidateModelsAsync("primary-db", config, CancellationToken.None);

        Assert.Equal(4, candidates.Count);
        Assert.Equal("primary-db", candidates[0].Id);
        Assert.Equal("backup-db", candidates[1].Id);
        Assert.Equal("LMStudio", candidates[2].Provider);
        Assert.Equal("Gemini", candidates[3].Provider);
    }

    [Fact]
    public async Task DbInitializer_SeedsModelAndChatConfigFromConfigurationWhenEmpty()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CHAT_REQUEST_TYPE"] = "Anthropic",
                ["CHAT_API_KEY"] = "test-claude-key",
                ["ENDPOINT"] = "https://api.anthropic.com/v1/messages",
                ["WIKI_CONTENT_REQUEST_TYPE"] = "Gemini",
                ["WIKI_CONTENT_MODEL"] = "gemini-4-neon",
                ["WIKI_CONTENT_API_KEY"] = "test-gemini-key"
            })
            .Build();

        using var sp = new StubServiceProvider(_db, config);
        await DbInitializer.InitializeAsync(sp);

        var models = await _db.ModelConfigs.Where(m => !m.IsDeleted).ToListAsync();
        Assert.Equal(2, models.Count);
        Assert.Single(models, m => m.IsDefault && m.Provider == "Anthropic");
        Assert.Single(models, m => !m.IsDefault && m.Provider == "Gemini");

        var chatConfig = await _db.ChatAssistantConfigs.FirstOrDefaultAsync(c => !c.IsDeleted);
        Assert.NotNull(chatConfig);
        Assert.True(chatConfig!.IsEnabled);
        Assert.NotNull(chatConfig.DefaultModelId);
    }

    private sealed class StubServiceProvider : IServiceProvider, IServiceScopeFactory, IServiceScope
    {
        private readonly SqliteDbContext _db;
        private readonly IConfiguration _configuration;

        public StubServiceProvider(SqliteDbContext db, IConfiguration configuration)
        {
            _db = db;
            _configuration = configuration;
        }

        public IServiceProvider ServiceProvider => this;

        public IServiceScope CreateScope() => this;

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IServiceScopeFactory)) return this;
            if (serviceType == typeof(IContext)) return _db;
            if (serviceType == typeof(IConfiguration)) return _configuration;
            return null;
        }

        public void Dispose() { }
    }

    private sealed class StubContextFactory(IContext context) : IContextFactory
    {
        public IContext CreateContext() => context;
    }

    private sealed class StubMcpToolConverter : IMcpToolConverter
    {
        public Task<List<AITool>> ConvertMcpConfigsToToolsAsync(
            List<string> mcpIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new List<AITool>());
    }

    private sealed class StubSkillToolConverter : ISkillToolConverter
    {
        public Task<List<AITool>> ConvertSkillConfigsToToolsAsync(
            List<string> skillIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new List<AITool>());
    }

    private sealed class StubChatLogService : IChatLogService
    {
        public Task<ChatLogDto> RecordChatLogAsync(RecordChatLogDto dto, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatLogDto());

        public Task<PaginatedChatLogsDto> GetLogsAsync(ChatLogQueryDto query, CancellationToken cancellationToken = default)
            => Task.FromResult(new PaginatedChatLogsDto());

        public Task<ChatLogDto?> GetLogByIdAsync(Guid id, string appId, CancellationToken cancellationToken = default)
            => Task.FromResult<ChatLogDto?>(null);

        public Task LogChatErrorAsync(Guid sessionId, Exception ex, string modelUsed = "", CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
