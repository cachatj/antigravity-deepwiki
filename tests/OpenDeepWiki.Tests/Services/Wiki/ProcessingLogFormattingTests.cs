using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using OpenDeepWiki.Agents;
using OpenDeepWiki.Services.Wiki;
using Xunit;

namespace OpenDeepWiki.Tests.Services.Wiki;

public class ProcessingLogFormattingTests
{
    [Fact]
    public void FormatToolCall_ReadFile_IncludesPathAndLineRange_WithClrAndJsonElementArgs()
    {
        var clrArgs = new Dictionary<string, object?>
        {
            ["relativePath"] = "src/OpenDeepWiki/Program.cs",
            ["offset"] = 101,
            ["limit"] = 200
        };

        var msg = ProcessingLogFormatter.FormatToolCall("ReadFile", clrArgs, contextLabel: "startup-flow");

        Assert.Equal("[startup-flow] ReadFile: src/OpenDeepWiki/Program.cs (lines 101-300)", msg);

        using var jsonDoc = JsonDocument.Parse("""{"relativePath":"src/App.cs","offset":1,"limit":50}""");
        var jsonArgs = new Dictionary<string, object?>
        {
            ["relativePath"] = jsonDoc.RootElement.GetProperty("relativePath"),
            ["offset"] = jsonDoc.RootElement.GetProperty("offset"),
            ["limit"] = jsonDoc.RootElement.GetProperty("limit")
        };

        var jsonMsg = ProcessingLogFormatter.FormatToolCall("ReadFile", jsonArgs, contextLabel: "app-overview");
        Assert.Equal("[app-overview] ReadFile: src/App.cs (lines 1-50)", jsonMsg);
    }

    [Fact]
    public void FormatToolCall_ListFilesAndGrep_IncludesGlobPatternAndFlags()
    {
        var listMsg = ProcessingLogFormatter.FormatToolCall(
            "ListFiles",
            new Dictionary<string, object?> { ["glob"] = "src/**/*.cs", ["maxResults"] = 100 },
            contextLabel: "catalog");

        Assert.Equal("[catalog] ListFiles: glob=\"src/**/*.cs\" (max 100)", listMsg);

        var grepMsg = ProcessingLogFormatter.FormatToolCall(
            "Grep",
            new Dictionary<string, object?>
            {
                ["pattern"] = "ProcessingStep\\.",
                ["glob"] = "*.cs",
                ["caseSensitive"] = true
            },
            contextLabel: "logging-pipeline");

        Assert.Equal("[logging-pipeline] Grep: \"ProcessingStep\\.\" in \"*.cs\" (case-sensitive)", grepMsg);
    }

    [Fact]
    public void FormatToolCall_ReadDocWithoutArgs_UsesDocumentPathContext()
    {
        var msg = ProcessingLogFormatter.FormatToolCall(
            "ReadDoc",
            arguments: null,
            contextLabel: "2-architecture/2.1-overview",
            documentPath: "2-architecture/2.1-overview");

        Assert.Equal("[2-architecture/2.1-overview] ReadDoc: 2-architecture/2.1-overview", msg);
    }

    [Fact]
    public void FormatToolCall_WriteDocAndEditDoc_NeverLogRawDocumentContent()
    {
        const string secretBody = "# Super Confidential Markdown\nBody text that must never appear in logs\nLine 3";
        var writeMsg = ProcessingLogFormatter.FormatToolCall(
            "WriteDoc",
            new Dictionary<string, object?> { ["content"] = secretBody },
            contextLabel: "architecture",
            documentPath: "architecture");

        Assert.Contains("[architecture] WriteDoc: architecture", writeMsg);
        Assert.Contains("3 lines", writeMsg);
        Assert.DoesNotContain("Super Confidential", writeMsg);
        Assert.DoesNotContain("\n", writeMsg);

        var editMsg = ProcessingLogFormatter.FormatToolCall(
            "EditDoc",
            new Dictionary<string, object?>
            {
                ["oldContent"] = "Old section body that should stay hidden",
                ["newContent"] = "Replacement body that should also stay hidden"
            },
            contextLabel: "architecture",
            documentPath: "architecture");

        Assert.Contains("[architecture] EditDoc: architecture", editMsg);
        Assert.Contains("replacing 40 chars with 45 chars", editMsg);
        Assert.DoesNotContain("Old section body", editMsg);
        Assert.DoesNotContain("Replacement body", editMsg);
    }

