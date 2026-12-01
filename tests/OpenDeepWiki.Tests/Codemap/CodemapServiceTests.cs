using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenDeepWiki.Agents;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Services.Codemap;
using OpenDeepWiki.Services.Repositories;
using OpenDeepWiki.Services.Wiki;
using OpenDeepWiki.Sqlite;
using Xunit;

namespace OpenDeepWiki.Tests.Codemap;

public class CodemapServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _localRepoDir;
    private readonly string _clonedReposRoot;

    static CodemapServiceTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public CodemapServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"CodemapServiceTests_{Guid.NewGuid():N}");
        _localRepoDir = Path.Combine(_tempRoot, "local-repo");
        _clonedReposRoot = Path.Combine(_tempRoot, "cloned-data");

        Directory.CreateDirectory(Path.Combine(_localRepoDir, "src"));
        Directory.CreateDirectory(Path.Combine(_clonedReposRoot, "acme", "cloned-app", "tree", "src"));

        File.WriteAllText(
            Path.Combine(_localRepoDir, "src", "AuthService.cs"),
            """
            namespace Demo;

            public class AuthService
            {
                public bool ValidateToken(string token)
                {
                    return !string.IsNullOrWhiteSpace(token) && token.StartsWith("Bearer ");
                }
            }
            """);

        File.WriteAllBytes(
            Path.Combine(_clonedReposRoot, "acme", "cloned-app", "tree", "src", "gbk.txt"),
            Encoding.GetEncoding("GB18030").GetBytes("第一行：认证流程\n第二行：令牌校验"));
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

        var userId = Guid.NewGuid().ToString();
        db.Users.Add(new User { Id = userId, Name = "dev", Email = "dev@example.com" });

        db.Repositories.Add(new Repository
        {
            Id = Guid.NewGuid().ToString(),
            OwnerUserId = userId,
            OrgName = "local",
            RepoName = "demo",
            GitUrl = _localRepoDir,
            Status = RepositoryStatus.Completed
        });

        db.Repositories.Add(new Repository
        {
            Id = Guid.NewGuid().ToString(),
            OwnerUserId = userId,
            OrgName = "acme",
            RepoName = "cloned-app",
            GitUrl = "https://github.com/acme/cloned-app.git",
            Status = RepositoryStatus.Completed
        });

        await db.SaveChangesAsync();
        return (connection, db);
    }

    private CodemapService CreateService(SqliteDbContext db, ICodemapClientFactory clientFactory)
    {
        var analyzerOptions = Options.Create(new RepositoryAnalyzerOptions
        {
            RepositoriesDirectory = _clonedReposRoot
        });
        var wikiOptions = Options.Create(new WikiGeneratorOptions
        {
            ContentModel = "test-model",
            CatalogModel = "test-model"
        });
        var analyzer = new RepositoryAnalyzer(analyzerOptions, NullLogger<RepositoryAnalyzer>.Instance);

        return new CodemapService(
            db,
            analyzer,
            analyzerOptions,
            wikiOptions,
            clientFactory,
            NullLogger<CodemapService>.Instance);
    }

    [Fact]
    public async Task ReadRepoFileAsync_ResolvesLocalAndClonedRepositoriesWithEncodingFallback()
    {
        var (conn, db) = await CreateInMemoryDbAsync();
        await using var _ = db;
        using var __ = conn;

        var service = CreateService(db, new ScriptedCodemapClientFactory());

        // Local directory repository
        var localFile = await service.ReadRepoFileAsync("local", "demo", "src/AuthService.cs");
        Assert.Equal("src/AuthService.cs", localFile.Path);
        Assert.Equal("utf-8", localFile.Encoding);
        Assert.True(localFile.LineCount >= 8);
        Assert.Contains("ValidateToken", localFile.Content);

        // Cloned Git repository on disk with GB18030 file
        var clonedFile = await service.ReadRepoFileAsync("acme", "cloned-app", "src/gbk.txt");
        Assert.Equal("src/gbk.txt", clonedFile.Path);
        Assert.Equal("gb18030", clonedFile.Encoding);
        Assert.Equal(2, clonedFile.LineCount);
        Assert.Contains("认证流程", clonedFile.Content);
    }

    [Fact]
    public async Task ReadRepoFileAsync_BlocksPathTraversalAndMissingRepo()
    {
        var (conn, db) = await CreateInMemoryDbAsync();
        await using var _ = db;
        using var __ = conn;

        var service = CreateService(db, new ScriptedCodemapClientFactory());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.ReadRepoFileAsync("local", "demo", "../../etc/passwd"));

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            service.ReadRepoFileAsync("unknown", "missing", "README.md"));
    }

    [Fact]
    public async Task GenerateCodemapStreamAsync_EmitsTwoStageNdjsonAndGroundsCitationLines()
    {
        var (conn, db) = await CreateInMemoryDbAsync();
        await using var _ = db;
        using var __ = conn;

        // Deliberately give wrong line numbers (99-100) + trailing commas + markdown fence in Stage 1
        var stage1Response = """
            ```json
            {
              "title": "Authentication Flow",
              "summary": "Traces token validation [1a].",
              "sections": [
                {
                  "id": "1",
                  "title": "Token Validation",
                  "steps": [
                    {
                      "id": "1a",
                      "title": "Validate Bearer Token",
                      "description": "Checks that the token is non-empty and starts with Bearer.",
                      "citations": [
                        {
                          "file_path": "src/AuthService.cs",
                          "start_line": 99,
                          "end_line": 100,
                          "snippet": "public bool ValidateToken(string token)\n    {\n        return !string.IsNullOrWhiteSpace(token) && token.StartsWith(\"Bearer \");\n    }"
                        },
                      ]
                    },
                  ]
                },
              ]
            }
            ```
            """;

        var stage2Response = """
            {
              "title": "Authentication Flow",
              "summary": "Traces token validation [1a].",
              "sections": [
                {
                  "id": "1",
                  "title": "Token Validation",
                  "guide": "AuthService verifies incoming bearer tokens before granting access.",
                  "mermaid": "flowchart TD\n    A[\"Request\"] --> B[\"AuthService.ValidateToken\"]"
                }
              ]
            }
            """;

        var clientFactory = new ScriptedCodemapClientFactory(
            toolResponses: [stage1Response],
            simpleResponses: [stage2Response]);

        var service = CreateService(db, clientFactory);

        var events = new List<CodemapStreamEvent>();
        await foreach (var evt in service.GenerateCodemapStreamAsync(
                           "local", "demo",
                           new CodemapRequest { Question = "How does authentication work?", Language = "en" }))
        {
            events.Add(evt);
        }

        // Verify exact phase sequence
        Assert.Equal("phase", events[0].Type);
        Assert.Equal("analyzing", events[0].Phase);
        Assert.Equal("active", events[0].Status);

        Assert.Equal("phase", events[1].Type);
        Assert.Equal("analyzing", events[1].Phase);
        Assert.Equal("done", events[1].Status);

        Assert.Equal("phase", events[2].Type);
        Assert.Equal("initial_codemap", events[2].Phase);
        Assert.Equal("active", events[2].Status);

        Assert.Equal("codemap", events[3].Type);
        var skeleton = events[3].Data!;
        Assert.Equal("Authentication Flow", skeleton.Title);
        Assert.Single(skeleton.Sections);
        var citation = skeleton.Sections[0].Steps[0].Citations[0];
        Assert.Equal("src/AuthService.cs", citation.FilePath);
        // Grounded line range should overwrite LLM's bogus 99-100 with true lines 5-8
        Assert.Equal(5, citation.StartLine);
        Assert.Equal(8, citation.EndLine);

        Assert.Equal("phase", events[4].Type);
        Assert.Equal("initial_codemap", events[4].Phase);
        Assert.Equal("done", events[4].Status);

        Assert.Equal("phase", events[5].Type);
        Assert.Equal("diagrams", events[5].Phase);
        Assert.Equal("active", events[5].Status);

        Assert.Equal("codemap", events[6].Type);
        var enriched = events[6].Data!;
        Assert.Contains("AuthService verifies", enriched.Sections[0].Guide);
        Assert.Contains("flowchart TD", enriched.Sections[0].Mermaid);
        // Grounded citation from Stage 1 must be preserved after Stage 2 merge
        Assert.Equal(5, enriched.Sections[0].Steps[0].Citations[0].StartLine);

        Assert.Equal("phase", events[7].Type);
        Assert.Equal("diagrams", events[7].Phase);
        Assert.Equal("done", events[7].Status);

        Assert.Equal("done", events[8].Type);

        // Verify JSON wire format uses snake_case citation keys and exact contract property names
        var wireJson = JsonSerializer.Serialize(events[6]);
        Assert.Contains("\"file_path\":\"src/AuthService.cs\"", wireJson);
        Assert.Contains("\"start_line\":5", wireJson);
        Assert.Contains("\"end_line\":8", wireJson);
        Assert.Contains("\"mermaid\":", wireJson);
        Assert.Contains("\"guide\":", wireJson);
    }

    [Fact]
    public async Task GenerateCodemapStreamAsync_RetriesMalformedStage1AndDegradesGracefullyWhenStage2Fails()
    {
        var (conn, db) = await CreateInMemoryDbAsync();
        await using var _ = db;
        using var __ = conn;

        var validStage1 = """
            {
              " "title": "Auth Guide",
              "summary": "Overview",
              "sections": [
                {
                  "id": "1",
                  "title": "Auth",
                  "steps": [
                    {
                      "id": "1a",
                      "title": "Check Token",
                      "description": "Validates bearer header",
                      "citations": [
                        { "file_path": "src/AuthService.cs", "start_line": 5, "end_line": 8 }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        var clientFactory = new ScriptedCodemapClientFactory(
            toolResponses: ["NOT JSON AT ALL", validStage1],
            simpleResponses: ["BROKEN STAGE 2", "STILL BROKEN"]);

        var service = CreateService(db, clientFactory);

        var events = new List<CodemapStreamEvent>();
        await foreach (var evt in service.GenerateCodemapStreamAsync(
                           "local", "demo",
                           new CodemapRequest { Question = "Explain auth" }))
        {
            events.Add(evt);
        }

        // Stage 1 recovered on retry, Stage 2 degraded gracefully without failing the stream
        Assert.Contains(events, e => e.Type == "codemap" && e.Data?.Title == "Auth Guide");
        Assert.Contains(events, e => e.Type == "phase" && e.Phase == "diagrams" && e.Status == "done");
        Assert.Equal("done", events[^1].Type);
        Assert.DoesNotContain(events, e => e.Type == "error");
    }

    [Fact]
    public async Task GenerateCodemapStreamAsync_EmitsErrorForEmptyQuestionOrMissingRepo()
    {
        var (conn, db) = await CreateInMemoryDbAsync();
        await using var _ = db;
        using var __ = conn;

        var service = CreateService(db, new ScriptedCodemapClientFactory());

        var emptyEvents = new List<CodemapStreamEvent>();
        await foreach (var evt in service.GenerateCodemapStreamAsync("local", "demo", new CodemapRequest { Question = "  " }))
        {
            emptyEvents.Add(evt);
        }
        Assert.Single(emptyEvents);
        Assert.Equal("error", emptyEvents[0].Type);

        var missingEvents = new List<CodemapStreamEvent>();
        await foreach (var evt in service.GenerateCodemapStreamAsync("ghost", "repo", new CodemapRequest { Question = "How?" }))
        {
            missingEvents.Add(evt);
        }
        Assert.Equal("error", missingEvents[^1].Type);
    }

    private sealed class ScriptedCodemapClientFactory : ICodemapClientFactory
    {
        private readonly Queue<string> _toolResponses;
        private readonly Queue<string> _simpleResponses;

        public ScriptedCodemapClientFactory(
            IEnumerable<string>? toolResponses = null,
            IEnumerable<string>? simpleResponses = null)
        {
            _toolResponses = new Queue<string>(toolResponses ?? []);
            _simpleResponses = new Queue<string>(simpleResponses ?? []);
        }

        public IChatClient CreateToolClient(string model, AITool[] tools, AgentRunOptions runOptions, AiRequestOptions requestOptions)
        {
            var next = _toolResponses.Count > 0 ? _toolResponses.Dequeue() : string.Empty;
            return new FakeStreamingChatClient(next);
        }

        public IChatClient CreateSimpleClient(string model, int maxTokens, AiRequestOptions requestOptions)
        {
            var next = _simpleResponses.Count > 0 ? _simpleResponses.Dequeue() : string.Empty;
            return new FakeStreamingChatClient(next);
        }
    }

    private sealed class FakeStreamingChatClient(string responseText) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseText)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, responseText);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
