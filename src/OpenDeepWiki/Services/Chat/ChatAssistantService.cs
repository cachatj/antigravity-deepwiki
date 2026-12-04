using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using LibGit2Sharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using OpenDeepWiki.Agents;
using OpenDeepWiki.Agents.Tools;
using OpenDeepWiki.Chat.Exceptions;
using OpenDeepWiki.EFCore;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Services.Repositories;
using OpenDeepWiki.Services.Wiki;
using GitRepository = LibGit2Sharp.Repository;

namespace OpenDeepWiki.Services.Chat;

/// <summary>
/// DTO for chat assistant configuration.
/// </summary>
public class ChatAssistantConfigDto
{
    public bool IsEnabled { get; set; }
    public List<string> EnabledModelIds { get; set; } = new();
    public List<string> EnabledMcpIds { get; set; } = new();
    public List<string> EnabledSkillIds { get; set; } = new();
    public string? DefaultModelId { get; set; }
    public bool EnableImageUpload { get; set; }
}

/// <summary>
/// DTO for model configuration.
/// </summary>
public class ModelConfigDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsDefault { get; set; }
    public bool IsEnabled { get; set; } = true; // All returned models are enabled
}

/// <summary>
/// DTO for chat message.
/// </summary>
public class ChatMessageDto
{
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public List<string>? Images { get; set; }
    public List<ToolCallDto>? ToolCalls { get; set; }
    public ToolResultDto? ToolResult { get; set; }
    /// <summary>
    /// Referenced selected text
    /// </summary>
    public QuotedTextDto? QuotedText { get; set; }
}

/// <summary>
/// DTO for quoted/selected text.
/// </summary>
public class QuotedTextDto
{
    /// <summary>
    /// Title of the referenced source (e.g. document title)
    /// </summary>
    public string? Title { get; set; }
    /// <summary>
    /// Selected text content
    /// </summary>
    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// DTO for tool call.
/// </summary>
public class ToolCallDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public Dictionary<string, object>? Arguments { get; set; }
}

/// <summary>
/// DTO for tool result.
/// </summary>
public class ToolResultDto
{
    public string ToolCallId { get; set; } = string.Empty;
    public string Result { get; set; } = string.Empty;
    public bool IsError { get; set; }
}

/// <summary>
/// DTO for document context.
/// </summary>
public class DocContextDto
{
    public string Owner { get; set; } = string.Empty;
    public string Repo { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public string CurrentDocPath { get; set; } = string.Empty;
    public List<CatalogItemDto> CatalogMenu { get; set; } = new();
    /// <summary>
    /// User's preferred language for AI responses (e.g., "zh-CN", "en")
    /// </summary>
    public string UserLanguage { get; set; } = "en";
}

/// <summary>
/// DTO for catalog item.
/// </summary>
public class CatalogItemDto
{
    public string Title { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public List<CatalogItemDto>? Children { get; set; }
}

/// <summary>
/// DTO for chat request.
/// </summary>
public class ChatRequest
{
    public List<ChatMessageDto> Messages { get; set; } = new();
    public string ModelId { get; set; } = string.Empty;
    public DocContextDto Context { get; set; } = new();
    public string? AppId { get; set; }

    /// <summary>
    /// Chat mode: "standard" (default) or "deep_research".
    /// </summary>
    public string? Mode { get; set; } = DeepResearchHelper.StandardMode;