    [Fact]
    public void FormatToolCall_WriteCatalogAndMindMap_SummarizeStructureWithoutDumpingPayload()
    {
        var catalogJson = """
        {
          "items": [
            {
              "title": "Overview",
              "path": "1-overview",
              "order": 1,
              "children": []
            },
            {
              "title": "Architecture",
              "path": "2-arch",
              "order": 2,
              "children": [
                { "title": "API", "path": "2-arch/api", "order": 1, "children": [] },
                { "title": "Storage", "path": "2-arch/storage", "order": 2, "children": [] }
              ]
            }
          ]
        }
        """;

        var catalogMsg = ProcessingLogFormatter.FormatToolCall(
            "WriteCatalog",
            new Dictionary<string, object?> { ["catalogJson"] = catalogJson },
            contextLabel: "catalog");

        Assert.Contains("[catalog] WriteCatalog: saving catalog (3 pages, 4 nodes,", catalogMsg);
        Assert.DoesNotContain("2-arch/storage", catalogMsg);

        var mindMapContent = "# Root\n## Backend:src/Api\n### Workers:src/Api/Workers\n## Frontend:web";
        var mindMapMsg = ProcessingLogFormatter.FormatToolCall(
            "WriteMindMapAsync",
            new Dictionary<string, object?> { ["content"] = mindMapContent },
            contextLabel: "mindmap");

        Assert.Contains("[mindmap] WriteMindMapAsync: saving architecture mind map (4 nodes,", mindMapMsg);
        Assert.DoesNotContain("src/Api/Workers", mindMapMsg);
    }

    [Fact]
    public void FormatToolCall_CustomTool_RedactsSecretsAndSummarizesBodyAndTruncatesLongValues()
    {
        var veryLongQuery = new string('x', 300);
        var msg = ProcessingLogFormatter.FormatToolCall(
            "CustomSkillTool",
            new Dictionary<string, object?>
            {
                ["apiKey"] = "sk-proj-1234567890abcdef123456",
                ["auth_password"] = "hunter2",
                ["content"] = "very large body payload",
                ["query"] = veryLongQuery + "\nwith newline"
            },
            contextLabel: "doc-1");

        Assert.Contains("apiKey=[REDACTED]", msg);
        Assert.Contains("auth_password=[REDACTED]", msg);
        Assert.Contains("content=<23 chars>", msg);
        Assert.Contains("...\"", msg);
        Assert.DoesNotContain("sk-proj-", msg);
        Assert.DoesNotContain("hunter2", msg);
        Assert.DoesNotContain("very large body payload", msg);
        Assert.DoesNotContain("\n", msg);
        Assert.True(msg.Length <= ProcessingLogFormatter.DefaultMaxMessageLength);

        var longMsg = ProcessingLogFormatter.FormatToolCall(
            "CustomSkillTool",
            new Dictionary<string, object?>
            {
                ["arg1"] = new string('a', 120),
                ["arg2"] = new string('b', 120),
                ["arg3"] = new string('c', 120),
                ["arg4"] = new string('d', 120)
            },
            contextLabel: "very-long-doc-slug");
        Assert.Equal(ProcessingLogFormatter.DefaultMaxMessageLength, longMsg.Length);
        Assert.EndsWith("...", longMsg);
    }

