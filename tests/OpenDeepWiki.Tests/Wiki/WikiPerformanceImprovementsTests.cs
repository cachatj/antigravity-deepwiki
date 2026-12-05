using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using OpenDeepWiki.Agents;
using OpenDeepWiki.Agents.Tools;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Services.Repositories;
using OpenDeepWiki.Services.Wiki;
using OpenDeepWiki.Sqlite;
using Xunit;

namespace OpenDeepWiki.Tests.Wiki;

public class WikiPerformanceImprovementsTests : IDisposable
{
    private readonly string _repoDir;

    public WikiPerformanceImprovementsTests()
    {
        _repoDir = Path.Combine(Path.GetTempPath(), $"WikiPerfTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoDir);

        CreateFile("dags/etl.py", "from airflow import DAG\ndag = DAG('customer_etl')");
        CreateFile("sql/01_load.sql", "INSERT INTO customers SELECT * FROM staging_customers;");
        CreateFile("config/run.config", "run_type=WEEKLY\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(_repoDir))
        {
            Directory.Delete(_repoDir, recursive: true);
        }
    }

    private void CreateFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(_repoDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(fullPath, content);
    }

    [Fact]
    public void WikiGeneratorOptions_CollapsedRetryAndParallelismDefaults()
    {
        var options = new WikiGeneratorOptions();

        Assert.Equal(3, options.MaxRetryAttempts);
        Assert.Equal(1, options.PageRetries);
        Assert.Equal(25, options.MaxToolRoundTrips);
        Assert.Equal(8, options.ParallelCount);

        options.ContentRequestType = AiRequestType.Gemini;
        Assert.Equal(8, WikiGenerator.ResolveDocumentParallelism(options));

        options.ContentRequestType = AiRequestType.LMStudio;
        Assert.Equal(1, WikiGenerator.ResolveDocumentParallelism(options));
    }

    [Fact]
    public async Task GitTool_ReadFilesBatch_ReadsMultipleFilesAndTracksSources()
    {
        var gitTool = new GitTool(_repoDir);

        var output = await gitTool.ReadFilesAsync(["dags/etl.py", "sql/01_load.sql", "missing.sql"]);

        Assert.Contains("=== FILE: dags/etl.py ===", output);
        Assert.Contains("customer_etl", output);
        Assert.Contains("=== FILE: sql/01_load.sql ===", output);
        Assert.Contains("staging_customers", output);
        Assert.Contains("ERROR:", output); // inline error for missing.sql without failing batch

        var readFiles = gitTool.GetReadFiles();
        Assert.Contains("dags/etl.py", readFiles);
        Assert.Contains("sql/01_load.sql", readFiles);
        Assert.DoesNotContain("missing.sql", readFiles);
    }

    [Fact]
    public async Task GitTool_PreloadFilesAsync_RespectsBudgetAndTracksSources()
    {
        var gitTool = new GitTool(_repoDir);

        var (content, count) = await gitTool.PreloadFilesAsync(
            ["dags/etl.py", "sql/01_load.sql", "config/run.config", "nonexistent.txt"],
            maxTotalChars: 240_000);

        Assert.Equal(3, count);
        Assert.Contains("### `dags/etl.py`", content);
        Assert.Contains("### `sql/01_load.sql`", content);
        Assert.Contains("### `config/run.config`", content);
        Assert.Equal(3, gitTool.GetReadFiles().Count);
    }

    [Fact]
    public void GitTool_GetTools_RegistersReadFilesBatchTool()
    {
        var gitTool = new GitTool(_repoDir);
        var toolNames = gitTool.GetTools().OfType<AIFunction>().Select(t => t.Name).ToList();

        Assert.Contains("ReadFile", toolNames);
        Assert.Contains("ReadFiles", toolNames);
        Assert.Contains("ListFiles", toolNames);
        Assert.Contains("Grep", toolNames);
    }

    [Fact]
    public void CatalogItem_Sources_SerializesAndOmitsWhenNull()
    {
        var withSources = new CatalogItem
        {
            Title = "Step 1",
            Path = "pipeline.01-step",
            Order = 1,
            Sources = ["dags/etl.py", "sql/01_load.sql"]
        };
        var withoutSources = new CatalogItem
        {
            Title = "Overview",
            Path = "overview",
            Order = 0
        };

        var jsonWith = JsonSerializer.Serialize(withSources);
        var jsonWithout = JsonSerializer.Serialize(withoutSources);

        Assert.Contains("\"sources\"", jsonWith);
        Assert.DoesNotContain("\"sources\"", jsonWithout);

        var deserialized = JsonSerializer.Deserialize<CatalogItem>(jsonWith);
        Assert.NotNull(deserialized?.Sources);
        Assert.Equal(["dags/etl.py", "sql/01_load.sql"], deserialized!.Sources);
    }

    [Fact]
    public void ExtractFinalMarkdownDocument_StripsThinkTagsAndCodeFences()
    {
        var raw = """
            <think>Let me organize the documentation.</think>
            ```markdown
            # Step 1: Customer Master Ingestion

            ## Overview
            This pipeline step loads raw customer records into the staging table and validates primary keys.
            ```
            """;

        var extracted = WikiGenerator.ExtractFinalMarkdownDocument(raw);

        Assert.NotNull(extracted);
        Assert.StartsWith("# Step 1: Customer Master Ingestion", extracted);
        Assert.DoesNotContain("<think>", extracted);
        Assert.DoesNotContain("```markdown", extracted);
    }

    [Fact]
    public void ExtractFinalMarkdownDocument_RejectsShortChatter()
    {
        Assert.Null(WikiGenerator.ExtractFinalMarkdownDocument("Done! I updated the docs."));
        Assert.Null(WikiGenerator.ExtractFinalMarkdownDocument("<think>only thinking</think>"));
        Assert.Null(WikiGenerator.ExtractFinalMarkdownDocument(""));
    }

    [Fact]
    public void FindAffectedCatalogItems_MatchesNormalizedSourceFiles()
    {
        var catalogDocs = new List<(string Path, string Title, string? SourceFilesJson)>
        {
            ("step-1", "Step 1", JsonSerializer.Serialize(new[] { "dags/etl.py", "sql/01_load.sql" })),
            ("step-2", "Step 2", JsonSerializer.Serialize(new[] { "sql/02_sales.sql" })),
            ("overview", "Overview", JsonSerializer.Serialize(new[] { "README.md" }))
        };

        var affected = WikiGenerator.FindAffectedCatalogItems(
            catalogDocs,
            ["./sql\\01_load.sql", "tests/test_etl.py"]);

        Assert.Single(affected);
        Assert.Equal("step-1", affected[0].Path);
    }

    [Fact]
    public async Task RepositoryProcessingSignal_WakesImmediatelyOnNotify()
    {
        var signal = new RepositoryProcessingSignal();

        var waitTask = signal.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        signal.Notify();
        signal.Notify(); // Coalesces without throwing SemaphoreFullException

        var woken = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(woken);
    }

    [Fact]
    public async Task SqliteWalPragmaInterceptor_EnablesWalAndBusyTimeoutOnFileDatabase()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"WalTest_{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<SqliteDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .AddInterceptors(SqliteWalPragmaInterceptor.Instance)
                .Options;

            await using var context = new SqliteDbContext(options);
            await context.Database.OpenConnectionAsync();

            var conn = context.Database.GetDbConnection();
            await using var journalCmd = conn.CreateCommand();
            journalCmd.CommandText = "PRAGMA journal_mode;";
            var journalMode = (await journalCmd.ExecuteScalarAsync())?.ToString();

            await using var busyCmd = conn.CreateCommand();
            busyCmd.CommandText = "PRAGMA busy_timeout;";
            var busyTimeout = Convert.ToInt64(await busyCmd.ExecuteScalarAsync());

            Assert.Equal("wal", journalMode, ignoreCase: true);
            Assert.Equal(15000, busyTimeout);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = dbPath + suffix;
                if (File.Exists(file))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
    }

    [Fact]
    public async Task GitTool_WorkspaceIndex_CachesAndRefreshesOnInvalidation()
    {
        var tool1 = new GitTool(_repoDir);
        var initialFiles = await tool1.ListFilesAsync();
        Assert.Equal(3, initialFiles.Length);

        // Add a new file and invalidate the cache
        CreateFile("src/new_module.py", "def run(): pass");
        GitTool.InvalidateWorkspaceIndex(_repoDir);

        var tool2 = new GitTool(_repoDir);
        var updatedFiles = await tool2.ListFilesAsync();
        Assert.Equal(4, updatedFiles.Length);
        Assert.Contains("src/new_module.py", updatedFiles);
    }

    [Fact]
    public void AgentFactory_UsesProvidedHttpClientFactory()
    {
        var requestedNames = new List<string>();
        using var sharedClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var factory = new TrackingHttpClientFactory(sharedClient, requestedNames);

        var client = AgentFactory.CreateChatClientInternal(
            "google/gemma-4-e4b",
            new AiRequestOptions
            {
                RequestType = AiRequestType.LMStudio,
                Endpoint = "http://127.0.0.1:1234",
                ApiKey = ""
            },
            httpClientFactory: factory);

        Assert.NotNull(client);
        Assert.Single(requestedNames);
        Assert.Equal(AgentFactory.AiHttpClientName, requestedNames[0]);
    }

    private sealed class TrackingHttpClientFactory(HttpClient client, List<string> requestedNames) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            requestedNames.Add(name);
            return client;
        }
    }
}
