using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenDeepWiki.Agents;
using OpenDeepWiki.EFCore;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Services.Chat;
using OpenDeepWiki.Services.Repositories;
using OpenDeepWiki.Services.Wiki;
using OpenDeepWiki.Sqlite;
using Xunit;

namespace OpenDeepWiki.Tests.Services.Chat;

public class ChatAssistantLocalRepoTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _localRepoDir;
    private readonly string _clonedReposRoot;

    public ChatAssistantLocalRepoTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ChatAssistantLocalRepoTests_{Guid.NewGuid():N}");
        _localRepoDir = Path.Combine(_tempRoot, "mounted-local-repo");
        _clonedReposRoot = Path.Combine(_tempRoot, "cloned-repos");

        Directory.CreateDirectory(Path.Combine(_localRepoDir, "src"));
        Directory.CreateDirectory(Path.Combine(_clonedReposRoot, "acme", "cloned-repo", "tree", "src"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private async Task<(SqliteConnection Connection, SqliteDbContext Db)> CreateInMemoryDbAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<SqliteDbContext>()
            .UseSqlite(connection)
            .Options;

        var db = new SqliteDbContext(options);
        await db.Database.EnsureCreatedAsync();
        return (connection, db);
    }

    private ChatAssistantService CreateService(SqliteDbContext db, WikiGeneratorOptions? wikiOptions = null)
    {
        var repoOptions = Options.Create(new RepositoryAnalyzerOptions
        {
            RepositoriesDirectory = _clonedReposRoot
        });

        var agentFactory = new AgentFactory(Options.Create(new AiRequestOptions()));

        return new ChatAssistantService(
            db,
            new StubContextFactory(db),
            agentFactory,
            new StubMcpToolConverter(),
            new StubSkillToolConverter(),
            repoOptions,
            new StubChatLogService(),
            NullLogger<ChatAssistantService>.Instance,
            Options.Create(wikiOptions ?? new WikiGeneratorOptions
            {
                ContentModel = "gemini-4-neon",
                ContentApiKey = "test-api-key",
                ContentRequestType = AiRequestType.Gemini
            }));
    }

    [Fact]
    public async Task GetConfigAndModels_WhenNoDbConfigAndEnvConfigured_AutoEnablesWithEnvFallback()
    {
        await using var tuple = new AsyncDisposableDb(await CreateInMemoryDbAsync());
        var service = CreateService(tuple.Db);

        var config = await service.GetConfigAsync();
        var models = await service.GetAvailableModelsAsync();

        Assert.True(config.IsEnabled);
        Assert.Equal(ChatAssistantService.EnvDefaultModelId, config.DefaultModelId);
        Assert.Contains(ChatAssistantService.EnvDefaultModelId, config.EnabledModelIds);

        var model = Assert.Single(models);
        Assert.Equal(ChatAssistantService.EnvDefaultModelId, model.Id);
        Assert.Equal("gemini-4-neon", model.ModelId);
        Assert.Equal("Gemini", model.Provider);
        Assert.True(model.IsEnabled);
    }

    [Fact]
    public async Task GetConfig_WhenNoDbConfigAndLmStudioConfiguredWithoutApiKey_AutoEnables()
    {
        await using var tuple = new AsyncDisposableDb(await CreateInMemoryDbAsync());
        var service = CreateService(tuple.Db, new WikiGeneratorOptions
        {
            ContentModel = "google/gemma-4-e4b",
            ContentApiKey = null,
            ContentEndpoint = "http://127.0.0.1:1234/v1",
            ContentRequestType = AiRequestType.LMStudio
        });

        var config = await service.GetConfigAsync();
        var models = await service.GetAvailableModelsAsync();

        Assert.True(config.IsEnabled);
        var model = Assert.Single(models);
        Assert.Equal("LMStudio", model.Provider);
        Assert.Equal("google/gemma-4-e4b", model.ModelId);
    }

    [Fact]
    public async Task GetConfig_WhenAdminExplicitlyDisables_ReturnsDisabled()
    {
        await using var tuple = new AsyncDisposableDb(await CreateInMemoryDbAsync());
        tuple.Db.ChatAssistantConfigs.Add(new ChatAssistantConfig
        {
            Id = Guid.NewGuid(),
            IsEnabled = false,
            CreatedAt = DateTime.UtcNow
        });
        await tuple.Db.SaveChangesAsync();

        var service = CreateService(tuple.Db);
        var config = await service.GetConfigAsync();
        var models = await service.GetAvailableModelsAsync();

        Assert.False(config.IsEnabled);
        Assert.Empty(models);
    }

    [Fact]
    public async Task ResolveRepositoryDirectory_LocalPathRepo_ReturnsLocalDirectoryFlagTrue()
    {
        await using var tuple = new AsyncDisposableDb(await CreateInMemoryDbAsync());
        var userId = Guid.NewGuid().ToString();
        tuple.Db.Users.Add(new User { Id = userId, Name = "dev", Email = "dev@example.com" });
        tuple.Db.Repositories.Add(new Repository
        {
            Id = Guid.NewGuid().ToString(),
            OwnerUserId = userId,
            OrgName = "local",
            RepoName = "mounted",
            GitUrl = _localRepoDir,
            Status = RepositoryStatus.Completed
        });
        await tuple.Db.SaveChangesAsync();

        var service = CreateService(tuple.Db);
        var (dir, isLocal) = await service.ResolveRepositoryDirectoryAsync("local", "mounted");

        Assert.True(isLocal);
        Assert.Equal(Path.GetFullPath(_localRepoDir), dir);
    }

    [Fact]
    public async Task ResolveRepositoryDirectory_FileUriLocalRepo_ResolvesLocalPath()
    {
        await using var tuple = new AsyncDisposableDb(await CreateInMemoryDbAsync());
        var userId = Guid.NewGuid().ToString();
        tuple.Db.Users.Add(new User { Id = userId, Name = "dev", Email = "dev@example.com" });
        tuple.Db.Repositories.Add(new Repository
        {
            Id = Guid.NewGuid().ToString(),
            OwnerUserId = userId,
            OrgName = "local",
            RepoName = "file-uri",
            GitUrl = new Uri(_localRepoDir).AbsoluteUri,
            Status = RepositoryStatus.Completed
        });
        await tuple.Db.SaveChangesAsync();

        var service = CreateService(tuple.Db);
        var (dir, isLocal) = await service.ResolveRepositoryDirectoryAsync("local", "file-uri");

        Assert.True(isLocal);
        Assert.Equal(Path.GetFullPath(_localRepoDir), dir);
    }

    [Fact]
    public async Task ResolveRepositoryDirectory_ClonedRepo_FallsBackToClonedTreeDirectory()
    {
        await using var tuple = new AsyncDisposableDb(await CreateInMemoryDbAsync());
        var service = CreateService(tuple.Db);

        var (dir, isLocal) = await service.ResolveRepositoryDirectoryAsync("acme", "cloned-repo");

        Assert.False(isLocal);
        Assert.Equal(Path.GetFullPath(Path.Combine(_clonedReposRoot, "acme", "cloned-repo", "tree")), dir);
    }

    [Theory]
    [InlineData("Gemini", AiRequestType.Gemini)]
    [InlineData("gemini", AiRequestType.Gemini)]
    [InlineData("LMStudio", AiRequestType.LMStudio)]
    [InlineData("lm-studio", AiRequestType.LMStudio)]
    [InlineData("Anthropic", AiRequestType.Anthropic)]
    [InlineData("OpenAI", AiRequestType.OpenAI)]
    [InlineData("AzureOpenAI", AiRequestType.AzureOpenAI)]
    public void ParseRequestType_SupportsAllConfiguredProviders(string provider, AiRequestType expected)
    {
        Assert.Equal(expected, ChatAssistantService.ParseRequestType(provider));
    }

    private sealed class AsyncDisposableDb((SqliteConnection Connection, SqliteDbContext Db) pair) : IAsyncDisposable
    {
        public SqliteDbContext Db { get; } = pair.Db;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await pair.Connection.DisposeAsync();
        }
    }

    private sealed class StubContextFactory(IContext context) : IContextFactory
    {
        public IContext CreateContext() => context;
    }

    private sealed class StubMcpToolConverter : IMcpToolConverter
    {
        public Task<List<AITool>> ConvertMcpConfigsToToolsAsync(
            List<string> mcpIds,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new List<AITool>());
    }

    private sealed class StubSkillToolConverter : ISkillToolConverter
    {
        public Task<List<AITool>> ConvertSkillConfigsToToolsAsync(
            List<string> skillIds,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new List<AITool>());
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
