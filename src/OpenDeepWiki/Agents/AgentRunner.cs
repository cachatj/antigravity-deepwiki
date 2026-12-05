using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace OpenDeepWiki.Agents;

/// <summary>
/// Event payload delivered immediately before an agent invokes a tool.
/// </summary>
public sealed record ToolInvocationEvent(
    string ToolName,
    IDictionary<string, object?>? Arguments,
    int RoundTrip,
    int CallIndex);

/// <summary>
/// Event payload delivered immediately after an agent tool invocation completes.
/// </summary>
public sealed record ToolCompletedEvent(
    string ToolName,
    IDictionary<string, object?>? Arguments,
    string Result,
    bool IsError,
    Exception? Exception,
    TimeSpan Duration,
    int RoundTrip,
    int CallIndex);

/// <summary>
/// Options for configuring an agent run.
/// Replaces ChatClientAgentOptions from Microsoft.Agents.AI.
/// </summary>
public class AgentRunOptions
{
    /// <summary>Chat options including tools, max tokens, and tool mode.</summary>
    public ChatOptions? ChatOptions { get; set; }

    /// <summary>Maximum number of tool-calling round-trips before stopping.</summary>
    public int MaxRoundTrips { get; set; } = 20;

    /// <summary>
    /// When the round-trip budget is exhausted while the model is still requesting tools, one extra
    /// turn is run with this reminder appended so the model can finish (e.g. call its write tool)
    /// instead of being cut off silently. Null disables the wrap-up turn.
    /// </summary>
    public string? BudgetExhaustedReminder { get; set; } =
        "TOOL BUDGET EXHAUSTED: you have used all available tool round-trips for research. " +
        "Do NOT call any more read/list/search tools. Complete the task NOW using the information you already have. " +
        "If the task requires saving output through a write tool (e.g. WriteDoc, WriteCatalog), call it now with your full final output; " +
        "otherwise reply with your final answer.";

    /// <summary>
    /// Optional callback invoked right before each tool call executes, with full parsed arguments.
    /// </summary>
    public Func<ToolInvocationEvent, CancellationToken, Task>? OnToolInvokingAsync { get; set; }

    /// <summary>
    /// Optional callback invoked right after each tool call completes, with result, error status, and duration.
    /// </summary>
    public Func<ToolCompletedEvent, CancellationToken, Task>? OnToolCompletedAsync { get; set; }

    /// <summary>
    /// Optional callback invoked when the agent reaches <see cref="MaxRoundTrips"/>.
    /// Parameters: (maxRoundTrips, isWrapUpTurn, cancellationToken).
    /// </summary>
    public Func<int, bool, CancellationToken, Task>? OnBudgetExhaustedAsync { get; set; }
}

/// <summary>
/// Lightweight agent runner that replaces ChatClientAgent from Microsoft.Agents.AI.
/// Implements the tool-calling loop directly over any IChatClient, using only
/// Microsoft.Extensions.AI types — no Microsoft.Agents dependency.
/// </summary>
public static class AgentRunner
{
    private static readonly Serilog.ILogger Logger =
        Serilog.Log.ForContext("SourceContext", typeof(AgentRunner).FullName!);

