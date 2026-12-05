using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenDeepWiki.Agents;
using OpenDeepWiki.Agents.Tools;
using Xunit;

namespace OpenDeepWiki.Tests.Agents;

public class ToolArgumentNormalizerTests : IDisposable
{
    private readonly string _repoDir;
    private readonly GitTool _gitTool;
    private readonly AIFunction _listFilesFunc;
    private readonly AIFunction _grepFunc;

    public ToolArgumentNormalizerTests()
    {
        _repoDir = Path.Combine(Path.GetTempPath(), $"ToolArgNormTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoDir);

        CreateFile("sql/01_customer_master_ingest.sql", "SELECT * FROM customer_master_staging; -- step1 ingest");
        CreateFile("sql/02_sales.sql.j2", "SELECT * FROM sales_raw;");
        CreateFile("dags/customer_dag.py", "# customer master ingest step1\ndag_id = 'customer_dag'");
        CreateFile("config/pipeline.yaml", "pipeline: customer_ingest\nstep: 1");
        CreateFile("src/loader.py", "def load_customer(): pass");
        CreateFile("README.md", "# Pipeline Repo");

        _gitTool = new GitTool(_repoDir);
        var tools = _gitTool.GetTools().OfType<AIFunction>().ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        _listFilesFunc = tools["ListFiles"];
        _grepFunc = tools["Grep"];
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

    private static JsonElement ParseJson(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static readonly JsonSerializerOptions CaseInsensitiveJson = new() { PropertyNameCaseInsensitive = true };

    private static T DeserializeResult<T>(object? result)
    {
        if (result is T typed) return typed;
        var je = Assert.IsType<JsonElement>(result);
        return JsonSerializer.Deserialize<T>(je.GetRawText(), CaseInsensitiveJson)!;
    }

    [Fact]
    public async Task ListFiles_ArrayGlobWithSingleQuotes_SucceedsAndMatchesAllPatterns()
    {
        var args = new Dictionary<string, object?>
        {
            ["glob"] = ParseJson("""["'**/*.sql*'", "'dags/**/*.py'", "'config/**/*.yaml'", "'src/**/*.py'"]""")
        };

        var normalized = ToolArgumentNormalizer.Normalize(_listFilesFunc, args);
        var result = await _listFilesFunc.InvokeAsync(new AIFunctionArguments(normalized));

        var files = DeserializeResult<string[]>(result);
        Assert.Contains("sql/01_customer_master_ingest.sql", files);
        Assert.Contains("sql/02_sales.sql.j2", files);
        Assert.Contains("dags/customer_dag.py", files);
        Assert.Contains("config/pipeline.yaml", files);
        Assert.Contains("src/loader.py", files);
        Assert.DoesNotContain("README.md", files);
    }

    [Fact]
    public async Task ListFiles_ArrayGlob_SucceedsAndMatchesAllPatterns()
    {
        var args = new Dictionary<string, object?>
        {
            ["glob"] = ParseJson("""["**/*.sql", "**/*.py", "**/*.yaml"]""")
        };

        var normalized = ToolArgumentNormalizer.Normalize(_listFilesFunc, args);
        var result = await _listFilesFunc.InvokeAsync(new AIFunctionArguments(normalized));

        var files = DeserializeResult<string[]>(result);
        Assert.Contains("sql/01_customer_master_ingest.sql", files);
        Assert.Contains("dags/customer_dag.py", files);
        Assert.Contains("config/pipeline.yaml", files);
        Assert.Contains("src/loader.py", files);
        Assert.DoesNotContain("README.md", files);
    }

    [Fact]
    public async Task ListFiles_SingleElementArrayGlob_Succeeds()
    {
        var args = new Dictionary<string, object?>
        {
            ["glob"] = ParseJson("""["**/*"]""")
        };

        var normalized = ToolArgumentNormalizer.Normalize(_listFilesFunc, args);
        var result = await _listFilesFunc.InvokeAsync(new AIFunctionArguments(normalized));

        var files = DeserializeResult<string[]>(result);
        Assert.Equal(6, files.Length);
    }

    [Fact]
    public async Task ListFiles_EmptyArrayGlob_ReturnsAllFiles()
    {
        var args = new Dictionary<string, object?>
        {
            ["glob"] = ParseJson("[]")
        };

        var normalized = ToolArgumentNormalizer.Normalize(_listFilesFunc, args);
        var result = await _listFilesFunc.InvokeAsync(new AIFunctionArguments(normalized));

        var files = DeserializeResult<string[]>(result);
        Assert.Equal(6, files.Length);
    }

    [Fact]
    public async Task Grep_ArrayGlobAndStringifiedPrimitives_Succeeds()
    {
        var args = new Dictionary<string, object?>
        {
            ["pattern"] = ParseJson("\"customer|master|ingest|staging\""),
            ["glob"] = ParseJson("""["**/*.sql", "**/*.py"]"""),
            ["caseSensitive"] = ParseJson("\"false\""),
            ["contextLines"] = ParseJson("\"1\""),
            ["maxResults"] = ParseJson("\"20\"")
        };

        var normalized = ToolArgumentNormalizer.Normalize(_grepFunc, args);
        var result = await _grepFunc.InvokeAsync(new AIFunctionArguments(normalized));

        var matches = DeserializeResult<GrepResult[]>(result);
        Assert.NotEmpty(matches);
        Assert.All(matches, m => Assert.NotEqual("ERROR", m.FilePath));
        Assert.Contains(matches, m => m.FilePath == "sql/01_customer_master_ingest.sql");
        Assert.Contains(matches, m => m.FilePath == "dags/customer_dag.py");
        Assert.DoesNotContain(matches, m => m.FilePath == "config/pipeline.yaml");
    }

    [Fact]
    public async Task ListFiles_BraceExpansionGlob_MatchesAllExtensions()
    {
        var files = await _gitTool.ListFilesAsync("**/*.{sql,py,yaml}");

        Assert.Contains("sql/01_customer_master_ingest.sql", files);
        Assert.Contains("dags/customer_dag.py", files);
        Assert.Contains("config/pipeline.yaml", files);
        Assert.Contains("src/loader.py", files);
        Assert.DoesNotContain("README.md", files);
    }

    [Fact]
    public async Task ListFiles_JsonArrayEncodedAsString_MatchesAllPatterns()
    {
        var files = await _gitTool.ListFilesAsync("""["**/*.sql", "**/*.yaml"]""");

        Assert.Contains("sql/01_customer_master_ingest.sql", files);
        Assert.Contains("config/pipeline.yaml", files);
        Assert.DoesNotContain("src/loader.py", files);
    }

    [Fact]
    public async Task ListFiles_CaseInsensitiveArgKey_IsNormalizedToSchemaKey()
    {
        var args = new Dictionary<string, object?>
        {
            ["GLOB"] = ParseJson("""["**/*.yaml"]"""),
            ["MAXRESULTS"] = ParseJson("\"5\"")
        };

        var normalized = ToolArgumentNormalizer.Normalize(_listFilesFunc, args);
        var result = await _listFilesFunc.InvokeAsync(new AIFunctionArguments(normalized));

        var files = DeserializeResult<string[]>(result);
        Assert.Single(files);
        Assert.Equal("config/pipeline.yaml", files[0]);
    }

    [Fact]
    public void Normalize_ValidArguments_ReturnsSameDictionaryWithoutAllocation()
    {
        var args = new Dictionary<string, object?>
        {
            ["glob"] = ParseJson("\"**/*.sql\""),
            ["maxResults"] = ParseJson("50")
        };

        var normalized = ToolArgumentNormalizer.Normalize(_listFilesFunc, args);

        Assert.Same(args, normalized);
    }

    [Fact]
    public async Task AgentRunner_CoercesLmStudioArrayToolArgumentsEndToEnd()
    {
        var fakeClient = new FakeToolCallingChatClient(
            new FunctionCallContent(
                callId: "call_1",
                name: "ListFiles",
                arguments: new Dictionary<string, object?>
                {
                    ["glob"] = ParseJson("""["**/*.sql", "**/*.yaml"]""")
                }),
            new FunctionCallContent(
                callId: "call_2",
                name: "Grep",
                arguments: new Dictionary<string, object?>
                {
                    ["pattern"] = ParseJson("\"customer|ingest\""),
                    ["glob"] = ParseJson("""["**/*.sql", "**/*.py"]""")
                }));

        var completedEvents = new List<ToolCompletedEvent>();
        var runOptions = new AgentRunOptions
        {
            ChatOptions = new ChatOptions
            {
                Tools = _gitTool.GetTools()
            },
            OnToolCompletedAsync = (evt, _) =>
            {
                completedEvents.Add(evt);
                return Task.CompletedTask;
            }
        };

        var messages = new List<ChatMessage> { new(ChatRole.User, "Inspect pipeline files") };
        await foreach (var _ in AgentRunner.RunStreamingAsync(fakeClient, messages, runOptions))
        {
        }

        Assert.Equal(2, completedEvents.Count);
        Assert.All(completedEvents, e =>
        {
            Assert.False(e.IsError, $"Tool {e.ToolName} failed unexpectedly: {e.Result}");
            Assert.Null(e.Exception);
        });
        Assert.Contains("sql/01_customer_master_ingest.sql", completedEvents[0].Result);
        Assert.Contains("config/pipeline.yaml", completedEvents[0].Result);
        Assert.Contains("sql/01_customer_master_ingest.sql", completedEvents[1].Result);
    }

    private sealed class FakeToolCallingChatClient(params FunctionCallContent[] firstTurnCalls) : IChatClient
    {
        private int _turn;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (_turn++ == 0)
            {
                foreach (var call in firstTurnCalls)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [call]);
                }
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.");
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