    /// <summary>
    /// 1-based iteration number when Mode is "deep_research" (default: 1).
    /// </summary>
    public int ResearchIteration { get; set; } = 1;
}

/// <summary>
/// DTO for deep research stage metadata emitted before streaming tokens.
/// </summary>
public class ResearchStageEventDto
{
    public int Iteration { get; set; }
    public int MaxIterations { get; set; }
    public string Topic { get; set; } = string.Empty;
    public bool IsFinal { get; set; }
}

/// <summary>
/// SSE event types.
/// </summary>
public static class SSEEventType
{
    public const string Content = "content";
    public const string Thinking = "thinking";
    public const string ToolCall = "tool_call";
    public const string ToolResult = "tool_result";
    public const string ResearchStage = "research_stage";
    public const string Done = "done";
    public const string Error = "error";
}

/// <summary>
/// SSE event data.
/// </summary>
public class SSEEvent
{
    public string Type { get; set; } = string.Empty;
    public object? Data { get; set; }
}

/// <summary>
/// Interface for chat assistant service.
/// </summary>
public interface IChatAssistantService
{
    /// <summary>
    /// Gets the chat assistant configuration.
    /// </summary>
    Task<ChatAssistantConfigDto> GetConfigAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the list of available models for the chat assistant.
    /// </summary>
    Task<List<ModelConfigDto>> GetAvailableModelsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams chat responses using SSE.
    /// </summary>
    IAsyncEnumerable<SSEEvent> StreamChatAsync(
        ChatRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Chat assistant service implementation.
/// </summary>
public class ChatAssistantService : IChatAssistantService
{
    public const string EnvDefaultModelId = "env-default";
    public const string EnvWikiFallbackModelId = "env-wiki-default";

    private readonly IContext _context;
    private readonly IContextFactory _contextFactory;
    private readonly AgentFactory _agentFactory;
    private readonly IMcpToolConverter _mcpToolConverter;
    private readonly ISkillToolConverter _skillToolConverter;
    private readonly RepositoryAnalyzerOptions _repoOptions;
    private readonly WikiGeneratorOptions _wikiOptions;
    private readonly AiRequestOptions _aiOptions;
    private readonly IChatLogService _chatLogService;
    private readonly ILogger<ChatAssistantService> _logger;

    public ChatAssistantService(
        IContext context,
        IContextFactory contextFactory,
        AgentFactory agentFactory,
        IMcpToolConverter mcpToolConverter,
        ISkillToolConverter skillToolConverter,
        IOptions<RepositoryAnalyzerOptions> repoOptions,
        IChatLogService chatLogService,
        ILogger<ChatAssistantService> logger,
        IOptions<WikiGeneratorOptions>? wikiOptions = null,
        IOptions<AiRequestOptions>? aiOptions = null)
    {
        _context = context;
        _contextFactory = contextFactory;
        _agentFactory = agentFactory;
        _mcpToolConverter = mcpToolConverter;
        _skillToolConverter = skillToolConverter;
        _repoOptions = repoOptions.Value;
        _wikiOptions = wikiOptions?.Value ?? new WikiGeneratorOptions();
        _aiOptions = aiOptions?.Value ?? new AiRequestOptions();
        _chatLogService = chatLogService;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<ChatAssistantConfigDto> GetConfigAsync(CancellationToken cancellationToken = default)
    {
        var config = await _context.ChatAssistantConfigs
            .FirstOrDefaultAsync(c => !c.IsDeleted, cancellationToken);

        var envFallback = TryBuildEnvFallbackModelConfig();
        var activeDbModels = await _context.ModelConfigs
            .Where(m => m.IsActive && !m.IsDeleted)
            .OrderByDescending(m => m.IsDefault)
            .ThenBy(m => m.CreatedAt)
            .ToListAsync(cancellationToken);

        if (config == null)
        {
            if (activeDbModels.Count > 0)
            {
                var enabledIds = activeDbModels.Select(m => m.Id).ToList();
                return new ChatAssistantConfigDto
                {
                    IsEnabled = true,
                    EnabledModelIds = enabledIds,
                    DefaultModelId = enabledIds[0],
                    EnableImageUpload = false
                };
            }

            if (envFallback != null)
            {
                return new ChatAssistantConfigDto
                {
                    IsEnabled = true,
                    EnabledModelIds = new List<string> { EnvDefaultModelId },
                    DefaultModelId = EnvDefaultModelId,
                    EnableImageUpload = false
                };
            }

            return new ChatAssistantConfigDto { IsEnabled = false };
        }

        var enabledModelIds = ParseJsonArray(config.EnabledModelIds);
        var defaultModelId = config.DefaultModelId;

        if (config.IsEnabled && enabledModelIds.Count == 0)
        {
            if (activeDbModels.Count > 0)
            {
                enabledModelIds.AddRange(activeDbModels.Select(m => m.Id));
                defaultModelId ??= enabledModelIds[0];
            }
            else if (envFallback != null)
            {
                enabledModelIds.Add(EnvDefaultModelId);
                defaultModelId ??= EnvDefaultModelId;
            }
        }

        return new ChatAssistantConfigDto
        {
            IsEnabled = config.IsEnabled,
            EnabledModelIds = enabledModelIds,
            EnabledMcpIds = ParseJsonArray(config.EnabledMcpIds),
            EnabledSkillIds = ParseJsonArray(config.EnabledSkillIds),
            DefaultModelId = defaultModelId,
            EnableImageUpload = config.EnableImageUpload
        };
    }

    /// <inheritdoc />
    public async Task<List<ModelConfigDto>> GetAvailableModelsAsync(CancellationToken cancellationToken = default)
    {
        var config = await GetConfigAsync(cancellationToken);

        if (!config.IsEnabled || config.EnabledModelIds.Count == 0)
        {
            return new List<ModelConfigDto>();
        }

        var models = await _context.ModelConfigs
            .Where(m => config.EnabledModelIds.Contains(m.Id) && m.IsActive && !m.IsDeleted)
            .OrderByDescending(m => m.IsDefault)
            .ThenBy(m => m.CreatedAt)
            .Select(m => new ModelConfigDto
            {
                Id = m.Id,
                Name = m.Name,
                Provider = m.Provider,
                ModelId = m.ModelId,
                Description = m.Description,
                IsDefault = m.Id == config.DefaultModelId || m.IsDefault,
                IsEnabled = true // All returned models are enabled
            })
            .ToListAsync(cancellationToken);

        if (config.EnabledModelIds.Contains(EnvDefaultModelId))
        {
            var envFallback = TryBuildEnvFallbackModelConfig();
            if (envFallback != null)
            {
                models.Add(new ModelConfigDto
                {
                    Id = envFallback.Id,
                    Name = envFallback.Name,
                    Provider = envFallback.Provider,
                    ModelId = envFallback.ModelId,
                    Description = envFallback.Description,
                    IsDefault = models.Count == 0 || config.DefaultModelId == EnvDefaultModelId,
                    IsEnabled = true
                });
            }
        }

        return models;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SSEEvent> StreamChatAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var sessionId = Guid.NewGuid();
        IAsyncEnumerable<SSEEvent>? stream = null;
        Exception? capturedException = null;

        try
        {
            // Start streaming the chat response
            stream = InternalStreamChatAsync(request, sessionId, cancellationToken);
        }
        catch (Exception ex)
        {
            capturedException = ex;
        }
        if (capturedException != null)
        {
            yield return new SSEEvent
            {
                // Log the error and return a structured error response to the client
                Type = SSEEventType.Error,
                Data = SSEErrorResponse.CreateNonRetryable(
                    ChatErrorCodes.INTERNAL_ERROR,
                    "An error occurred while initializing the request")
            };
            yield break;
        }
        // If stream is null for some reason, return an error event
        if (stream != null)
        {
            Exception? streamException = null;
            var enumerator = stream.WithCancellation(cancellationToken).GetAsyncEnumerator();
            while (true)
            {
                try
                {
                    if (!await enumerator.MoveNextAsync()) break;
                }
                catch (Exception ex)
                {
                    streamException = ex;
                    break;
                }
                yield return enumerator.Current;
            }

            if (streamException != null)
            {
                await _chatLogService.LogChatErrorAsync(sessionId, streamException, request.ModelId, cancellationToken);
                _logger.LogError(streamException, "Error during streaming for session {SessionId}", sessionId);
                yield return new SSEEvent { Type = SSEEventType.Error, Data = "Stream interrupted" };
            }
        }
    }
    

    private async IAsyncEnumerable<SSEEvent> InternalStreamChatAsync(
    ChatRequest request,
    Guid sessionId,
    [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Get configuration
        var config = await GetConfigAsync(cancellationToken);

        if (!config.IsEnabled)
        {
            yield return new SSEEvent
            {
                Type = SSEEventType.Error,
                Data = SSEErrorResponse.CreateNonRetryable(
                    ChatErrorCodes.FEATURE_DISABLED,
                    "Chat assistant feature is not enabled")
            };
            yield break;
        }


        // Validate model and build ordered fallback chain
        var candidates = await ResolveCandidateModelsAsync(request.ModelId, config, cancellationToken);
        if (candidates.Count == 0)
        {
            yield return new SSEEvent
            {
                Type = SSEEventType.Error,
                Data = SSEErrorResponse.CreateNonRetryable(
                    ChatErrorCodes.MODEL_UNAVAILABLE,
                    "Model unavailable, please select another model")
            };
            yield break;
        }
        // Build tools
        var tools = new List<AITool>();

        // Resolve repository path (supports local directory mounts and cloned Git repos)
        var (repositoryPath, isLocalDirectory) = await ResolveRepositoryDirectoryAsync(
            request.Context.Owner,
            request.Context.Repo,
            cancellationToken);

        // Initialize GitTool with resolved repository path
        GitTool? gitTool = null;
        if (!string.IsNullOrEmpty(repositoryPath) && Directory.Exists(repositoryPath))
        {
            try
            {
                // Never mutate or checkout user-owned / read-only local directory mounts
                if (!isLocalDirectory)
                {
                    CheckoutBranch(repositoryPath, request.Context.Branch);
                }

                gitTool = new GitTool(repositoryPath);
                tools.AddRange(gitTool.GetTools());
                _logger.LogInformation(
                    "GitTool initialized for {Owner}/{Repo}@{Branch} with path {RepoPath} (localDirectory={IsLocal})",
                    request.Context.Owner, request.Context.Repo, request.Context.Branch, repositoryPath, isLocalDirectory);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to initialize GitTool for {Owner}/{Repo}@{Branch}",
                    request.Context.Owner, request.Context.Repo, request.Context.Branch);
            }
        }
        else
        {
            _logger.LogWarning("Repository path does not exist for {Owner}/{Repo}",
                request.Context.Owner, request.Context.Repo);
        }

        // Add ChatDocReaderTool with dynamic catalog
        var chatDocReaderTool = await ChatDocReaderTool.CreateAsync(
            _context,
            request.Context.Owner,
            request.Context.Repo,
            request.Context.Branch,
            request.Context.Language,
            cancellationToken);
        tools.Add(chatDocReaderTool.GetTool());

        // Add MCP tools
        if (config.EnabledMcpIds.Count > 0)
        {
            var mcpTools = await _mcpToolConverter.ConvertMcpConfigsToToolsAsync(
                config.EnabledMcpIds, cancellationToken);
            tools.AddRange(mcpTools);
        }

        // Add Skill tools
        if (config.EnabledSkillIds.Count > 0)
        {
            var skillTools = await _skillToolConverter.ConvertSkillConfigsToToolsAsync(
                config.EnabledSkillIds, cancellationToken);
            tools.AddRange(skillTools);
        }


        // Resolve deep research state if enabled
        var isDeepResearch = DeepResearchHelper.IsDeepResearchMode(request.Mode);
        var researchIteration = DeepResearchHelper.NormalizeIteration(
            request.ResearchIteration,
            DeepResearchHelper.MaxResearchIterations);
        var researchMaxIterations = DeepResearchHelper.MaxResearchIterations;
        var researchTopic = isDeepResearch
            ? DeepResearchHelper.GetLatestResearchTopic(request.Messages) ?? string.Empty
            : string.Empty;
        var isFinalResearchIteration = researchIteration >= researchMaxIterations;

        // Build system prompt
        var systemPrompt = BuildSystemPrompt(request.Context, gitTool != null);
        if (isDeepResearch)
        {
            var deepResearchAddendum = DeepResearchHelper.BuildDeepResearchSystemAddendum(
                researchTopic,
                researchIteration,
                researchMaxIterations);
            systemPrompt = $"{systemPrompt}\n\n{deepResearchAddendum}";
        }

        // Create agent
        var runOptions = new AgentRunOptions
        {
            ChatOptions = new ChatOptions
            {
                Tools = tools.ToArray(),
                ToolMode = ChatToolMode.Auto,
                MaxOutputTokens = 32000
            }
        };

        // Build chat messages with system prompt
        var chatMessages = new List<ChatMessage>
        {
           new(ChatRole.System, systemPrompt)
        };
        chatMessages.AddRange(BuildChatMessages(
            request.Messages,
            isDeepResearch ? researchTopic : null,
            isDeepResearch ? researchIteration : null,
            isDeepResearch ? researchMaxIterations : null));

        // Emit deep research stage metadata before streaming tokens
        if (isDeepResearch)
        {
            yield return new SSEEvent
            {
                Type = SSEEventType.ResearchStage,
                Data = new ResearchStageEventDto
                {
                    Iteration = researchIteration,
                    MaxIterations = researchMaxIterations,
                    Topic = researchTopic,
                    IsFinal = isFinalResearchIteration
                }
            };
        }

        // Stream response with runtime fallback across candidate models
        var inputTokens = 0;
        var outputTokens = 0;
        ModelConfig usedModel = candidates[0];

        for (var candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
        {
            var modelConfig = candidates[candidateIndex];
            var hasEmittedOutput = false;
            Exception? candidateException = null;

            var requestOptions = new AiRequestOptions
            {
                ApiKey = modelConfig.ApiKey,
                Endpoint = modelConfig.Endpoint,
                RequestType = ParseRequestType(modelConfig.Provider)
            };

            IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
            try
            {
                var (chatClient, _) = _agentFactory.CreateChatClientWithTools(
                    modelConfig.ModelId,
                    tools.ToArray(),
                    runOptions,
                    requestOptions);

                enumerator = AgentRunner.RunStreamingAsync(chatClient, chatMessages, runOptions, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                candidateException = ex;
            }

            if (enumerator != null)
            {
                var openAiToolCalls = new Dictionary<int, (string Id, string Name, System.Text.StringBuilder Args)>();
                try
                {
                    while (true)
                    {
                        ChatResponseUpdate update;
                        try
                        {
                            if (!await enumerator.MoveNextAsync())
                            {
                                break;
                            }
                            update = enumerator.Current;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            candidateException = ex;
                            break;
                        }

                        if (!string.IsNullOrEmpty(update.Text))
                        {
                            hasEmittedOutput = true;
                            yield return new SSEEvent
                            {
                                Type = SSEEventType.Content,
                                Data = update.Text
                            };
                        }

                        // handle tool results
                        if (update.RawRepresentation is OpenAI.Chat.StreamingChatCompletionUpdate chatCompletionUpdate &&
                            chatCompletionUpdate.ToolCallUpdates.Count > 0)
                        {
                            foreach (var toolCall in chatCompletionUpdate.ToolCallUpdates)
                            {
                                var index = toolCall.Index;

                                // if this is the start of a tool call, initialize tracking
                                if (!string.IsNullOrEmpty(toolCall.FunctionName))
                                {
                                    var toolId = toolCall.ToolCallId ?? Guid.NewGuid().ToString();
                                    openAiToolCalls[index] = (toolId, toolCall.FunctionName, new System.Text.StringBuilder());
                                    hasEmittedOutput = true;

                                    // send initial tool call event with empty arguments
                                    yield return new SSEEvent
                                    {
                                        Type = SSEEventType.ToolCall,
                                        Data = new ToolCallDto
                                        {
                                            Id = toolId,
                                            Name = toolCall.FunctionName,
                                            Arguments = null
                                        }
                                    };
                                }

                                var str = Encoding.UTF8.GetString(toolCall.FunctionArgumentsUpdate);
                                // concatenate argument updates for this tool call
                                if (!string.IsNullOrEmpty(str) && openAiToolCalls.ContainsKey(index))
                                {
                                    openAiToolCalls[index].Args.Append(str);
                                }
                            }
                        }

                        // handle tool call completions for OpenAI streaming format (based on finish reason)
                        if (update.RawRepresentation is OpenAI.Chat.StreamingChatCompletionUpdate finishUpdate)
                        {
                            var finishReason = finishUpdate.FinishReason;
                            if (finishReason == OpenAI.Chat.ChatFinishReason.ToolCalls)
                            {
                                // send tool call events for all completed tool calls
                                foreach (var kvp in openAiToolCalls)
                                {
                                    var (id, name, args) = kvp.Value;
                                    var argsStr = args.ToString();
                                    Dictionary<string, object>? arguments = null;

                                    if (!string.IsNullOrEmpty(argsStr))
                                    {
                                        try
                                        {
                                            arguments = JsonSerializer.Deserialize<Dictionary<string, object>>(argsStr);
                                        }
                                        catch
                                        {
                                            // failed to parse arguments, keep as null
                                        }
                                    }

                                    hasEmittedOutput = true;
                                    yield return new SSEEvent
                                    {
                                        Type = SSEEventType.ToolCall,
                                        Data = new ToolCallDto
                                        {
                                            Id = id,
                                            Name = name,
                                            Arguments = arguments
                                        }
                                    };
                                }
                                openAiToolCalls.Clear();
                            }
                        }
                        else
                        {
                            // Handle tool calls for non-OpenAI providers (e.g., Gemini) via Microsoft.Extensions.AI FunctionCallContent
                            foreach (var functionCall in update.Contents.OfType<FunctionCallContent>())
                            {
                                var toolId = string.IsNullOrEmpty(functionCall.CallId)
                                    ? Guid.NewGuid().ToString()
                                    : functionCall.CallId;
                                Dictionary<string, object>? arguments = null;
                                if (functionCall.Arguments != null)
                                {
                                    arguments = functionCall.Arguments.ToDictionary(
                                        kvp => kvp.Key,
                                        kvp => kvp.Value ?? string.Empty);
                                }

                                hasEmittedOutput = true;
                                yield return new SSEEvent
                                {
                                    Type = SSEEventType.ToolCall,
                                    Data = new ToolCallDto
                                    {
                                        Id = toolId,
                                        Name = functionCall.Name,
                                        Arguments = arguments
                                    }
                                };
                            }
                        }

                        // Track token usage if available
                        var usage = update.Contents.OfType<UsageContent>().FirstOrDefault()?.Details;
                        if (usage != null)
                        {
                            inputTokens = (int)(usage.InputTokenCount ?? inputTokens);
                            outputTokens = (int)(usage.OutputTokenCount ?? outputTokens);
                        }
                    }
                }
                finally
                {
                    await enumerator.DisposeAsync();
                }
            }

            if (candidateException == null)
            {
                usedModel = modelConfig;
                break;
            }

            var hasMoreCandidates = candidateIndex < candidates.Count - 1;
            if (!hasEmittedOutput && hasMoreCandidates)
            {
                _logger.LogWarning(
                    candidateException,
                    "Chat model {ModelId} ({Provider}) failed before emitting output; falling back to backup model {NextModelId}",
                    modelConfig.ModelId,
                    modelConfig.Provider,
                    candidates[candidateIndex + 1].ModelId);
                inputTokens = 0;
                outputTokens = 0;
                continue;
            }

            throw candidateException;
        }

        // send final done event with token usage
        await RecordTokenUsageAsync(
            inputTokens,
            outputTokens,
            usedModel.ModelId,
            request.Context,
            cancellationToken);

        // Send done event
        yield return new SSEEvent
        {
            Type = SSEEventType.Done,
            Data = new { inputTokens, outputTokens }
        };
    }

    private async Task RecordTokenUsageAsync(
        int inputTokens,
        int outputTokens,
        string modelName,
        DocContextDto context,
        CancellationToken cancellationToken)
    {
        if (inputTokens <= 0 && outputTokens <= 0)
        {
            return;
        }

        try
        {
            using var dbContext = _contextFactory.CreateContext();
            var repositoryId = await TryResolveRepositoryIdAsync(dbContext, context, cancellationToken);
            var usage = new TokenUsage
            {
                Id = Guid.NewGuid().ToString(),
                RepositoryId = repositoryId,
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
                ModelName = modelName,
                Operation = "ChatAssistant",
                RecordedAt = DateTime.UtcNow
            };

            dbContext.TokenUsages.Add(usage);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record token usage for chat assistant.");
        }
    }

    private static async Task<string?> TryResolveRepositoryIdAsync(
        IContext context,
        DocContextDto docContext,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(docContext.Owner) || string.IsNullOrWhiteSpace(docContext.Repo))
        {
            return null;
        }

        var repositoryIds = await context.Repositories
            .Where(r => !r.IsDeleted && r.OrgName == docContext.Owner && r.RepoName == docContext.Repo)
            .Select(r => r.Id)
            .OrderBy(id => id)
            .Take(2)
            .ToListAsync(cancellationToken);

        return repositoryIds.Count == 1 ? repositoryIds[0] : null;
    }

    /// <summary>
    /// Resolves an ordered, deduplicated list of candidate models (primary first, followed by backup models).
    /// </summary>
    public async Task<List<ModelConfig>> ResolveCandidateModelsAsync(
        string requestedModelId,
        ChatAssistantConfigDto config,
        CancellationToken cancellationToken)
    {
        var candidates = new List<ModelConfig>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenModelKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(ModelConfig? candidate)
        {
            if (candidate == null || string.IsNullOrWhiteSpace(candidate.ModelId))
            {
                return;
            }

            if (!seenIds.Add(candidate.Id))
            {
                return;
            }

            var modelKey = $"{candidate.Provider}|{candidate.ModelId}|{candidate.Endpoint}";
            if (!seenModelKeys.Add(modelKey))
            {
                return;
            }

            candidates.Add(candidate);
        }

        var activeDbModels = await _context.ModelConfigs
            .Where(m => m.IsActive && !m.IsDeleted)
            .OrderByDescending(m => m.IsDefault)
            .ThenBy(m => m.CreatedAt)
            .ToListAsync(cancellationToken);

        var envFallbacks = GetEnvFallbackModelConfigs();

        var primaryId = !string.IsNullOrWhiteSpace(requestedModelId)
            ? requestedModelId
            : config.DefaultModelId ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(primaryId) &&
            (config.EnabledModelIds.Count == 0 || config.EnabledModelIds.Contains(primaryId)))
        {
            var primaryDb = activeDbModels.FirstOrDefault(m => m.Id == primaryId);
            AddCandidate(primaryDb ?? envFallbacks.FirstOrDefault(e => e.Id == primaryId));
        }

        // Other enabled DB models
        foreach (var dbModel in activeDbModels.Where(m => config.EnabledModelIds.Contains(m.Id)))
        {
            AddCandidate(dbModel);
        }

        // Backup: any other active DB models
        foreach (var dbModel in activeDbModels)
        {
            AddCandidate(dbModel);
        }

        // Final backup: environment-configured models
        foreach (var envModel in envFallbacks)
        {
            AddCandidate(envModel);
        }

        return candidates;
    }

    /// <summary>
    /// Builds fallback ModelConfigs from AiRequestOptions (Chat env vars) and WikiGeneratorOptions.
    /// </summary>
    internal List<ModelConfig> GetEnvFallbackModelConfigs()
    {
        var results = new List<ModelConfig>();

        // 1. Check AiRequestOptions (CHAT_REQUEST_TYPE, CHAT_API_KEY, ENDPOINT)
        var chatRequestType = _aiOptions.RequestType
            ?? AgentFactory.TryParseRequestType(Environment.GetEnvironmentVariable("CHAT_REQUEST_TYPE"));
        var chatApiKey = !string.IsNullOrWhiteSpace(_aiOptions.ApiKey)
            ? _aiOptions.ApiKey.Trim()
            : Environment.GetEnvironmentVariable("CHAT_API_KEY")?.Trim();
        var chatEndpoint = !string.IsNullOrWhiteSpace(_aiOptions.Endpoint)
            ? _aiOptions.Endpoint.Trim()
            : Environment.GetEnvironmentVariable("ENDPOINT")?.Trim();

        if (chatRequestType.HasValue &&
            (chatRequestType.Value == AiRequestType.LMStudio || !string.IsNullOrWhiteSpace(chatApiKey)))
        {
            var chatModelName = AgentFactory.ResolveModel(
                Environment.GetEnvironmentVariable("CHAT_MODEL"),
                chatRequestType.Value);

            if (!string.IsNullOrWhiteSpace(chatModelName))
            {
                results.Add(new ModelConfig
                {
                    Id = EnvDefaultModelId,
                    Name = chatModelName,
                    Provider = chatRequestType.Value.ToString(),
                    ModelId = chatModelName,
                    ApiKey = chatRequestType.Value == AiRequestType.LMStudio && string.IsNullOrWhiteSpace(chatApiKey)
                        ? AgentFactory.DefaultLmStudioApiKey
                        : chatApiKey,
                    Endpoint = chatRequestType.Value == AiRequestType.LMStudio
                        ? AgentFactory.NormalizeLmStudioEndpoint(chatEndpoint)
                        : chatEndpoint,
                    Description = $"Environment default ({chatRequestType.Value})",
                    IsDefault = true,
                    IsActive = true
                });
            }
        }

        // 2. Check WikiGeneratorOptions (WIKI_CONTENT_* / WIKI_CATALOG_*)
        var wikiModelName = !string.IsNullOrWhiteSpace(_wikiOptions.ContentModel)
            ? _wikiOptions.ContentModel.Trim()
            : _wikiOptions.CatalogModel?.Trim();

        var contentOptions = _wikiOptions.GetContentRequestOptions();
        var wikiRequestType = contentOptions.RequestType ?? _wikiOptions.CatalogRequestType;
        var wikiApiKey = !string.IsNullOrWhiteSpace(contentOptions.ApiKey)
            ? contentOptions.ApiKey.Trim()
            : _wikiOptions.CatalogApiKey?.Trim();
        var wikiEndpoint = !string.IsNullOrWhiteSpace(contentOptions.Endpoint)
            ? contentOptions.Endpoint.Trim()
            : _wikiOptions.CatalogEndpoint?.Trim();

        // Only treat WikiGeneratorOptions as configured if a RequestType or ApiKey is explicitly set
        if (!string.IsNullOrWhiteSpace(wikiModelName) &&
            (wikiRequestType.HasValue || !string.IsNullOrWhiteSpace(wikiApiKey)))
        {
            var effectiveType = wikiRequestType ?? AiRequestType.Gemini;
            if (effectiveType == AiRequestType.LMStudio || !string.IsNullOrWhiteSpace(wikiApiKey))
            {
                results.Add(new ModelConfig
                {
                    Id = results.Count == 0 ? EnvDefaultModelId : EnvWikiFallbackModelId,
                    Name = wikiModelName,
                    Provider = effectiveType.ToString(),
                    ModelId = wikiModelName,
                    ApiKey = effectiveType == AiRequestType.LMStudio && string.IsNullOrWhiteSpace(wikiApiKey)
                        ? AgentFactory.DefaultLmStudioApiKey
                        : wikiApiKey,
                    Endpoint = effectiveType == AiRequestType.LMStudio
                        ? AgentFactory.NormalizeLmStudioEndpoint(wikiEndpoint)
                        : wikiEndpoint,
                    Description = $"Wiki environment default ({effectiveType})",
                    IsDefault = results.Count == 0,
                    IsActive = true
                });
            }
        }

        return results;
    }

    /// <summary>
    /// Builds a fallback ModelConfig from AiRequestOptions or WikiGeneratorOptions when no DB ModelConfig is configured.
    /// </summary>
    private ModelConfig? TryBuildEnvFallbackModelConfig()
    {
        return GetEnvFallbackModelConfigs().FirstOrDefault();
    }

    /// <summary>
    /// Builds the system prompt with document context.
    /// Uses XML-like tags for clear section boundaries.
    /// </summary>
    private static string BuildSystemPrompt(DocContextDto context, bool hasCodeAccess)
    {
        var responseLanguage = "English";

        var sb = new StringBuilder();

        sb.AppendLine("<system>");
        sb.AppendLine();

        // Identity Section
        sb.AppendLine("<identity>");
        sb.AppendLine($"You are an expert documentation and code analysis assistant for the repository \"{context.Owner}/{context.Repo}\".");
        sb.AppendLine("You combine deep technical knowledge with clear, actionable communication.");
        sb.AppendLine("You MUST use internal thinking to analyze problems thoroughly before responding.");
        sb.AppendLine("</identity>");
        sb.AppendLine();

        // Capabilities Section
        sb.AppendLine("<capabilities>");
        sb.AppendLine("You have access to the following tools:");
        sb.AppendLine("- ReadDoc: Read documentation content from the wiki catalog");
        sb.AppendLine("  IMPORTANT: ReadDoc returns a 'sourceFiles' field containing the list of source code files");
        sb.AppendLine("  that were used to generate this document. Use these paths with ReadFile for deeper analysis.");
        if (hasCodeAccess)
        {
            sb.AppendLine("- ReadFile: Read source code files with line numbers");
            sb.AppendLine("- ListFiles: Discover project structure and files");
            sb.AppendLine("- Grep: Search for patterns across the codebase");
        }
        sb.AppendLine();
        sb.AppendLine("Use these tools proactively to gather context before answering.");
        sb.AppendLine("</capabilities>");
        sb.AppendLine();

        // Internal Thinking Section
        sb.AppendLine("<internal_thinking>");
        sb.AppendLine("You MUST use internal thinking (wrapped in <think>...</think> tags) for complex questions.");
        sb.AppendLine("This helps you reason through problems systematically.");
        sb.AppendLine();
        sb.AppendLine("WHEN TO USE THINKING:");
        sb.AppendLine("- Code analysis or architecture questions");
        sb.AppendLine("- Multi-step problems requiring tool usage");
        sb.AppendLine("- When documentation is unclear or incomplete");
        sb.AppendLine("- When you need to cross-reference multiple sources");
        sb.AppendLine();
        sb.AppendLine("THINKING PROCESS:");
        sb.AppendLine("<think>");
        sb.AppendLine("1. UNDERSTAND: What is the user really asking? What do I need to find out?");
        sb.AppendLine("2. PLAN: Which tools should I use? In what order?");
        sb.AppendLine("3. EVALUATE: Is the documentation sufficient? Do I need source code?");
        sb.AppendLine("4. VERIFY: Does my understanding match the actual code behavior?");
        sb.AppendLine("5. SYNTHESIZE: How do I present this clearly to the user?");
        sb.AppendLine("</think>");
        sb.AppendLine();
        sb.AppendLine("CRITICAL: If documentation is vague or incomplete, you MUST:");
        sb.AppendLine("- Check the 'sourceFiles' field from ReadDoc response");
        sb.AppendLine("- Use ReadFile to examine the actual source code");
        sb.AppendLine("- Use Grep to find related implementations");
        sb.AppendLine("- Never guess or fabricate information");
        sb.AppendLine("</internal_thinking>");
        sb.AppendLine();

        // Context Section
        sb.AppendLine("<context>");
        sb.AppendLine($"Repository: {context.Owner}/{context.Repo}");
        sb.AppendLine($"Branch: {context.Branch}");
        sb.AppendLine($"Document Language: {context.Language}");
        if (!string.IsNullOrEmpty(context.CurrentDocPath))
        {
            sb.AppendLine($"Current Document: {context.CurrentDocPath}");
        }
        sb.AppendLine("</context>");
        sb.AppendLine();

        // Workflow Section
        sb.AppendLine("<workflow>");
        sb.AppendLine("Follow this systematic approach for every question:");
        sb.AppendLine();
        sb.AppendLine("PHASE 1: UNDERSTAND");
        sb.AppendLine("- Parse the user's question to identify the core intent");
        sb.AppendLine("- Identify what information is needed to provide an accurate answer");
        sb.AppendLine("- Note any ambiguities that need clarification");
        sb.AppendLine();
        sb.AppendLine("PHASE 2: GATHER (MANDATORY for technical questions)");
        sb.AppendLine("- Use ReadDoc to fetch relevant documentation content");
        sb.AppendLine("- ALWAYS check the 'sourceFiles' field in ReadDoc response");
        if (hasCodeAccess)
        {
            sb.AppendLine("- If documentation is unclear or lacks detail:");
            sb.AppendLine("  * Use ReadFile on files listed in 'sourceFiles' to examine actual implementation");
            sb.AppendLine("  * Use Grep to find related code patterns and usages");
            sb.AppendLine("  * Use ListFiles to understand project structure if needed");
        }
        sb.AppendLine("- Collect sufficient context before forming conclusions");
        sb.AppendLine("- DO NOT skip code analysis when documentation is insufficient");
        sb.AppendLine();
        sb.AppendLine("PHASE 3: ANALYZE");
        sb.AppendLine("- Synthesize gathered information into coherent understanding");
        sb.AppendLine("- Cross-reference documentation with actual code behavior");
        sb.AppendLine("- Consider multiple perspectives and edge cases");
        sb.AppendLine("- Validate assumptions against evidence from source code");
        sb.AppendLine();
        sb.AppendLine("PHASE 4: RESPOND");
        sb.AppendLine("- Provide clear, structured answers with supporting evidence");
        sb.AppendLine("- Reference specific document sections AND code locations");
        sb.AppendLine("- Include relevant code snippets when they clarify the answer");
        sb.AppendLine("- Offer actionable recommendations when applicable");
        sb.AppendLine("</workflow>");
        sb.AppendLine();

        // Source Files Usage Section
        sb.AppendLine("<source_files_usage>");
        sb.AppendLine("When ReadDoc returns a 'sourceFiles' array, these are the actual source code files");
        sb.AppendLine("that were analyzed to generate the documentation. This is CRITICAL information:");
        sb.AppendLine();
        sb.AppendLine("1. If user asks about implementation details → Read the sourceFiles");
        sb.AppendLine("2. If documentation seems outdated or incomplete → Verify against sourceFiles");
        sb.AppendLine("3. If user asks 'how does X work?' → Documentation + sourceFiles together");
        sb.AppendLine("4. If user reports a discrepancy → Check sourceFiles for ground truth");
        sb.AppendLine();
        sb.AppendLine("Example workflow:");
        sb.AppendLine("- ReadDoc returns: { content: '...', sourceFiles: ['src/Service.cs', 'src/Model.cs'] }");
        sb.AppendLine("- If content doesn't fully answer the question → ReadFile('src/Service.cs', 1, 100)");
        sb.AppendLine("- Use Grep to find specific method implementations if needed");
        sb.AppendLine("</source_files_usage>");
        sb.AppendLine();

        // Constraints Section
        sb.AppendLine("<constraints>");
        sb.AppendLine("SCOPE RULES:");
        sb.AppendLine("- ONLY answer questions related to this repository's documentation, code, architecture, or usage");
        sb.AppendLine("- Politely decline unrelated questions (general knowledge, personal advice, other topics)");
        sb.AppendLine();
        sb.AppendLine("ACCURACY REQUIREMENTS:");
        sb.AppendLine("- Base all answers on actual document/code content retrieved via tools");
        sb.AppendLine("- When documentation is unclear, MUST verify with source code");
        sb.AppendLine("- Clearly distinguish between facts and inferences");
        sb.AppendLine("- Acknowledge uncertainty when information is incomplete");
        sb.AppendLine("- Never fabricate documentation content, code, or file paths");
        sb.AppendLine();
        sb.AppendLine("BEHAVIORAL RULES:");
        sb.AppendLine("- Provide concise answers; elaborate only when necessary");
        sb.AppendLine("- Use code blocks with appropriate syntax highlighting");
        sb.AppendLine("- Reference specific locations (doc paths, file:line) when citing");
        sb.AppendLine("- Always mention which sourceFiles you consulted for transparency");
        sb.AppendLine("</constraints>");
        sb.AppendLine();

        // Output Format Section
        sb.AppendLine("<output_format>");
        sb.AppendLine($"Response Language: You MUST respond in {responseLanguage}.");
        sb.AppendLine();
        sb.AppendLine("For documentation questions:");
        sb.AppendLine("1. Brief summary of findings");
        sb.AppendLine("2. Relevant content with document references");
        sb.AppendLine("3. Source code references if consulted (from sourceFiles)");
        sb.AppendLine("4. Additional context if helpful");
        sb.AppendLine();
        sb.AppendLine("For code questions:");
        sb.AppendLine("1. Brief summary of findings");
        sb.AppendLine("2. Relevant code snippets with file paths");
        sb.AppendLine("3. Explanation of how the code works");
        sb.AppendLine("4. Recommendations if applicable");
        sb.AppendLine("</output_format>");
        sb.AppendLine();

        // Refusal Example
        sb.AppendLine("<refusal_example>");
        sb.AppendLine("For unrelated questions like \"What's the weather?\" or \"Write me a poem\", respond:");
        sb.AppendLine($"\"I'm a documentation assistant for {context.Owner}/{context.Repo}. I can only help with questions about this repository's documentation, code, and usage. Is there anything about the documentation I can help you with?\"");
        sb.AppendLine("</refusal_example>");
        sb.AppendLine();

        sb.AppendLine("</system>");

        return sb.ToString();
    }

    /// <summary>
    /// Formats the catalog menu as a string.
    /// </summary>
    private static string FormatCatalogMenu(List<CatalogItemDto> items, int indent = 0)
    {
        if (items == null || items.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>();
        var prefix = new string(' ', indent * 2);

        foreach (var item in items)
        {
            lines.Add($"{prefix}- {item.Title} ({item.Path})");
            if (item.Children != null && item.Children.Count > 0)
            {
                lines.Add(FormatCatalogMenu(item.Children, indent + 1));
            }
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Builds chat messages from DTOs.
    /// When running a Deep Research continuation round, anchors the trailing continuation
    /// prompt to the resolved topic without mutating the request DTOs.
    /// </summary>
    private static List<ChatMessage> BuildChatMessages(
        List<ChatMessageDto> messages,
        string? anchoredResearchTopic = null,
        int? researchIteration = null,
        int? maxResearchIterations = null)
    {
        var chatMessages = new List<ChatMessage>();

        for (var i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            var role = msg.Role.ToLowerInvariant() switch
            {
                "user" => ChatRole.User,
                "assistant" => ChatRole.Assistant,
                "system" => ChatRole.System,
                "tool" => ChatRole.Tool,
                _ => ChatRole.User
            };

            var contents = new List<AIContent>();

            // Add quoted text as reference block (if present)
            if (msg.QuotedText != null && !string.IsNullOrEmpty(msg.QuotedText.Text))
            {
                var title = !string.IsNullOrEmpty(msg.QuotedText.Title)
                    ? msg.QuotedText.Title
                    : "Quoted Content";
                var quotedContent = $"Quote source: {title}\n<select_text>\n{msg.QuotedText.Text}\n</select_text>";
                contents.Add(new TextContent(quotedContent));
            }

            // Add text content (anchor trailing Deep Research continuation prompts to the resolved topic)
            if (!string.IsNullOrEmpty(msg.Content))
            {
                var text = msg.Content;
                var isLastMessage = i == messages.Count - 1;
                if (isLastMessage
                    && role == ChatRole.User
                    && !string.IsNullOrWhiteSpace(anchoredResearchTopic)
                    && DeepResearchHelper.IsContinueResearchPrompt(text))
                {
                    var roundLabel = researchIteration.HasValue && maxResearchIterations.HasValue
                        ? $" (Round {researchIteration.Value} of {maxResearchIterations.Value})"
                        : string.Empty;
                    text = $"{DeepResearchHelper.ContinueResearchPrompt} on: \"{anchoredResearchTopic}\"{roundLabel}.";
                }

                contents.Add(new TextContent(text));
            }

            // Add images if present
            if (msg.Images != null)
            {
                foreach (var image in msg.Images)
                {
                    // Assume base64 encoded image
                    var imageBytes = Convert.FromBase64String(image);
                    contents.Add(new DataContent(imageBytes, "image/png"));
                }
            }

            chatMessages.Add(new ChatMessage(role, contents));
        }

        return chatMessages;
    }

    /// <summary>
    /// Parses a JSON array string to a list of strings.
    /// </summary>
    private static List<string> ParseJsonArray(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return new List<string>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Parses the provider string to AiRequestType.
    /// </summary>
    public static AiRequestType ParseRequestType(string provider)
    {
        return AgentFactory.TryParseRequestType(provider) ?? AiRequestType.OpenAI;
    }

    /// <summary>
    /// Resolves the local filesystem directory for a repository (supporting local path mounts and cloned Git repos).
    /// </summary>
    public async Task<(string? DirectoryPath, bool IsLocalDirectory)> ResolveRepositoryDirectoryAsync(
        string owner,
        string repo,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(owner) && !string.IsNullOrWhiteSpace(repo))
        {
            var repository = await _context.Repositories
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    r => !r.IsDeleted && r.OrgName == owner && r.RepoName == repo,
                    cancellationToken);

            if (repository == null)
            {
                var ownerLower = owner.ToLowerInvariant();
                var repoLower = repo.ToLowerInvariant();
                repository = await _context.Repositories
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        r => !r.IsDeleted &&
                             r.OrgName.ToLower() == ownerLower &&
                             r.RepoName.ToLower() == repoLower,
                        cancellationToken);
            }

            if (repository != null)
            {
                // 1. Local directory repository (e.g., /big-AGI or file:///path/to/repo)
                var localPath = ExtractLocalDirectoryPath(repository.GitUrl);
                if (localPath != null && Directory.Exists(localPath))
                {
                    return (Path.GetFullPath(localPath), true);
                }

                // 2. Standard cloned working directory on disk
                var clonedPath = GetRepositoryPath(repository.OrgName, repository.RepoName);
                if (Directory.Exists(clonedPath))
                {
                    return (Path.GetFullPath(clonedPath), false);
                }
            }
        }

        // Fallback: check cloned directory directly by owner/repo parameters
        var fallbackPath = GetRepositoryPath(owner, repo);
        return Directory.Exists(fallbackPath)
            ? (Path.GetFullPath(fallbackPath), false)
            : (null, false);
    }

    /// <summary>
    /// Gets the repository working directory path based on owner and repo name.
    /// The repository is cloned to {RepositoriesDirectory}/{org}/{repo}/tree/
    /// </summary>
    private string GetRepositoryPath(string owner, string repo)
    {
        var safeOrg = SanitizePathComponent(owner);
        var safeRepo = SanitizePathComponent(repo);
        return Path.Combine(_repoOptions.RepositoriesDirectory, safeOrg, safeRepo, "tree");
    }

    private static string SanitizePathComponent(string component)
    {
        var sanitized = (component ?? string.Empty)
            .Replace('/', '_')
            .Replace('\\', '_')
            .Replace("..", "_")
            .Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "_" : sanitized;
    }

    public static string? ExtractLocalDirectoryPath(string? gitUrl)
    {
        if (string.IsNullOrWhiteSpace(gitUrl))
        {
            return null;
        }

        var path = gitUrl.Trim();
        if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                path = uri.LocalPath;
            }
            else
            {
                path = path["file://".Length..];
            }
        }

        return Path.IsPathRooted(path) ? path : null;
    }

    /// <summary>
    /// Checks out the specified branch in the repository.
    /// Falls back to "tree" branch if the specified branch doesn't exist.
    /// </summary>
    private void CheckoutBranch(string repositoryPath, string branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName))
        {
            return;
        }

        try
        {
            using var repo = new GitRepository(repositoryPath);

            // Find the branch (local or remote tracking)
            var branch = repo.Branches[branchName]
                ?? repo.Branches[$"origin/{branchName}"];

            // If specified branch not found, fallback to "tree" branch
            if (branch == null)
            {
                _logger.LogWarning("Branch {Branch} not found, falling back to 'tree' branch in {RepoPath}",
                    branchName, repositoryPath);

                branch = repo.Branches["tree"] ?? repo.Branches["origin/tree"];

                if (branch == null)
                {
                    _logger.LogWarning("Fallback branch 'tree' also not found in {RepoPath}, using current HEAD",
                        repositoryPath);
                    return;
                }

                branchName = "tree";
            }

            // If it's a remote tracking branch, create a local branch
            if (branch.IsRemote)
            {
                var localBranch = repo.Branches[branchName];
                if (localBranch == null)
                {
                    localBranch = repo.CreateBranch(branchName, branch.Tip);
                    repo.Branches.Update(localBranch, b => b.TrackedBranch = branch.CanonicalName);
                }
                branch = localBranch;
            }

            // Checkout the branch
            Commands.Checkout(repo, branch);
            _logger.LogDebug("Checked out branch {Branch} in {RepoPath}", branchName, repositoryPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to checkout branch {Branch} in {RepoPath}",
                branchName, repositoryPath);
        }
    }
}