    [Fact]
    public void SanitizeAndRedact_RemovesCredentialsTokensAndNewlines_WhilePreservingBenignText()
    {
        var raw = "Clone failed for https://alice:ghp_1234567890abcdef1234567890@github.com/org/repo.git\n" +
                  "Header: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature123456\r\n" +
                  "api_key=AIzaSyA123456789012345678901234567890";

        var sanitized = ProcessingLogFormatter.SanitizeSingleLine(raw, 400);

        Assert.DoesNotContain("alice", sanitized);
        Assert.DoesNotContain("ghp_", sanitized);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", sanitized);
        Assert.DoesNotContain("AIzaSy", sanitized);
        Assert.DoesNotContain("\n", sanitized);
        Assert.DoesNotContain("\r", sanitized);
        Assert.Contains("https://***@github.com/org/repo.git", sanitized);
        Assert.Contains("Bearer [REDACTED]", sanitized);
        Assert.Contains("api_key=[REDACTED]", sanitized);

        // Local paths and normal token metrics stay intact
        Assert.Equal("/workspace/my-repo", ProcessingLogFormatter.RedactUrl("/workspace/my-repo"));
        Assert.Equal("TotalTokens: 1500, InputTokens: 900", ProcessingLogFormatter.SanitizeSingleLine("TotalTokens: 1500, InputTokens: 900"));
    }

    [Fact]
    public void TryExtractToolError_DetectsPlainGrepAndJsonErrors()
    {
        Assert.True(ProcessingLogFormatter.TryExtractToolError(
            "ReadFile",
            "ERROR: File not found at path 'src/Missing.cs'",
            out var plainErr));
        Assert.Contains("File not found at path 'src/Missing.cs'", plainErr);

        var grepJson = """[{"FilePath":"ERROR","LineNumber":0,"LineContent":"Invalid regex pattern: unterminated group"}]""";
        Assert.True(ProcessingLogFormatter.TryExtractToolError("Grep", grepJson, out var grepErr));
        Assert.Contains("Invalid regex pattern", grepErr);

        var jsonErrPayload = """{"error":true,"message":"Document not found"}""";
        Assert.True(ProcessingLogFormatter.TryExtractToolError("ReadDoc", jsonErrPayload, out var jsonErr));
        Assert.Equal("Document not found", jsonErr);

        Assert.False(ProcessingLogFormatter.TryExtractToolError("WriteDoc", "SUCCESS: Document created.", out _));
    }

    [Fact]
    public void FormatExceptionSummary_UnwrapsWrappersIncludesHttp429AndRedactsSecrets()
    {
        var inner = new HttpRequestException(
            "Rate limit exceeded for api_key=sk-ant-abcdef1234567890abcdef1234\nPlease retry in 30s",
            inner: null,
            statusCode: HttpStatusCode.TooManyRequests);
        var wrapped = new InvalidOperationException("AI agent execution failed after 5 attempts for operation 'Doc'", inner);

        var summary = ProcessingLogFormatter.FormatExceptionSummary(wrapped);

        Assert.StartsWith("HttpRequestException (HTTP 429 TooManyRequests):", summary);
        Assert.Contains("api_key=[REDACTED]", summary);
        Assert.DoesNotContain("sk-ant-", summary);
        Assert.DoesNotContain("\n", summary);
    }

    [Fact]
    public void ProgressLogMessages_MatchProcessingLogServiceRegexContracts()
    {
        var foundMsg = "Found 12 documents to generate (parallelism: 5, maxRetries: 2, timeout: 60m)";
        var startMsg = "Starting document generation (3/12): Architecture Overview [architecture-overview]";
        var completedMsg = "Document completed (3/12): Architecture Overview [architecture-overview] in 14.2s (8.4 KB (8600 chars), 6 source files)";
        var doneMsg = "Document generation completed: 11 succeeded, 1 failed, 0 skipped out of 12 in 2m 15s";

        var foundMatch = Regex.Match(foundMsg, @"Found\s*(\d+)\s*documents");
        Assert.True(foundMatch.Success);
        Assert.Equal("12", foundMatch.Groups[1].Value);

        var startMatch = Regex.Match(startMsg, @"(Starting document generation|Generating document)\s*\((\d+)/(\d+)\)");
        Assert.True(startMatch.Success);
        Assert.Equal("3", startMatch.Groups[2].Value);
        Assert.Equal("12", startMatch.Groups[3].Value);

        var completedMatch = Regex.Match(completedMsg, @"Document completed\s*\((\d+)/(\d+)\)");
        Assert.True(completedMatch.Success);
        Assert.Equal("3", completedMatch.Groups[1].Value);
        Assert.Equal("12", completedMatch.Groups[2].Value);

        Assert.Contains("Document generation completed", doneMsg);
    }