    /// <summary>
    /// Runs a streaming agent loop: sends messages to the model, detects
    /// FunctionCallContent in the response, invokes the matching AIFunction,
    /// appends FunctionResultContent, and re-calls the model — repeating
    /// until the model produces a final text response or the round-trip limit is reached.
    /// </summary>
    public static async IAsyncEnumerable<ChatResponseUpdate> RunStreamingAsync(
        IChatClient chatClient,
        IList<ChatMessage> messages,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var chatOptions = options?.ChatOptions ?? new ChatOptions();
        var maxRoundTrips = options?.MaxRoundTrips ?? 20;

        // Build a name→function lookup from the tools in ChatOptions
        var toolMap = new Dictionary<string, AIFunction>(StringComparer.OrdinalIgnoreCase);
        if (chatOptions.Tools != null)
        {
            foreach (var tool in chatOptions.Tools.OfType<AIFunction>())
            {
                toolMap[tool.Name] = tool;
            }
        }

        var wrapUpTurnUsed = false;
        var totalToolCalls = 0;
        for (var round = 0; round <= maxRoundTrips; round++)
        {
            if (round == maxRoundTrips)
            {
                // Budget exhausted while the model still wanted tools. Give it one last turn to finish.
                var reminder = options?.BudgetExhaustedReminder;
                if (reminder is null || wrapUpTurnUsed)
                {
                    Logger.Warning("Stopping agent run: reached the maximum of {MaxRoundTrips} tool round-trips.", maxRoundTrips);
                    await InvokeCallbackSafelyAsync(
                        options?.OnBudgetExhaustedAsync,
                        cb => cb(maxRoundTrips, false, cancellationToken));
                    yield break;
                }

                Logger.Information("Reached {MaxRoundTrips} tool round-trips; running one wrap-up turn.", maxRoundTrips);
                await InvokeCallbackSafelyAsync(
                    options?.OnBudgetExhaustedAsync,
                    cb => cb(maxRoundTrips, true, cancellationToken));
                messages.Add(new ChatMessage(ChatRole.User, reminder));
                wrapUpTurnUsed = true;
            }

            var pendingCalls = new List<FunctionCallContent>();
            var textParts = new List<string>();

            await foreach (var update in chatClient.GetStreamingResponseAsync(messages, chatOptions, cancellationToken))
            {
                // Yield text chunks immediately for streaming
                if (!string.IsNullOrEmpty(update.Text))
                {
                    textParts.Add(update.Text);
                }

                // Collect function call requests
                foreach (var content in update.Contents)
                {
                    if (content is FunctionCallContent fc)
                    {
                        pendingCalls.Add(fc);
                    }
                }

                // Always yield the update to the caller for real-time processing
                yield return update;
            }

            // If no function calls were requested, we're done
            if (pendingCalls.Count == 0)
            {
                yield break;
            }

            // Build the assistant message containing the function calls
            var assistantMessage = new ChatMessage
            {
                Role = ChatRole.Assistant
            };
            if (textParts.Count > 0)
            {
                assistantMessage.Contents.Add(new TextContent(string.Concat(textParts)));
            }
            foreach (var fc in pendingCalls)
            {
                assistantMessage.Contents.Add(fc);
            }
            messages.Add(assistantMessage);

            // Invoke each function and collect results
            var toolResultMessage = new ChatMessage { Role = ChatRole.Tool };
            foreach (var fc in pendingCalls)
            {
                totalToolCalls++;
                var callIndex = totalToolCalls;
                var roundTrip = round + 1;

                await InvokeCallbackSafelyAsync(
                    options?.OnToolInvokingAsync,
                    cb => cb(new ToolInvocationEvent(fc.Name, fc.Arguments, roundTrip, callIndex), cancellationToken));

                var toolStopwatch = Stopwatch.StartNew();
                object? result;
                Exception? caughtException = null;
                try
                {
                    if (toolMap.TryGetValue(fc.Name, out var func))
                    {
                        var normalizedArgs = ToolArgumentNormalizer.Normalize(func, fc.Arguments);
                        result = await func.InvokeAsync(
                            normalizedArgs != null ? new AIFunctionArguments(normalizedArgs) : null,
                            cancellationToken);
                    }
                    else
                    {
                        result = $"Error: Unknown function '{fc.Name}'";
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    caughtException = ex;
                    result = $"Error: {ex.Message}";
                }
                finally
                {
                    toolStopwatch.Stop();
                }

                // Serialize complex results to JSON string for the model
                var resultStr = result switch
                {
                    null => "null",
                    string s => s,
                    JsonElement { ValueKind: JsonValueKind.String } je => je.GetString() ?? string.Empty,
                    _ => JsonSerializer.Serialize(result)
                };

                var isError = caughtException != null ||
                              resultStr.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase);

                if (isError)
                {
                    Logger.Warning("Tool {ToolName} returned an error: {ErrorPreview}", fc.Name, resultStr.Length > 300 ? resultStr[..300] : resultStr);
                }

                await InvokeCallbackSafelyAsync(
                    options?.OnToolCompletedAsync,
                    cb => cb(new ToolCompletedEvent(
                        fc.Name,
                        fc.Arguments,
                        resultStr,
                        isError,
                        caughtException,
                        toolStopwatch.Elapsed,
                        roundTrip,
                        callIndex), cancellationToken));

                toolResultMessage.Contents.Add(new FunctionResultContent(fc.CallId, resultStr));
            }
            messages.Add(toolResultMessage);

            // Continue the loop — re-send to model with updated conversation
        }
    }

    private static async Task InvokeCallbackSafelyAsync<TCallback>(
        TCallback? callback,
        Func<TCallback, Task> invoker)
        where TCallback : Delegate
    {
        if (callback == null)
        {
            return;
        }

        try
        {
            await invoker(callback);
        }
        catch
        {
            // Observability callbacks must never interrupt tool execution or agent runs
        }
    }
}