    [Fact]
    public async Task AgentRunner_InvokesToolAndBudgetCallbacksWithParsedArgumentsAndErrors()
    {
        var invokingLogs = new List<string>();
        var errorLogs = new List<string>();
        var budgetEvents = new List<(int Max, bool WrapUp)>();

        var readTool = AIFunctionFactory.Create(
            (string relativePath, int offset) =>
                relativePath == "src/Missing.cs"
                    ? "ERROR: File not found at path 'src/Missing.cs'"
                    : $"1: content of {relativePath} at {offset}",
            new AIFunctionFactoryOptions { Name = "ReadFile" });

        var fakeClient = new FakeToolCallingChatClient(
            new[]
            {
                new FunctionCallContent("call-1", "ReadFile", new Dictionary<string, object?>
                {
                    ["relativePath"] = "src/Program.cs",
                    ["offset"] = 10
                }),
                new FunctionCallContent("call-2", "ReadFile", new Dictionary<string, object?>
                {
                    ["relativePath"] = "src/Missing.cs",
                    ["offset"] = 1
                })
            });

        var options = new AgentRunOptions
        {
            MaxRoundTrips = 1,
            ChatOptions = new ChatOptions { Tools = [readTool] },
            OnToolInvokingAsync = (evt, _) =>
            {
                invokingLogs.Add(ProcessingLogFormatter.FormatToolCall(evt.ToolName, evt.Arguments, "overview", "overview"));
                return Task.CompletedTask;
            },
            OnToolCompletedAsync = (evt, _) =>
            {
                if (ProcessingLogFormatter.TryExtractToolError(evt.ToolName, evt.Result, out var err))
                {
                    errorLogs.Add(ProcessingLogFormatter.FormatToolError(evt.ToolName, evt.Arguments, err, "overview", "overview"));
                }
                // Intentionally throw on non-error to verify callback exceptions don't crash the runner
                else
                {
                    throw new InvalidOperationException("Simulated callback failure");
                }

                return Task.CompletedTask;
            },
            OnBudgetExhaustedAsync = (max, wrapUp, _) =>
            {
                budgetEvents.Add((max, wrapUp));
                return Task.CompletedTask;
            }
        };

        var messages = new List<ChatMessage> { new(ChatRole.User, "Generate overview") };
        await foreach (var _ in AgentRunner.RunStreamingAsync(fakeClient, messages, options))
        {
        }

        Assert.Equal(2, invokingLogs.Count);
        Assert.Equal("[overview] ReadFile: src/Program.cs (lines 10-2009)", invokingLogs[0]);
        Assert.Equal("[overview] ReadFile: src/Missing.cs", invokingLogs[1]);

        Assert.Single(errorLogs);
        Assert.Contains("[Error] [overview] ReadFile failed (src/Missing.cs):", errorLogs[0]);
        Assert.Contains("File not found", errorLogs[0]);

        Assert.Single(budgetEvents);
        Assert.Equal((1, true), budgetEvents[0]);
    }

    private sealed class FakeToolCallingChatClient : IChatClient
    {
        private readonly FunctionCallContent[] _firstRoundCalls;
        private int _callCount;

        public FakeToolCallingChatClient(FunctionCallContent[] firstRoundCalls)
        {
            _firstRoundCalls = firstRoundCalls;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotImplementedException();
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _callCount++;
            if (_callCount == 1)
            {
                foreach (var call in _firstRoundCalls)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [call]);
                }
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.");
            }

            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
