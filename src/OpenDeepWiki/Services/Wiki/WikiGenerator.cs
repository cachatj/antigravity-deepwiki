using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIDotNet.Toon;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAI.Chat;
using OpenAI.Responses;
using OpenDeepWiki.Agents;
using OpenDeepWiki.Agents.Tools;
using OpenDeepWiki.EFCore;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Services.Chat;
using OpenDeepWiki.Services.Diagrams;
using OpenDeepWiki.Services.Prompts;
using OpenDeepWiki.Services.Repositories;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace OpenDeepWiki.Services.Wiki;

/// <summary>
/// Token usage statistics for tracking AI model consumption.
/// </summary>
public class TokenUsageStats
{
    public int InputTokens { get; private set; }
    public int OutputTokens { get; private set; }
    public int TotalTokens => InputTokens + OutputTokens;
    public int ToolCallCount { get; private set; }

    public void Add(int inputTokens, int outputTokens, int toolCalls = 0)
    {
        InputTokens += inputTokens;
        OutputTokens += outputTokens;
        ToolCallCount += toolCalls;
    }

    public void Reset()
    {
        InputTokens = 0;
        OutputTokens = 0;
        ToolCallCount = 0;
    }

    public override string ToString()
    {
        return $"InputTokens: {InputTokens}, OutputTokens: {OutputTokens}, TotalTokens: {TotalTokens}, ToolCalls: {ToolCallCount}";
    }
}

/// <summary>
/// Implementation of IWikiGenerator using AI agents.
/// Generates wiki catalog structures and document content using configured AI models.
/// </summary>
public class WikiGenerator : IWikiGenerator
{
    // Compiled regex for better performance when removing <think> tags
    private static readonly Regex ThinkTagRegex = new(
        @"<think>[\s\S]*?</think>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private readonly AgentFactory _agentFactory;
    private readonly IPromptPlugin _promptPlugin;
    private readonly IOptionsMonitor<WikiGeneratorOptions> _optionsMonitor;
    private WikiGeneratorOptions _options => _optionsMonitor.CurrentValue;
    private readonly IContext _context;
    private readonly IContextFactory _contextFactory;
    private readonly ILogger<WikiGenerator> _logger;
    private readonly IProcessingLogService _processingLogService;
    private readonly ISkillToolConverter _skillToolConverter;
    private readonly ID2RenderService? _d2RenderService;

    // Use AsyncLocal for thread-safe repository ID tracking in concurrent scenarios
    private static readonly AsyncLocal<string?> _currentRepositoryId = new();

    /// <summary>
    /// Initializes a new instance of WikiGenerator.
    /// </summary>
    public WikiGenerator(
        AgentFactory agentFactory,
        IPromptPlugin promptPlugin,
        IOptionsMonitor<WikiGeneratorOptions> optionsMonitor,
        IContext context,
        IContextFactory contextFactory,
        ILogger<WikiGenerator> logger,
        IProcessingLogService processingLogService,
        ISkillToolConverter skillToolConverter,
        ID2RenderService? d2RenderService = null)
    {
        _agentFactory = agentFactory ?? throw new ArgumentNullException(nameof(agentFactory));
        _promptPlugin = promptPlugin ?? throw new ArgumentNullException(nameof(promptPlugin));
        _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _processingLogService = processingLogService ?? throw new ArgumentNullException(nameof(processingLogService));
        _skillToolConverter = skillToolConverter ?? throw new ArgumentNullException(nameof(skillToolConverter));
        _d2RenderService = d2RenderService;

        _logger.LogDebug(
            "WikiGenerator initialized. CatalogModel: {CatalogModel}, ContentModel: {ContentModel}, MaxRetryAttempts: {MaxRetry}",
            _options.CatalogModel, _options.ContentModel, _options.MaxRetryAttempts);
    }

    /// <summary>
    /// Sets the current repository ID for processing.
    /// </summary>
    public void SetCurrentRepository(string repositoryId)
    {
        _currentRepositoryId.Value = repositoryId;
    }

    /// <inheritdoc />
    public async Task GenerateMindMapAsync(
        RepositoryWorkspace workspace,
        BranchLanguage branchLanguage,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "Starting mind map generation. Repository: {Org}/{Repo}, Branch: {Branch}, Language: {Language}, BranchLanguageId: {BranchLanguageId}",
            workspace.Organization, workspace.RepositoryName,
            workspace.BranchName, branchLanguage.LanguageCode, branchLanguage.Id);

        // Update status to processing
        branchLanguage.MindMapStatus = MindMapStatus.Processing;
        await _context.SaveChangesAsync(cancellationToken);

        var shortCommit = ProcessingLogFormatter.ShortCommit(workspace.CommitId);
        await LogProcessingAsync(
            ProcessingStep.MindMap,
            $"Starting architecture mind map generation ({branchLanguage.LanguageCode}) for {workspace.Organization}/{workspace.RepositoryName}@{workspace.BranchName} (commit {shortCommit}, model: {_options.CatalogModel})",
            cancellationToken);

        try
        {
            // Collect repository context
            _logger.LogDebug("Pre-collecting repository context for mind map");
            var repoContext = await CollectRepositoryContextAsync(workspace.WorkingDirectory, cancellationToken);
            _logger.LogDebug("Repository context collected. ProjectType: {ProjectType}, EntryPoints: {EntryPoints}",
                repoContext.ProjectType, string.Join(", ", repoContext.EntryPoints));

            await LogProcessingAsync(
                ProcessingStep.MindMap,
                $"[mindmap] Repository context ready: projectType={repoContext.ProjectType}, keyFiles={repoContext.KeyFiles.Count}, entryPoints={ProcessingLogFormatter.FormatChangedFilesPreview(repoContext.EntryPoints, 4)}",
                cancellationToken);

            _logger.LogDebug("Loading mindmap-generator prompt template");
            var prompt = await _promptPlugin.LoadPromptAsync(
                "mindmap-generator",
                new Dictionary<string, string>
                {
                    ["repository_name"] = $"{workspace.Organization}/{workspace.RepositoryName}",
                    ["language"] = branchLanguage.LanguageCode,
                    ["project_type"] = repoContext.ProjectType,
                    ["file_tree"] = repoContext.DirectoryTree,
                    ["readme_content"] = repoContext.ReadmeContent,
                    ["key_files"] = string.Join(", ", repoContext.KeyFiles),
                    ["entry_points"] = string.Join("\n", repoContext.EntryPoints.Select(e => $"- {e}"))
                },
                cancellationToken);
            _logger.LogDebug("Prompt template loaded. Length: {PromptLength} chars", prompt.Length);

            _logger.LogDebug("Initializing tools for mind map generation");
            var gitTool = new GitTool(workspace.WorkingDirectory);
            var mindMapTool = new MindMapTool(_context, branchLanguage.Id, _d2RenderService);
            var tools = await BuildToolsAsync(
                gitTool.GetTools().Concat(mindMapTool.GetTools()),
                cancellationToken);
            _logger.LogDebug("Tools initialized. ToolCount: {ToolCount}, Tools: {ToolNames}",
                tools.Length, string.Join(", ", tools.Select(t => t.Name)));

            var userMessage = $@"Generate project architecture mind map and pipeline lineage flow diagram for: {workspace.Organization}/{workspace.RepositoryName}

Project Type: {repoContext.ProjectType}
Entry Points: {string.Join(", ", repoContext.EntryPoints.Take(5))}

Execute the workflow now. Read entry point, DAG, SQL, and config files to trace the architecture and end-to-end lineage, then generate the complete output in {branchLanguage.LanguageCode}.
Remember to call WriteMindMapAsync with the complete content.";

            var finalAnswer = await ExecuteAgentWithRetryAsync(
                _options.CatalogModel,
                _options.GetCatalogRequestOptions(),
                prompt,
                userMessage,
                tools,
                "MindMapGeneration",
                ProcessingStep.MindMap,
                cancellationToken,
                contextLabel: "mindmap",
                preferFinalAnswer: true);

            if (!mindMapTool.HasWritten)
            {
                var extractedMindMap = ExtractFinalMindMapContent(finalAnswer);
                if (!string.IsNullOrWhiteSpace(extractedMindMap))
                {
                    var writeResult = await mindMapTool.WriteMindMapAsync(extractedMindMap, cancellationToken);
                    if (writeResult.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Failed to save final mind map response: {writeResult}");
                    }

                    _logger.LogInformation(
                        "Saved mind map directly from model's final text response ({Length} chars).",
                        extractedMindMap.Length);
                }
                else
                {
                    await LogProcessingAsync(
                        ProcessingStep.MindMap,
                        $"[Error] [mindmap] Mind map not saved ({branchLanguage.LanguageCode}): agent neither called WriteMindMapAsync nor returned valid mind map or Mermaid content",
                        cancellationToken);

                    throw new InvalidOperationException(
                        "Agent completed without writing mind map via WriteMindMapAsync or final text response");
                }
            }

            stopwatch.Stop();
            var mindMapContent = branchLanguage.MindMapContent;
            var mindMapNodes = ProcessingLogFormatter.CountMindMapNodes(mindMapContent);
            var mindMapSize = ProcessingLogFormatter.FormatContentSize(mindMapContent?.Length ?? 0);

            _logger.LogInformation(
                "Mind map generation completed successfully. Repository: {Org}/{Repo}, Language: {Language}, Duration: {Duration}ms",
                workspace.Organization, workspace.RepositoryName, branchLanguage.LanguageCode, stopwatch.ElapsedMilliseconds);

            await LogProcessingAsync(
                ProcessingStep.MindMap,
                $"Architecture mind map generation completed ({branchLanguage.LanguageCode}): {mindMapNodes} nodes ({mindMapSize}) in {ProcessingLogFormatter.FormatDuration(stopwatch.Elapsed)}",
                cancellationToken);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex,
                "Mind map generation failed. Repository: {Org}/{Repo}, Language: {Language}, Duration: {Duration}ms",
                workspace.Organization, workspace.RepositoryName, branchLanguage.LanguageCode, stopwatch.ElapsedMilliseconds);

            await LogProcessingAsync(
                ProcessingStep.MindMap,
                $"[Error] [mindmap] Architecture mind map generation failed ({branchLanguage.LanguageCode}) after {ProcessingLogFormatter.FormatDuration(stopwatch.Elapsed)}: {ProcessingLogFormatter.FormatExceptionSummary(ex)}",
                cancellationToken);

            // Update status to failed
            branchLanguage.MindMapStatus = MindMapStatus.Failed;
            await _context.SaveChangesAsync(cancellationToken);

            throw;
        }
    }

    /// <inheritdoc />
    public async Task GenerateCatalogAsync(
        RepositoryWorkspace workspace,
        BranchLanguage branchLanguage,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "Starting catalog generation. Repository: {Org}/{Repo}, Branch: {Branch}, Language: {Language}, BranchLanguageId: {BranchLanguageId}",
            workspace.Organization, workspace.RepositoryName,
            workspace.BranchName, branchLanguage.LanguageCode, branchLanguage.Id);

        var shortCommit = ProcessingLogFormatter.ShortCommit(workspace.CommitId);
        // Log catalog generation start
        await LogProcessingAsync(
            ProcessingStep.Catalog,
            $"Starting catalog structure generation ({branchLanguage.LanguageCode}) for {workspace.Organization}/{workspace.RepositoryName}@{workspace.BranchName} (commit {shortCommit}, model: {_options.CatalogModel})",
            cancellationToken);

        try
        {
            // Collect repository context (directory structure, project type, README, etc.)
            _logger.LogDebug("Pre-collecting repository context");
            var repoContext = await CollectRepositoryContextAsync(workspace.WorkingDirectory, cancellationToken);
            _logger.LogDebug("Repository context collected. ProjectType: {ProjectType}, EntryPoints: {EntryPoints}", 
                repoContext.ProjectType, string.Join(", ", repoContext.EntryPoints));

            await LogProcessingAsync(
                ProcessingStep.Catalog,
                $"[catalog] Repository context ready: projectType={repoContext.ProjectType}, keyFiles={repoContext.KeyFiles.Count}, entryPoints={ProcessingLogFormatter.FormatChangedFilesPreview(repoContext.EntryPoints, 4)}",
                cancellationToken);

            _logger.LogDebug("Loading catalog-generator prompt template");
            var prompt = await _promptPlugin.LoadPromptAsync(
                "catalog-generator",
                new Dictionary<string, string>
                {
                    ["repository_name"] = $"{workspace.Organization}/{workspace.RepositoryName}",
                    ["language"] = branchLanguage.LanguageCode,
                    ["project_type"] = repoContext.ProjectType,
                    ["file_tree"] = repoContext.DirectoryTree,
                    ["readme_content"] = repoContext.ReadmeContent,
                    ["key_files"] = string.Join(", ", repoContext.KeyFiles),
                    ["entry_points"] = string.Join("\n", repoContext.EntryPoints.Select(e => $"- {e}"))
                },
                cancellationToken);
            _logger.LogDebug("Prompt template loaded. Length: {PromptLength} chars", prompt.Length);

            _logger.LogDebug("Initializing tools for catalog generation");
            var gitTool = new GitTool(workspace.WorkingDirectory);
            var catalogStorage = new CatalogStorage(_context, branchLanguage.Id);
            var catalogTool = new CatalogTool(catalogStorage);
            var tools = await BuildToolsAsync(
                gitTool.GetTools().Concat(catalogTool.GetTools()),
                cancellationToken);
            _logger.LogDebug("Tools initialized. ToolCount: {ToolCount}, Tools: {ToolNames}",
                tools.Length, string.Join(", ", tools.Select(t => t.Name)));

            var userMessage = $@"Generate Wiki catalog for: {workspace.Organization}/{workspace.RepositoryName}

Project Type: {repoContext.ProjectType}
Entry Points: {string.Join(", ", repoContext.EntryPoints.Take(5))}

Execute the workflow now. Read entry point files to understand the architecture, then generate a comprehensive catalog in {branchLanguage.LanguageCode}.";

            // Gemini occasionally returns an empty turn (no text, no tool call). Allow 1 retry on empty catalog.
            const int maxCatalogAttempts = 2;
            string writtenCatalog = string.Empty;
            for (var catalogAttempt = 1; catalogAttempt <= maxCatalogAttempts; catalogAttempt++)
            {
                var attemptMessage = catalogAttempt == 1
                    ? userMessage
                    : userMessage + $@"

<system-remind>
YOUR PREVIOUS ATTEMPT ({catalogAttempt - 1}) ENDED WITHOUT WRITING A CATALOG. The catalog is still empty.
You MUST call the WriteCatalog tool with the complete catalog JSON. Do not finish until WriteCatalog returns success.
</system-remind>";

                await ExecuteAgentWithRetryAsync(
                    _options.CatalogModel,
                    _options.GetCatalogRequestOptions(),
                    prompt,
                    attemptMessage,
                    tools,
                    "CatalogGeneration",
                    ProcessingStep.Catalog,
                    cancellationToken,
                    contextLabel: "catalog");

                writtenCatalog = await catalogStorage.GetCatalogJsonAsync(cancellationToken);
                if (GetAllCatalogPaths(writtenCatalog).Count > 0)
                {
                    break;
                }

                _logger.LogWarning(
                    "Catalog agent finished without writing any catalog items. Repository: {Org}/{Repo}, Attempt: {Attempt}/{Max}",
                    workspace.Organization, workspace.RepositoryName, catalogAttempt, maxCatalogAttempts);

                if (catalogAttempt < maxCatalogAttempts)
                {
                    await LogProcessingAsync(
                        ProcessingStep.Catalog,
                        $"[Retry] [catalog] Agent finished without writing catalog items (attempt {catalogAttempt}/{maxCatalogAttempts}); retrying with mandatory WriteCatalog reminder",
                        cancellationToken);
                }
                else
                {
                    await LogProcessingAsync(
                        ProcessingStep.Catalog,
                        $"[Error] [catalog] Catalog generation produced no items after {maxCatalogAttempts} attempts (agent never saved a non-empty catalog)",
                        cancellationToken);

                    throw new InvalidOperationException(
                        $"Catalog generation produced no items after {maxCatalogAttempts} attempts");
                }
            }

            stopwatch.Stop();
            var (leafPages, totalNodes) = ProcessingLogFormatter.CountCatalogStats(writtenCatalog);
            _logger.LogInformation(
                "Catalog generation completed successfully. Repository: {Org}/{Repo}, Language: {Language}, PlannedPages: {LeafPages}, TotalNodes: {TotalNodes}, Duration: {Duration}ms",
                workspace.Organization, workspace.RepositoryName, branchLanguage.LanguageCode, leafPages, totalNodes, stopwatch.ElapsedMilliseconds);

            await LogProcessingAsync(
                ProcessingStep.Catalog,
                $"Catalog structure generation completed ({branchLanguage.LanguageCode}): planned {leafPages} documents ({totalNodes} catalog nodes) in {ProcessingLogFormatter.FormatDuration(stopwatch.Elapsed)}",
                cancellationToken);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex,
                "Catalog generation failed. Repository: {Org}/{Repo}, Language: {Language}, Duration: {Duration}ms",
                workspace.Organization, workspace.RepositoryName, branchLanguage.LanguageCode, stopwatch.ElapsedMilliseconds);
            await LogProcessingAsync(
                ProcessingStep.Catalog,
                $"[Error] [catalog] Catalog structure generation failed ({branchLanguage.LanguageCode}) after {ProcessingLogFormatter.FormatDuration(stopwatch.Elapsed)}: {ProcessingLogFormatter.FormatExceptionSummary(ex)}",
                cancellationToken);
            throw;
        }
    }


    /// <summary>
    /// Resolves effective parallelism for document generation.
    /// Local LM Studio servers share a single KV prefix cache and queue concurrent requests,
    /// so interleaving multiple multi-turn pages evicts prefix caches and causes timeouts.
    /// Auto-caps parallelism to 1 for LM Studio unless overridden via LMSTUDIO_PARALLEL_COUNT.
    /// </summary>
    public static int ResolveDocumentParallelism(WikiGeneratorOptions options)
    {
        var configured = Math.Max(1, options.ParallelCount);
        var resolvedRequestType = AgentFactory.ResolveOptions(
            options.GetContentRequestOptions(),
            allowEnvironmentFallback: true).RequestType;

        if (resolvedRequestType == AiRequestType.LMStudio)
        {
            var overrideEnv = Environment.GetEnvironmentVariable("LMSTUDIO_PARALLEL_COUNT");
            if (!string.IsNullOrEmpty(overrideEnv) && int.TryParse(overrideEnv, out var lmCount) && lmCount > 0)
            {
                return lmCount;
            }

            return 1;
        }

        return configured;
    }

    /// <inheritdoc />
    public async Task GenerateDocumentsAsync(
        RepositoryWorkspace workspace,
        BranchLanguage branchLanguage,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "Starting document generation. Repository: {Org}/{Repo}, Branch: {Branch}, Language: {Language}",
            workspace.Organization, workspace.RepositoryName,
            workspace.BranchName, branchLanguage.LanguageCode);

        // Log document generation start
        await LogProcessingAsync(
            ProcessingStep.Content,
            $"Starting document content generation ({branchLanguage.LanguageCode}) for {workspace.Organization}/{workspace.RepositoryName}@{workspace.BranchName} (model: {_options.ContentModel})",
            cancellationToken);

        // Get all catalog items that need content generation
        var catalogStorage = new CatalogStorage(_context, branchLanguage.Id);
        var catalogJson = await catalogStorage.GetCatalogJsonAsync(cancellationToken);
        var catalogItems = GetAllCatalogPaths(catalogJson);

        var parallelCount = ResolveDocumentParallelism(_options);
        var parallelismNote = parallelCount != _options.ParallelCount
            ? $"{parallelCount} (auto-capped from {_options.ParallelCount} for LM Studio KV cache efficiency)"
            : parallelCount.ToString();
        _logger.LogInformation(
            "Found {Count} catalog items to generate content for. Repository: {Org}/{Repo}, ParallelCount: {ParallelCount}",
            catalogItems.Count, workspace.Organization, workspace.RepositoryName, parallelismNote);

        await LogProcessingAsync(
            ProcessingStep.Content,
            $"Found {catalogItems.Count} documents to generate (parallelism: {parallelismNote}, maxRetries: {_options.PageRetries}, timeout: {_options.DocumentGenerationTimeoutMinutes}m)",
            cancellationToken);

        if (catalogItems.Count == 0)
        {
            await LogProcessingAsync(
                ProcessingStep.Content,
                $"[Skipped] No leaf documents found in catalog for {branchLanguage.LanguageCode}; skipping content generation",
                cancellationToken);
        }
        else
        {
            _logger.LogDebug("Catalog items to process: {Items}",
                string.Join(", ", catalogItems.Select(i => $"{i.Path}:{i.Title}")));
        }

        var successCount = 0;
        var failCount = 0;
        var skippedCount = 0;
        var startedCount = 0;
        var completedCount = 0;

        // Use Parallel.ForEachAsync for better parallel control with timeout protection
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = parallelCount,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(catalogItems, parallelOptions, async (item, ct) =>
        {
            var startedIndex = Interlocked.Increment(ref startedCount);
            var docLabel = ProcessingLogFormatter.FormatDocLabel(item.Title, item.Path);
            var pageStopwatch = Stopwatch.StartNew();
            var completionStatus = "success";
            var completionDetail = string.Empty;
            var shouldLogCompletion = false;
            var maxPageAttempts = 1 + Math.Max(0, _options.PageRetries);

            if (string.IsNullOrWhiteSpace(item.Path))
            {
                Interlocked.Increment(ref skippedCount);
                var skippedIndex = Interlocked.Increment(ref completedCount);
                await LogProcessingAsync(
                    ProcessingStep.Content,
                    $"[Skipped] Skipping catalog item with missing path: {docLabel}",
                    ct);
                await LogProcessingAsync(
                    ProcessingStep.Content,
                    $"Document completed ({skippedIndex}/{catalogItems.Count}): {docLabel} - [Skipped] missing catalog path",
                    ct);
                return;
            }

            try
            {
                await LogProcessingAsync(
                    ProcessingStep.Content,
                    $"Starting document generation ({startedIndex}/{catalogItems.Count}): {docLabel}",
                    ct);

                for (var pageAttempt = 1; pageAttempt <= maxPageAttempts; pageAttempt++)
                {
                    ct.ThrowIfCancellationRequested();

                    // Add timeout protection for each document generation attempt
                    var generationTimeout = TimeSpan.FromMinutes(_options.DocumentGenerationTimeoutMinutes);
                    using var timeoutCts = new CancellationTokenSource(generationTimeout);
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

                    try
                    {
                        (int ContentLength, int SourceFileCount) docStats;
                        try
                        {
                            docStats = await GenerateDocumentContentAsync(
                                    workspace, branchLanguage, item.Path, item.Title, linkedCts.Token)
                                .WaitAsync(generationTimeout, ct);
                        }
                        catch (TimeoutException)
                        {
                            linkedCts.Cancel();
                            throw;
                        }

                        Interlocked.Increment(ref successCount);
                        shouldLogCompletion = true;
                        completionDetail = $"{ProcessingLogFormatter.FormatContentSize(docStats.ContentLength)}, {docStats.SourceFileCount} source files";

                        _logger.LogDebug(
                            "Document generated successfully. Path: {Path}, Title: {Title}, Attempt: {Attempt}/{MaxAttempts}, Progress: {Current}/{Total}",
                            item.Path, item.Title, pageAttempt, maxPageAttempts, startedIndex, catalogItems.Count);
                        break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // User cancelled the operation
                        throw;
                    }
                    catch (Exception ex) when (pageAttempt < maxPageAttempts && IsRetryablePageFailure(ex, ct))
                    {
                        var delayMs = ComputePageRetryDelayMs(pageAttempt, ex);
                        var errorSummary = ProcessingLogFormatter.FormatExceptionSummary(ex);
                        _logger.LogWarning(
                            ex,
                            "Page generation attempt {Attempt}/{MaxAttempts} failed with transient error. Retrying in {DelayMs}ms. Path: {Path}, Title: {Title}",
                            pageAttempt, maxPageAttempts, delayMs, item.Path, item.Title);
                        await LogProcessingAsync(
                            ProcessingStep.Content,
                            $"[Retry] [{item.Path}] Page generation failed for {docLabel} (attempt {pageAttempt}/{maxPageAttempts}); retrying in {ProcessingLogFormatter.FormatDuration(TimeSpan.FromMilliseconds(delayMs))} - {errorSummary}",
                            ct);

                        await Task.Delay(delayMs, ct);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // User cancelled the operation
                Interlocked.Increment(ref failCount);
                _logger.LogWarning(
                    "Document generation cancelled by user. Path: {Path}, Title: {Title}",
                    item.Path, item.Title);
                throw; // Re-throw to stop the parallel loop
            }
            catch (TimeoutException)
            {
                // Hard timeout occurred (SDK may ignore cancellation)
                Interlocked.Increment(ref failCount);
                completionStatus = "timeout";
                shouldLogCompletion = true;
                _logger.LogError(
                    "Document generation hard timeout after {Timeout} minutes. Path: {Path}, Title: {Title}, Repository: {Org}/{Repo}",
                    _options.DocumentGenerationTimeoutMinutes, item.Path, item.Title, workspace.Organization, workspace.RepositoryName);
                await LogProcessingAsync(
                    ProcessingStep.Content,
                    $"[Error] [{item.Path}] Document generation timed out after {_options.DocumentGenerationTimeoutMinutes}m for {docLabel} (exhausted {maxPageAttempts} attempt(s))",
                    ct);
            }
            catch (OperationCanceledException ex)
            {
                // Either the per-document timeout fired, or the underlying HTTP request hit its
                // network timeout (e.g. OpenAI SDK NetworkTimeout) on the final attempt.
                Interlocked.Increment(ref failCount);
                completionStatus = "timeout";
                shouldLogCompletion = true;
                var docTimeoutHit = pageStopwatch.Elapsed >= TimeSpan.FromMinutes(_options.DocumentGenerationTimeoutMinutes);
                var reason = docTimeoutHit
                    ? $"document timeout of {_options.DocumentGenerationTimeoutMinutes}m reached"
                    : $"request timed out ({ProcessingLogFormatter.FormatExceptionSummary(ex)})";
                _logger.LogError(ex,
                    "Document generation timed out: {Reason}. Path: {Path}, Title: {Title}, Repository: {Org}/{Repo}",
                    reason, item.Path, item.Title, workspace.Organization, workspace.RepositoryName);
                await LogProcessingAsync(
                    ProcessingStep.Content,
                    $"[Error] [{item.Path}] Document generation timed out for {docLabel} after {ProcessingLogFormatter.FormatDuration(pageStopwatch.Elapsed)} - {reason} (exhausted {maxPageAttempts} attempt(s))",
                    ct);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failCount);
                completionStatus = "failed";
                shouldLogCompletion = true;
                var errorSummary = ProcessingLogFormatter.FormatExceptionSummary(ex);
                _logger.LogError(ex,
                    "Failed to generate document after {MaxAttempts} attempt(s). Path: {Path}, Title: {Title}, Repository: {Org}/{Repo}",
                    maxPageAttempts, item.Path, item.Title, workspace.Organization, workspace.RepositoryName);
                await LogProcessingAsync(
                    ProcessingStep.Content,
                    $"[Error] [{item.Path}] Document generation failed for {docLabel} after {maxPageAttempts} attempt(s): {errorSummary}",
                    ct);
                // Continue with other documents - don't throw
            }
            finally
            {
                pageStopwatch.Stop();
                if (shouldLogCompletion)
                {
                    var completedIndex = Interlocked.Increment(ref completedCount);
                    var elapsedText = ProcessingLogFormatter.FormatDuration(pageStopwatch.Elapsed);
                    var completionMessage = completionStatus == "success"
                        ? $"Document completed ({completedIndex}/{catalogItems.Count}): {docLabel} in {elapsedText} ({completionDetail})"
                        : $"Document completed ({completedIndex}/{catalogItems.Count}): {docLabel} - [Error] {completionStatus} after {elapsedText}";

                    await LogProcessingAsync(
                        ProcessingStep.Content,
                        completionMessage,
                        ct);
                }
            }
        });

        stopwatch.Stop();
        _logger.LogInformation(
            "Document generation completed. Repository: {Org}/{Repo}, Language: {Language}, Success: {SuccessCount}, Failed: {FailCount}, Skipped: {SkippedCount}, Duration: {Duration}ms",
            workspace.Organization, workspace.RepositoryName, branchLanguage.LanguageCode,
            successCount, failCount, skippedCount, stopwatch.ElapsedMilliseconds);

        await LogProcessingAsync(
            ProcessingStep.Content,
            $"Document generation completed: {successCount} succeeded, {failCount} failed, {skippedCount} skipped out of {catalogItems.Count} in {ProcessingLogFormatter.FormatDuration(stopwatch.Elapsed)}",
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task RegenerateDocumentAsync(
        RepositoryWorkspace workspace,
        BranchLanguage branchLanguage,
        string documentPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(documentPath))
        {
            throw new ArgumentException("Document path cannot be empty.", nameof(documentPath));
        }

        var normalizedPath = documentPath.Trim().Trim('/');
        var catalog = await _context.DocCatalogs
            .AsNoTracking()
            .FirstOrDefaultAsync(
                c => c.BranchLanguageId == branchLanguage.Id &&
                     c.Path == normalizedPath &&
                     !c.IsDeleted,
                cancellationToken);

        if (catalog == null)
        {
            await LogProcessingAsync(
                ProcessingStep.Content,
                $"[Error] [{normalizedPath}] Cannot regenerate document: catalog node not found for language '{branchLanguage.LanguageCode}'",
                cancellationToken);
            throw new InvalidOperationException($"Catalog not found for path: {normalizedPath}");
        }

        var catalogTitle = catalog.Title;
        var docLabel = ProcessingLogFormatter.FormatDocLabel(catalogTitle, normalizedPath);
        var shortCommit = ProcessingLogFormatter.ShortCommit(workspace.CommitId);
        var stopwatch = Stopwatch.StartNew();

        await LogProcessingAsync(
            ProcessingStep.Content,
            $"[Recreate] [{normalizedPath}] Starting admin regeneration of document: {docLabel} ({branchLanguage.LanguageCode}, commit {shortCommit})",
            cancellationToken);

        try
        {
            var docStats = await GenerateDocumentContentAsync(
                workspace,
                branchLanguage,
                normalizedPath,
                catalogTitle,
                cancellationToken);

            stopwatch.Stop();
            await LogProcessingAsync(
                ProcessingStep.Content,
                $"[Recreate] [{normalizedPath}] Document regeneration completed: {docLabel} in {ProcessingLogFormatter.FormatDuration(stopwatch.Elapsed)} ({ProcessingLogFormatter.FormatContentSize(docStats.ContentLength)}, {docStats.SourceFileCount} source files)",
                cancellationToken);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            await LogProcessingAsync(
                ProcessingStep.Content,
                $"[Error] [{normalizedPath}] Document regeneration failed for {docLabel} after {ProcessingLogFormatter.FormatDuration(stopwatch.Elapsed)}: {ProcessingLogFormatter.FormatExceptionSummary(ex)}",
                cancellationToken);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task IncrementalUpdateAsync(
        RepositoryWorkspace workspace,
        BranchLanguage branchLanguage,
        string[] changedFiles,
        CancellationToken cancellationToken = default)
    {
        var shortPrev = ProcessingLogFormatter.ShortCommit(workspace.PreviousCommitId);
        var shortCurr = ProcessingLogFormatter.ShortCommit(workspace.CommitId);

        if (changedFiles.Length == 0)
        {
            _logger.LogInformation(
                "No changed files, skipping incremental update. Repository: {Org}/{Repo}, Language: {Language}",
                workspace.Organization, workspace.RepositoryName, branchLanguage.LanguageCode);
            await LogProcessingAsync(
                ProcessingStep.Content,
                $"[Skipped] [incremental] Skipping incremental update ({branchLanguage.LanguageCode}): no changed files since commit {shortPrev}",
                cancellationToken);
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "Starting incremental update. Repository: {Org}/{Repo}, Language: {Language}, ChangedFileCount: {Count}",
            workspace.Organization, workspace.RepositoryName, branchLanguage.LanguageCode, changedFiles.Length);

        await LogProcessingAsync(
            ProcessingStep.Content,
            $"Starting incremental wiki update ({branchLanguage.LanguageCode}): {changedFiles.Length} changed file(s) ({shortPrev}..{shortCurr}) - {ProcessingLogFormatter.FormatChangedFilesPreview(changedFiles)}",
            cancellationToken);

        if (changedFiles.Length <= 50)
        {
            _logger.LogDebug("Changed files: {ChangedFiles}", string.Join(", ", changedFiles));
        }
        else
        {
            _logger.LogDebug("Changed files (first 50): {ChangedFiles}... and {More} more",
                string.Join(", ", changedFiles.Take(50)), changedFiles.Length - 50);
        }

        try
        {
            // Drive incremental updates from DocFile.SourceFiles: only regenerate pages whose recorded sources changed.
            var catalogDocs = await (
                from catalog in _context.DocCatalogs.AsNoTracking()
                join doc in _context.DocFiles.AsNoTracking() on catalog.DocFileId equals doc.Id
                where catalog.BranchLanguageId == branchLanguage.Id &&
                      !catalog.IsDeleted &&
                      !doc.IsDeleted
                orderby catalog.Order
                select new { catalog.Path, catalog.Title, doc.SourceFiles }
            ).ToListAsync(cancellationToken);

            var affectedItems = FindAffectedCatalogItems(
                catalogDocs.Select(d => (d.Path, d.Title, (string?)d.SourceFiles)),
                changedFiles);

            if (affectedItems.Count == 0)
            {
                stopwatch.Stop();
                _logger.LogInformation(
                    "No wiki pages reference changed files ({Count} changed, {TotalPages} pages checked); skipping incremental regeneration.",
                    changedFiles.Length, catalogDocs.Count);

                await LogProcessingAsync(
                    ProcessingStep.Content,
                    $"[Skipped] [incremental] No wiki pages reference the {changedFiles.Length} changed file(s) ({catalogDocs.Count} page(s) checked); skipping regeneration",
                    cancellationToken);
                return;
            }

            var parallelCount = ResolveDocumentParallelism(_options);
            var maxPageAttempts = 1 + Math.Max(0, _options.PageRetries);
            _logger.LogInformation(
                "Incremental update matched {AffectedCount}/{TotalCount} pages via DocFile.SourceFiles (parallelism: {ParallelCount}).",
                affectedItems.Count, catalogDocs.Count, parallelCount);

            await LogProcessingAsync(
                ProcessingStep.Content,
                $"Found {affectedItems.Count} documents to generate (incremental: {affectedItems.Count}/{catalogDocs.Count} affected pages, parallelism: {parallelCount})",
                cancellationToken);

            var successCount = 0;
            var failCount = 0;
            var completedCount = 0;

            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelCount,
                CancellationToken = cancellationToken
            };

            await Parallel.ForEachAsync(affectedItems, parallelOptions, async (item, ct) =>
            {
                var docLabel = ProcessingLogFormatter.FormatDocLabel(item.Title, item.Path);
                var pageStopwatch = Stopwatch.StartNew();
                var succeeded = false;

                for (var attempt = 1; attempt <= maxPageAttempts; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    var generationTimeout = TimeSpan.FromMinutes(_options.DocumentGenerationTimeoutMinutes);
                    using var timeoutCts = new CancellationTokenSource(generationTimeout);
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

                    try
                    {
                        var stats = await GenerateDocumentContentAsync(
                            workspace,
                            branchLanguage,
                            item.Path,
                            item.Title,
                            linkedCts.Token);

                        Interlocked.Increment(ref successCount);
                        var done = Interlocked.Increment(ref completedCount);
                        succeeded = true;

                        await LogProcessingAsync(
                            ProcessingStep.Content,
                            $"Document completed ({done}/{affectedItems.Count}): {docLabel} in {ProcessingLogFormatter.FormatDuration(pageStopwatch.Elapsed)} ({ProcessingLogFormatter.FormatContentSize(stats.ContentLength)}, {stats.SourceFileCount} source files)",
                            ct);
                        break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (attempt < maxPageAttempts && IsTransientException(ex))
                    {
                        var delayMs = (int)Math.Min(
                            _options.PageRetryBaseDelayMs * Math.Pow(2, attempt - 1) + Random.Shared.Next(0, 500),
                            30_000);
                        await LogProcessingAsync(
                            ProcessingStep.Content,
                            $"[Retry] [{item.Path}] Incremental page regeneration failed for {docLabel} (attempt {attempt}/{maxPageAttempts}); retrying in {ProcessingLogFormatter.FormatDuration(TimeSpan.FromMilliseconds(delayMs))} - {ProcessingLogFormatter.FormatExceptionSummary(ex)}",
                            ct);
                        await Task.Delay(delayMs, ct);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failCount);
                        var done = Interlocked.Increment(ref completedCount);
                        _logger.LogError(ex,
                            "Incremental page regeneration failed. Path: {Path}, Title: {Title}",
                            item.Path, item.Title);
                        await LogProcessingAsync(
                            ProcessingStep.Content,
                            $"Document failed ({done}/{affectedItems.Count}): {docLabel} - {ProcessingLogFormatter.FormatExceptionSummary(ex)}",
                            ct);
                        break;
                    }
                }

                if (!succeeded && !ct.IsCancellationRequested)
                {
                    _logger.LogWarning("Incremental update did not succeed for page {Path}", item.Path);
                }
            });

            stopwatch.Stop();
            _logger.LogInformation(
                "Incremental update completed. Repository: {Org}/{Repo}, Language: {Language}, Updated: {Success}, Failed: {Failed}, Duration: {Duration}ms",
                workspace.Organization, workspace.RepositoryName, branchLanguage.LanguageCode,
                successCount, failCount, stopwatch.ElapsedMilliseconds);

            await LogProcessingAsync(
                ProcessingStep.Content,
                $"Incremental wiki update completed ({branchLanguage.LanguageCode}): {successCount} succeeded, {failCount} failed out of {affectedItems.Count} affected page(s) in {ProcessingLogFormatter.FormatDuration(stopwatch.Elapsed)}",
                cancellationToken);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex,
                "Incremental update failed. Repository: {Org}/{Repo}, Language: {Language}, Duration: {Duration}ms",
                workspace.Organization, workspace.RepositoryName, branchLanguage.LanguageCode, stopwatch.ElapsedMilliseconds);
            await LogProcessingAsync(
                ProcessingStep.Content,
                $"[Error] [incremental] Incremental wiki update failed ({branchLanguage.LanguageCode}) after {ProcessingLogFormatter.FormatDuration(stopwatch.Elapsed)}: {ProcessingLogFormatter.FormatExceptionSummary(ex)}",
                cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// Identifies catalog pages whose recorded <see cref="DocFile.SourceFiles"/> intersect with <paramref name="changedFiles"/>.
    /// </summary>
    public static List<(string Path, string Title)> FindAffectedCatalogItems(
        IEnumerable<(string Path, string Title, string? SourceFilesJson)> catalogDocs,
        IEnumerable<string> changedFiles)
    {
        static string NormalizeRepoPath(string path) =>
            path.Trim().Replace('\\', '/').TrimStart('.').TrimStart('/');

        var changedSet = new HashSet<string>(
            changedFiles
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(NormalizeRepoPath),
            StringComparer.OrdinalIgnoreCase);

        var affected = new List<(string Path, string Title)>();
        if (changedSet.Count == 0)
        {
            return affected;
        }

        foreach (var doc in catalogDocs)
        {
            var sources = ParseSourceFilesJson(doc.SourceFilesJson);
            if (sources.Any(s => changedSet.Contains(NormalizeRepoPath(s))))
            {
                affected.Add((doc.Path, doc.Title));
            }
        }

        return affected;
    }

    /// <summary>
    /// Generates content for a single catalog item.
    /// </summary>
    private async Task<(int ContentLength, int SourceFileCount)> GenerateDocumentContentAsync(
        RepositoryWorkspace workspace,
        BranchLanguage branchLanguage,
        string catalogPath,
        string catalogTitle,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var docLabel = ProcessingLogFormatter.FormatDocLabel(catalogTitle, catalogPath);
        _logger.LogInformation(
            "Starting document content generation. Path: {Path}, Title: {Title}, Language: {Language}",
            catalogPath, catalogTitle, branchLanguage.LanguageCode);

        // Create a new DbContext instance for this parallel task to ensure thread safety
        using var context = _contextFactory.CreateContext();

        try
        {
            // Build the base URL for file references
            var gitBaseUrl = BuildGitFileBaseUrl(workspace.GitUrl, workspace.BranchName);

            var prompt = await _promptPlugin.LoadPromptAsync(
                "content-generator",
                new Dictionary<string, string>
                {
                    ["repository_name"] = $"{workspace.Organization}/{workspace.RepositoryName}",
                    ["language"] = branchLanguage.LanguageCode,
                    ["catalog_path"] = catalogPath,
                    ["catalog_title"] = catalogTitle
                },
                cancellationToken);

            var gitTool = new GitTool(workspace.WorkingDirectory);
            var docTool = new DocTool(context, branchLanguage.Id, catalogPath, gitTool, _d2RenderService);
            var existedBefore = await docTool.ExistsAsync(cancellationToken);
            if (existedBefore)
            {
                await LogProcessingAsync(
                    ProcessingStep.Content,
                    $"[Recreate] [{catalogPath}] Existing content found for {docLabel}; regenerating document",
                    cancellationToken);
            }

            // Preload catalog-declared source files (or previously recorded DocFile.SourceFiles on regeneration)
            // up to ~60k tokens (~240k chars) directly into the prompt so the agent needs far fewer round-trips.
            var sourceHints = await ResolveSourceHintsAsync(context, branchLanguage.Id, catalogPath, cancellationToken);
            var (preloadedContent, preloadedCount) = sourceHints.Count > 0
                ? await gitTool.PreloadFilesAsync(sourceHints, maxTotalChars: 240_000, cancellationToken: cancellationToken)
                : (string.Empty, 0);

            if (preloadedCount > 0)
            {
                _logger.LogDebug(
                    "Preloaded {Count} source file(s) ({Chars} chars) into prompt for {Path}",
                    preloadedCount, preloadedContent.Length, catalogPath);
            }

            var tools = await BuildToolsAsync(
                gitTool.GetTools().Concat(docTool.GetTools()),
                cancellationToken);

            var preloadedSection = preloadedCount > 0
                ? $@"

## Preloaded Source Files ({preloadedCount} files)
The key source files for this page are already loaded below — do NOT re-read them unless you need truncated lines. Use `ReadFiles` (batch), `ReadFile`, or `Grep` only if you need additional files.

{preloadedContent}"
                : string.Empty;

            var userMessage = $@"Generate the Wiki document for catalog item ""{catalogTitle}"" (path: `{catalogPath}`).

## Runtime Context

- Repository: {workspace.Organization}/{workspace.RepositoryName}
- Git URL: {workspace.GitUrl}
- Branch: {workspace.BranchName}
- File Reference Base URL: {gitBaseUrl}
- Target Language: {branchLanguage.LanguageCode}
- Catalog Path: {catalogPath}
- Catalog Title: {catalogTitle}

Follow the system instructions: inspect any additional source files needed with `ReadFiles` (preferred for multiple files), `ReadFile`, `ListFiles`, or `Grep`.
When ready, **output the complete Markdown document directly as your final response** (you do not need to call `WriteDoc` — your final Markdown response will be saved automatically; calling `WriteDoc` also works).{preloadedSection}";

            var finalAnswer = await ExecuteAgentWithRetryAsync(
                _options.ContentModel,
                _options.GetContentRequestOptions(),
                prompt,
                userMessage,
                tools,
                $"DocumentContent:{catalogPath}",
                ProcessingStep.Content,
                cancellationToken,
                contextLabel: catalogPath,
                documentPath: catalogPath,
                preferFinalAnswer: true);

            if (!docTool.HasWritten)
            {
                var extractedMarkdown = ExtractFinalMarkdownDocument(finalAnswer);
                if (!string.IsNullOrWhiteSpace(extractedMarkdown))
                {
                    var writeResult = await docTool.WriteAsync(extractedMarkdown, cancellationToken);
                    if (writeResult.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Failed to save final Markdown response for '{catalogPath}': {writeResult}");
                    }

                    _logger.LogInformation(
                        "Saved document '{Path}' directly from model's final text response ({Length} chars).",
                        catalogPath, extractedMarkdown.Length);
                }
                else
                {
                    await LogProcessingAsync(
                        ProcessingStep.Content,
                        $"[Error] [{catalogPath}] Document not saved for {docLabel}: agent neither called WriteDoc nor produced a Markdown document",
                        cancellationToken);

                    throw new InvalidOperationException(
                        $"Agent completed without writing document '{catalogPath}' via WriteDoc or final Markdown response");
                }
            }

            var savedContent = await docTool.ReadAsync(cancellationToken);
            var contentLength = savedContent?.Length ?? 0;
            var sourceFileCount = gitTool.GetReadFiles().Count;

            stopwatch.Stop();
            _logger.LogInformation(
                "Document content generation completed. Path: {Path}, Title: {Title}, ContentLength: {ContentLength}, SourceFiles: {SourceFileCount}, Duration: {Duration}ms",
                catalogPath, catalogTitle, contentLength, sourceFileCount, stopwatch.ElapsedMilliseconds);

            return (contentLength, sourceFileCount);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex,
                "Document content generation failed. Path: {Path}, Title: {Title}, Duration: {Duration}ms",
                catalogPath, catalogTitle, stopwatch.ElapsedMilliseconds);
            throw;
        }
    }


    /// <summary>
    /// Combines base tools with configured Skill tools for wiki generation workflows.
    /// </summary>
    private async Task<AITool[]> BuildToolsAsync(
        IEnumerable<AITool> baseTools,
        CancellationToken cancellationToken)
    {
        var tools = baseTools.ToList();

        var enabledSkillIds = await GetEnabledSkillIdsAsync(cancellationToken);
        if (enabledSkillIds.Count == 0)
        {
            return tools.ToArray();
        }

        try
        {
            var skillTools = await _skillToolConverter.ConvertSkillConfigsToToolsAsync(
                enabledSkillIds,
                cancellationToken);

            if (skillTools.Count > 0)
            {
                tools.AddRange(skillTools);
                _logger.LogDebug("Added {SkillCount} skill tools to wiki generator", skillTools.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load skill tools for wiki generator");
        }

        return tools.ToArray();
    }

    private async Task<List<string>> GetEnabledSkillIdsAsync(CancellationToken cancellationToken)
    {
        using var context = _contextFactory.CreateContext();

        return await context.SkillConfigs
            .Where(s => s.IsActive && !s.IsDeleted)
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Name)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Resolves source file hints for preloading into a page prompt:
    /// prefers catalog-emitted sources, falling back to previously recorded DocFile.SourceFiles on regeneration.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ResolveSourceHintsAsync(
        IContext context,
        string branchLanguageId,
        string catalogPath,
        CancellationToken cancellationToken)
    {
        var cached = CatalogStorage.GetCachedSources(branchLanguageId, catalogPath);
        if (cached.Count > 0)
        {
            return cached;
        }

        var catalog = await context.DocCatalogs
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.BranchLanguageId == branchLanguageId &&
                                      c.Path == catalogPath &&
                                      !c.IsDeleted, cancellationToken);

        if (catalog == null || string.IsNullOrEmpty(catalog.DocFileId))
        {
            return Array.Empty<string>();
        }

        var sourceFilesJson = await context.DocFiles
            .AsNoTracking()
            .Where(d => d.Id == catalog.DocFileId && !d.IsDeleted)
            .Select(d => d.SourceFiles)
            .FirstOrDefaultAsync(cancellationToken);

        return ParseSourceFilesJson(sourceFilesJson);
    }

    /// <summary>
    /// Parses a serialized JSON array of source file paths from <see cref="DocFile.SourceFiles"/>.
    /// </summary>
    public static List<string> ParseSourceFilesJson(string? sourceFilesJson)
    {
        if (string.IsNullOrWhiteSpace(sourceFilesJson))
        {
            return new List<string>();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(sourceFilesJson);
            return parsed?
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList() ?? new List<string>();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Extracts a clean Markdown document from the model's final assistant text response.
    /// Strips &lt;think&gt; blocks and optional outer ```markdown fences, and rejects short non-document chatter.
    /// </summary>
    public static string? ExtractFinalMarkdownDocument(string? rawResponse)
    {
        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            return null;
        }

        var cleaned = RemoveThinkTags(rawResponse).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return null;
        }

        // Unwrap a single outer ```markdown ... ``` or ```md ... ``` code fence if present
        if (cleaned.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewLine = cleaned.IndexOf('\n');
            if (firstNewLine > 0 && cleaned.EndsWith("```", StringComparison.Ordinal))
            {
                var header = cleaned[3..firstNewLine].Trim().ToLowerInvariant();
                if (header is "" or "markdown" or "md")
                {
                    cleaned = cleaned[(firstNewLine + 1)..^3].Trim();
                }
            }
        }

        // Reject trivial one-liners or refusals that are clearly not a wiki page
        if (cleaned.Length < 100 || (!cleaned.Contains('#') && !cleaned.Contains('\n')))
        {
            return null;
        }

        return cleaned;
    }

    /// <summary>
    /// Extracts valid mind map / Mermaid lineage content from the model's final assistant text response
    /// when the model outputs the result directly instead of calling WriteMindMapAsync.
    /// </summary>
    public static string? ExtractFinalMindMapContent(string? rawResponse)
    {
        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            return null;
        }

        var normalized = MindMapTool.NormalizeMindMapContent(rawResponse);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        var hasD2 = normalized.Contains("```d2", StringComparison.OrdinalIgnoreCase);
        var hasMermaid = normalized.Contains("```mermaid", StringComparison.OrdinalIgnoreCase);
        var hasHeadings = normalized.Split('\n').Any(line => line.TrimStart().StartsWith('#'));

        if (!hasD2 && !hasMermaid && !hasHeadings)
        {
            return null;
        }

        return normalized;
    }

    /// <summary>
    /// Executes an AI agent with retry logic using exponential backoff.
    /// Returns the model's final assistant turn text (after the last tool call).
    /// </summary>
    private async Task<string> ExecuteAgentWithRetryAsync(
        string model,
        AiRequestOptions requestOptions,
        string systemPrompt,
        string userMessage,
        AITool[] tools,
        string operationName,
        ProcessingStep step,
        CancellationToken cancellationToken,
        string? contextLabel = null,
        string? documentPath = null,
        bool preferFinalAnswer = false)
    {
        var retryCount = 0;
        Exception? lastException = null;
        var contextPrefix = string.IsNullOrWhiteSpace(contextLabel)
            ? string.Empty
            : $"[{ProcessingLogFormatter.SanitizeSingleLine(contextLabel, 80)}] ";

        _logger.LogDebug(
            "Starting AI agent execution. Operation: {Operation}, Model: {Model}, ToolCount: {ToolCount}",
            operationName, model, tools.Length);

        while (retryCount < _options.MaxRetryAttempts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attemptStopwatch = Stopwatch.StartNew();

            try
            {
                _logger.LogDebug(
                    "AI agent attempt {Attempt}/{MaxAttempts}. Operation: {Operation}, Model: {Model}",
                    retryCount + 1, _options.MaxRetryAttempts, operationName, model);

                // Use streaming response; capture final assistant turn text without spamming console/DB logs per token
                var finalTurnBuilder = new StringBuilder();
                UsageDetails? usageDetails = null;
                var inputTokens = 0;
                var outputTokens = 0;
                var toolCallCount = 0;

                // Create chat options with the tools and observability callbacks
                var runOptions = new AgentRunOptions
                {
                    MaxRoundTrips = _options.MaxToolRoundTrips,
                    BudgetExhaustedReminder = preferFinalAnswer
                        ? "TOOL BUDGET EXHAUSTED: you have used all available tool round-trips for research. " +
                          "Do NOT call any more tools. Output the complete final Markdown document NOW directly in your response using the information you already have."
                        : new AgentRunOptions().BudgetExhaustedReminder,
                    ChatOptions = new ChatOptions()
                    {
                        ToolMode = ChatToolMode.Auto,
                        MaxOutputTokens = _options.MaxOutputTokens,
                        Tools = tools
                    },
                    OnToolInvokingAsync = async (evt, ct) =>
                    {
                        toolCallCount++;
                        // Reset final-turn text whenever a tool call occurs so intermediate narration
                        // is not mistaken for the final document response.
                        finalTurnBuilder.Clear();

                        var formattedCall = ProcessingLogFormatter.FormatToolCall(
                            evt.ToolName,
                            evt.Arguments,
                            contextLabel,
                            documentPath);

                        _logger.LogDebug(
                            "Tool call #{CallNumber} (round {Round}): {FormattedCall}. Operation: {Operation}",
                            evt.CallIndex, evt.RoundTrip, formattedCall, operationName);

                        await LogProcessingAsync(step, formattedCall, false, evt.ToolName, ct);
                    },
                    OnToolCompletedAsync = async (evt, ct) =>
                    {
                        string? errorDetail = null;
                        if (evt.Exception != null)
                        {
                            errorDetail = ProcessingLogFormatter.FormatExceptionSummary(evt.Exception, 160);
                        }
                        else if (ProcessingLogFormatter.TryExtractToolError(evt.ToolName, evt.Result, out var extracted))
                        {
                            errorDetail = extracted;
                        }
                        else if (evt.IsError)
                        {
                            errorDetail = ProcessingLogFormatter.SanitizeSingleLine(evt.Result, 160);
                        }

                        if (!string.IsNullOrEmpty(errorDetail))
                        {
                            var formattedError = ProcessingLogFormatter.FormatToolError(
                                evt.ToolName,
                                evt.Arguments,
                                errorDetail,
                                contextLabel,
                                documentPath);

                            _logger.LogWarning(
                                "Tool call #{CallNumber} failed ({Duration}ms): {FormattedError}. Operation: {Operation}",
                                evt.CallIndex, (long)evt.Duration.TotalMilliseconds, formattedError, operationName);

                            await LogProcessingAsync(step, formattedError, false, evt.ToolName, ct);
                        }
                    },
                    OnBudgetExhaustedAsync = async (maxRoundTrips, isWrapUpTurn, ct) =>
                    {
                        var budgetMessage = isWrapUpTurn
                            ? $"[Retry] {contextPrefix}Reached max tool round-trips ({maxRoundTrips}); running final wrap-up turn to save output"
                            : $"[Error] {contextPrefix}Stopped after reaching max tool round-trips ({maxRoundTrips}) without completing";

                        _logger.LogWarning("{BudgetMessage}. Operation: {Operation}", budgetMessage, operationName);
                        await LogProcessingAsync(step, budgetMessage, false, null, ct);
                    }
                };

                // Create the chat client with tools using the AgentFactory
                var (chatClient, aiTools) = _agentFactory.CreateChatClientWithTools(
                    model,
                    tools,
                    runOptions,
                    requestOptions);

                var systemRemind = preferFinalAnswer
                    ? """
                      <system-remind>
                      IMPORTANT REMINDERS:
                      1. Use `ReadFiles` (batch), `ReadFile`, `ListFiles`, and `Grep` only for files not already preloaded in the prompt.
                      2. All content must be based on actual source code from the repository. Do NOT fabricate or assume.
                      3. Output the complete Markdown document directly as your final response (it will be saved automatically; calling WriteDoc also works).
                      </system-remind>
                      """
                    : """
                      <system-remind>
                      IMPORTANT REMINDERS:
                      1. You MUST use the provided tools to complete the task. Do not just describe what you would do.
                      2. All content must be based on actual source code from the repository. Do NOT fabricate or assume.
                      3. After completing all tool calls, provide a brief summary of what was accomplished.
                      4. If you encounter errors, retry with adjusted parameters or report the issue.
                      5. Do NOT output the full document content in your response - write it using the tools instead.
                      </system-remind>
                      """;

                // Build the conversation with system prompt and user message
                var messages = new List<ChatMessage>
                {
                    new(ChatRole.System, systemPrompt),
                    new(ChatRole.User, new List<AIContent>()
                    {
                        new TextContent(userMessage),
                        new TextContent(systemRemind)
                    })
                };

                _logger.LogDebug("Starting streaming response. Operation: {Operation}", operationName);

                await foreach (var update in AgentRunner.RunStreamingAsync(chatClient, messages, runOptions, cancellationToken))
                {
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        finalTurnBuilder.Append(update.Text);
                    }

                    // Track token usage if available
                    var usage = update.Contents.OfType<UsageContent>().FirstOrDefault()?.Details;
                    if (usage != null)
                    {
                        usageDetails = usage;
                    }
                }

                attemptStopwatch.Stop();

                // Log usage statistics
                if (usageDetails != null)
                {
                    _logger.LogInformation(
                        "AI agent completed. Operation: {Operation}, Model: {Model}, InputTokens: {InputTokens}, OutputTokens: {OutputTokens}, TotalTokens: {TotalTokens}, ToolCalls: {ToolCalls}, Duration: {Duration}ms",
                        operationName, model,
                        usageDetails.InputTokenCount,
                        usageDetails.OutputTokenCount,
                        usageDetails.TotalTokenCount,
                        toolCallCount,
                        attemptStopwatch.ElapsedMilliseconds);
                }
                else if (inputTokens > 0 || outputTokens > 0)
                {
                    _logger.LogInformation(
                        "AI agent completed. Operation: {Operation}, Model: {Model}, InputTokens: {InputTokens}, OutputTokens: {OutputTokens}, TotalTokens: {TotalTokens}, ToolCalls: {ToolCalls}, Duration: {Duration}ms",
                        operationName, model,
                        inputTokens,
                        outputTokens,
                        inputTokens + outputTokens,
                        toolCallCount,
                        attemptStopwatch.ElapsedMilliseconds);
                }
                else
                {
                    _logger.LogInformation(
                        "AI agent completed. Operation: {Operation}, Model: {Model}, ToolCalls: {ToolCalls}, Duration: {Duration}ms (no usage data)",
                        operationName, model, toolCallCount, attemptStopwatch.ElapsedMilliseconds);
                }

                var recordedInputTokens = (int)(usageDetails?.InputTokenCount ?? inputTokens);
                var recordedOutputTokens = (int)(usageDetails?.OutputTokenCount ?? outputTokens);
                await RecordTokenUsageAsync(
                    recordedInputTokens,
                    recordedOutputTokens,
                    model,
                    operationName,
                    cancellationToken);

                var finalTurnText = finalTurnBuilder.ToString();
                _logger.LogDebug(
                    "Streaming response completed. Operation: {Operation}, FinalTurnLength: {Length}",
                    operationName, finalTurnText.Length);

                return finalTurnText;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && IsTransientException(ex))
            {
                attemptStopwatch.Stop();
                lastException = ex;
                retryCount++;
                var errorSummary = ProcessingLogFormatter.FormatExceptionSummary(ex);

                _logger.LogWarning(
                    ex,
                    "AI agent attempt {Attempt}/{MaxAttempts} failed with transient error. Operation: {Operation}, Model: {Model}, Duration: {Duration}ms, ErrorType: {ErrorType}",
                    retryCount, _options.MaxRetryAttempts, operationName, model, attemptStopwatch.ElapsedMilliseconds, ex.GetType().Name);

                if (retryCount < _options.MaxRetryAttempts)
                {
                    // Exponential backoff with jitter: base_delay * 2^(attempt-1) + random(0, 1000ms)
                    var exponentialDelay = _options.RetryDelayMs * Math.Pow(2, retryCount - 1);
                    var jitter = Random.Shared.Next(0, 1000);
                    var computedDelay = exponentialDelay + jitter;
                    var backoffReason = "exponential backoff";

                    // Rate-limit responses (e.g. Gemini 429 with RetryInfo) tell us how long to wait.
                    // Waiting less than that just burns an attempt, so honor it when present.
                    if (TryGetServerRetryDelay(ex, out var serverDelay))
                    {
                        computedDelay = Math.Max(computedDelay, serverDelay.TotalMilliseconds + jitter);
                        backoffReason = "server Retry-After";
                    }

                    var totalDelay = (int)Math.Min(computedDelay, 120000); // Cap at 120 seconds

                    _logger.LogInformation(
                        "Retrying AI agent in {Delay}ms ({BackoffReason}). Operation: {Operation}, Attempt: {NextAttempt}/{MaxAttempts}",
                        totalDelay, backoffReason, operationName, retryCount + 1, _options.MaxRetryAttempts);

                    await LogProcessingAsync(
                        step,
                        $"[Retry] {contextPrefix}AI request failed on attempt {retryCount}/{_options.MaxRetryAttempts} ({model}); waiting {ProcessingLogFormatter.FormatDuration(TimeSpan.FromMilliseconds(totalDelay))} ({backoffReason}) - {errorSummary}",
                        cancellationToken);

                    await Task.Delay(totalDelay, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Non-transient exception, don't retry
                attemptStopwatch.Stop();
                var errorSummary = ProcessingLogFormatter.FormatExceptionSummary(ex);
                _logger.LogError(
                    ex,
                    "AI agent failed with non-transient error. Operation: {Operation}, Model: {Model}, Duration: {Duration}ms, ErrorType: {ErrorType}",
                    operationName, model, attemptStopwatch.ElapsedMilliseconds, ex.GetType().Name);
                await LogProcessingAsync(
                    step,
                    $"[Error] {contextPrefix}AI request failed with non-retryable error ({model}): {errorSummary}",
                    cancellationToken);
                throw;
            }
        }

        _logger.LogError(
            lastException,
            "AI agent execution failed after all retry attempts. Operation: {Operation}, Model: {Model}, Attempts: {Attempts}",
            operationName, model, _options.MaxRetryAttempts);

        await LogProcessingAsync(
            step,
            $"[Error] {contextPrefix}AI request failed after {_options.MaxRetryAttempts} attempts ({model}): {(lastException != null ? ProcessingLogFormatter.FormatExceptionSummary(lastException) : "unknown error")}",
            cancellationToken);

        throw new InvalidOperationException(
            $"AI agent execution failed after {_options.MaxRetryAttempts} attempts for operation '{operationName}'",
            lastException);
    }

    /// <summary>
    /// Determines if an exception during page generation is transient/recoverable and should be retried.
    /// </summary>
    internal static bool IsRetryablePageFailure(Exception ex, CancellationToken callerToken = default)
    {
        if (callerToken.IsCancellationRequested)
        {
            return false;
        }

        // Per-page timeout cancels the linked token while callerToken stays uncancelled
        if (ex is OperationCanceledException && !callerToken.IsCancellationRequested)
        {
            return true;
        }

        return IsTransientException(ex);
    }

    private int ComputePageRetryDelayMs(int attemptNumber, Exception ex)
    {
        var baseDelay = Math.Max(100, _options.PageRetryBaseDelayMs);
        var exponentialDelay = baseDelay * Math.Pow(2, Math.Max(0, attemptNumber - 1));
        var jitter = Random.Shared.Next(0, Math.Max(250, baseDelay / 2));
        var computedDelay = exponentialDelay + jitter;

        if (TryGetServerRetryDelay(ex, out var serverDelay))
        {
            computedDelay = Math.Max(computedDelay, serverDelay.TotalMilliseconds + jitter);
        }

        return (int)Math.Min(computedDelay, 120000);
    }

    /// <summary>
    /// Determines if an exception is transient and should be retried
    /// (rate limits 429, 5xx errors, timeouts, network glitches, or malformed structured output).
    /// </summary>
    internal static bool IsTransientException(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is HttpRequestException httpEx)
            {
                if (!httpEx.StatusCode.HasValue)
                {
                    return true;
                }

                var code = (int)httpEx.StatusCode.Value;
                if (code == 429 || code >= 500)
                {
                    return true;
                }
            }

            // Network, timeout, IO, and malformed structured output exceptions
            if (current is TaskCanceledException
                or TimeoutException
                or System.Net.Http.HttpIOException
                or System.Text.Json.JsonException
                or System.Xml.XmlException)
            {
                return true;
            }

            // Check exception message for common transient / rate-limit / 5xx / malformed structured output patterns
            var message = current.Message.ToLowerInvariant();
            if (message.Contains("timeout") ||
                message.Contains("timed out") ||
                message.Contains("rate limit") ||
                message.Contains("rate-limit") ||
                message.Contains("quota") ||
                message.Contains("resource_exhausted") ||
                message.Contains("resource exhausted") ||
                message.Contains("overloaded") ||
                message.Contains("429") ||
                message.Contains("500") ||
                message.Contains("502") ||
                message.Contains("503") ||
                message.Contains("504") ||
                message.Contains("529") ||
                message.Contains("internal server error") ||
                message.Contains("bad gateway") ||
                message.Contains("gateway timeout") ||
                message.Contains("too many requests") ||
                message.Contains("service unavailable") ||
                message.Contains("temporarily unavailable") ||
                message.Contains("connection") ||
                message.Contains("network") ||
                message.Contains("response ended prematurely") ||
                message.Contains("malformed") ||
                message.Contains("invalid json") ||
                message.Contains("structured output") ||
                message.Contains("without writing document"))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly Regex RetryInSecondsRegex = new(@"retry in (\d+(?:\.\d+)?)\s*s", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RetryDelayFieldRegex = new(@"""retryDelay""\s*:\s*""(\d+(?:\.\d+)?)s""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Extracts a server-suggested retry delay from a rate-limit error, e.g. Gemini's
    /// "Please retry in 39.4s" text or the RetryInfo {"retryDelay":"39s"} detail.
    /// </summary>
    private static bool TryGetServerRetryDelay(Exception ex, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            var match = RetryDelayFieldRegex.Match(current.Message);
            if (!match.Success)
            {
                match = RetryInSecondsRegex.Match(current.Message);
            }

            if (match.Success && double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
            {
                delay = TimeSpan.FromSeconds(seconds);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Extracts all catalog paths and titles from the catalog JSON.
    /// Uses <see cref="StructuredOutputRepair"/> to recover from fenced or slightly malformed JSON.
    /// </summary>
    private static List<(string Path, string Title)> GetAllCatalogPaths(string catalogJson)
    {
        var result = new List<(string, string)>();

        if (StructuredOutputRepair.TryExtractAndParseJson<CatalogRoot>(
                catalogJson,
                out var root,
                out _,
                new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                    PropertyNameCaseInsensitive = true
                })
            && root?.Items != null)
        {
            CollectCatalogPaths(root.Items, result);
        }

        return result;
    }

    /// <summary>
    /// Recursively collects catalog paths and titles.
    /// Only collects leaf nodes (nodes without children) as parent nodes are just for categorization.
    /// </summary>
    private static void CollectCatalogPaths(
        List<CatalogItem> items,
        List<(string Path, string Title)> result)
    {
        foreach (var item in items)
        {
            if (item.Children.Count > 0)
            {
                // Parent node - only for categorization, recurse into children
                CollectCatalogPaths(item.Children, result);
            }
            else
            {
                // Leaf node - needs document generation
                result.Add((item.Path, item.Title));
            }
        }
    }

    /// <summary>
    /// Log a processing event.
    /// </summary>
    private async Task LogProcessingAsync(
        ProcessingStep step,
        string message,
        bool isAiOutput = false,
        string? toolName = null,
        CancellationToken cancellationToken = default)
    {
        var repositoryId = _currentRepositoryId.Value;
        if (string.IsNullOrEmpty(repositoryId))
        {
            return;
        }

        try
        {
            await _processingLogService.LogAsync(
                repositoryId,
                step,
                message,
                isAiOutput,
                toolName,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to log processing step");
        }
    }

    /// <summary>
    /// Log a processing event (simplified version).
    /// </summary>
    private Task LogProcessingAsync(ProcessingStep step, string message, CancellationToken cancellationToken)
    {
        return LogProcessingAsync(step, message, false, null, cancellationToken);
    }

    private async Task RecordTokenUsageAsync(
        int inputTokens,
        int outputTokens,
        string modelName,
        string operation,
        CancellationToken cancellationToken)
    {
        if (inputTokens <= 0 && outputTokens <= 0)
        {
            return;
        }

        try
        {
            using var context = _contextFactory.CreateContext();
            var usage = new TokenUsage
            {
                Id = Guid.NewGuid().ToString(),
                RepositoryId = _currentRepositoryId.Value,
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
                ModelName = modelName,
                Operation = operation,
                RecordedAt = DateTime.UtcNow
            };

            context.TokenUsages.Add(usage);
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record token usage. Operation: {Operation}", operation);
        }
    }

    /// <summary>
    /// Removes &lt;think&gt; tags and their content from text using compiled regex.
    /// </summary>
    private static string RemoveThinkTags(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        try
        {
            return ThinkTagRegex.Replace(text, string.Empty).Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            // If regex times out, return original text
            return text;
        }
    }

    /// <summary>
    /// Collects comprehensive repository context including directory structure, 
    /// project type detection, and README content.
    /// </summary>
    private async Task<RepositoryContext> CollectRepositoryContextAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            var context = new RepositoryContext();
            var rootDir = new DirectoryInfo(workingDirectory);
            
            var excludedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "node_modules", "bin", "obj", "dist", "build", ".git", ".svn", ".hg",
                ".idea", ".vscode", ".vs", "__pycache__", ".cache", "coverage",
                "packages", "vendor", ".next", ".nuxt", "target", "out", ".output"
            };

            // 1. Detect project type
            context.ProjectType = DetectProjectType(rootDir);
            
            // 2. Collect directory structure as tree data and serialize with Toon
            // Honor the repository's .gitignore and .deepwikiignore so ignored data/export folders
            // don't show up in the file tree fed to the catalog and mind map prompts.
            var ignoreRules = GitTool.LoadIgnoreRules(rootDir.FullName);
            var treeData = CollectDirectoryTreeData(rootDir, rootDir.FullName, ignoreRules, excludedDirs, maxDepth: _options.DirectoryTreeMaxDepth, currentDepth: 0);
            context.DirectoryTree = ToonSerializer.Serialize(treeData);
            
            // 3. Read README content (truncated if too long)
            context.ReadmeContent = ReadReadmeContent(rootDir, _options.ReadmeMaxLength);
            
            // 4. Collect key configuration files
            context.KeyFiles = CollectKeyFiles(rootDir, context.ProjectType);
            
            // 5. Identify entry points based on project type
            context.EntryPoints = IdentifyEntryPoints(rootDir, context.ProjectType);
            
            return context;
        }, cancellationToken);
    }

    /// <summary>
    /// Detects the project type based on configuration files present.
    /// </summary>
    private static string DetectProjectType(DirectoryInfo rootDir)
    {
        var types = new List<string>();
        
        // Check for various project types
        if (rootDir.GetFiles("*.csproj", SearchOption.AllDirectories).Any() ||
            rootDir.GetFiles("*.sln").Any())
            types.Add("dotnet");
            
        if (File.Exists(Path.Combine(rootDir.FullName, "package.json")))
        {
            var (packageJson, _) = GitTool.ReadTextWithFallback(Path.Combine(rootDir.FullName, "package.json"));
            if (packageJson.Contains("\"next\"") || packageJson.Contains("\"react\"") || 
                packageJson.Contains("\"vue\"") || packageJson.Contains("\"angular\""))
                types.Add("frontend");
            else
                types.Add("nodejs");
        }
        
        if (File.Exists(Path.Combine(rootDir.FullName, "pom.xml")) ||
            rootDir.GetFiles("build.gradle*").Any())
            types.Add("java");
            
        if (File.Exists(Path.Combine(rootDir.FullName, "go.mod")))
            types.Add("go");
            
        if (File.Exists(Path.Combine(rootDir.FullName, "Cargo.toml")))
            types.Add("rust");
            
        if (File.Exists(Path.Combine(rootDir.FullName, "requirements.txt")) ||
            File.Exists(Path.Combine(rootDir.FullName, "pyproject.toml")) ||
            File.Exists(Path.Combine(rootDir.FullName, "setup.py")))
            types.Add("python");

        if (types.Count == 0)
            return "unknown";
        if (types.Count > 1)
            return "fullstack:" + string.Join("+", types);
        return types[0];
    }

    /// <summary>
    /// Collects directory tree structure as a data object for Toon serialization.
    /// </summary>
    private static List<FileTreeNode> CollectDirectoryTreeData(
        DirectoryInfo dir,
        string rootPath,
        List<GitIgnoreRule> ignoreRules,
        HashSet<string> excludedDirs,
        int maxDepth,
        int currentDepth)
    {
        var result = new List<FileTreeNode>();
        if (currentDepth > maxDepth) return result;

        try
        {
            // Get directories
            foreach (var subDir in dir.GetDirectories().OrderBy(d => d.Name))
            {
                if (subDir.Name.StartsWith('.') || excludedDirs.Contains(subDir.Name))
                    continue;

                if (GitTool.IsIgnored(ignoreRules, Path.GetRelativePath(rootPath, subDir.FullName)))
                    continue;

                var node = new FileTreeNode
                {
                    Name = subDir.Name,
                    Type = "dir"
                };

                if (currentDepth < maxDepth)
                {
                    node.Children = CollectDirectoryTreeData(subDir, rootPath, ignoreRules, excludedDirs, maxDepth, currentDepth + 1);
                }

                result.Add(node);
            }

            // Get files (only at depth 0 and 1 to reduce noise)
            if (currentDepth <= 1)
            {
                foreach (var file in dir.GetFiles().OrderBy(f => f.Name))
                {
                    if (file.Name.StartsWith('.'))
                        continue;

                    if (GitTool.IsIgnored(ignoreRules, Path.GetRelativePath(rootPath, file.FullName)))
                        continue;

                    result.Add(new FileTreeNode
                    {
                        Name = file.Name,
                        Type = "file"
                    });
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Skip inaccessible directories
        }

        return result;
    }

    /// <summary>
    /// Represents a node in the file tree structure.
    /// </summary>
    private class FileTreeNode
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "file"; // "file" or "dir"
        public List<FileTreeNode>? Children { get; set; }
    }

    /// <summary>
    /// Reads README content, truncated if too long.
    /// </summary>
    private static string ReadReadmeContent(DirectoryInfo rootDir, int maxLength)
    {
        var readmeNames = new[] { "README.md", "README.MD", "readme.md", "README.rst", "README.txt", "README" };

        foreach (var name in readmeNames)
        {
            var path = Path.Combine(rootDir.FullName, name);
            if (File.Exists(path))
            {
                try
                {
                    var (content, _) = GitTool.ReadTextWithFallback(path);
                    // Truncate if too long
                    if (content.Length > maxLength)
                    {
                        content = content[..maxLength] + "\n\n[... README truncated for brevity ...]";
                    }
                    return content;
                }
                catch
                {
                    return "[Unable to read README]";
                }
            }
        }
        return "[No README found]";
    }

    /// <summary>
    /// Collects key configuration files based on project type.
    /// </summary>
    private static List<string> CollectKeyFiles(DirectoryInfo rootDir, string projectType)
    {
        var keyFiles = new List<string>();
        var commonFiles = new[] 
        { 
            "package.json", "tsconfig.json", "docker-compose.yml", "Dockerfile",
            "Makefile", ".env.example", "appsettings.json"
        };
        
        foreach (var file in commonFiles)
        {
            if (File.Exists(Path.Combine(rootDir.FullName, file)))
                keyFiles.Add(file);
        }
        
        // Add project-specific files
        if (projectType.Contains("dotnet"))
        {
            keyFiles.AddRange(rootDir.GetFiles("*.sln").Select(f => f.Name));
            keyFiles.AddRange(rootDir.GetFiles("*.csproj", SearchOption.TopDirectoryOnly).Select(f => f.Name));
        }
        
        if (projectType.Contains("java"))
        {
            if (File.Exists(Path.Combine(rootDir.FullName, "pom.xml")))
                keyFiles.Add("pom.xml");
        }
        
        if (projectType.Contains("go"))
        {
            keyFiles.Add("go.mod");
        }
        
        if (projectType.Contains("python"))
        {
            var pyFiles = new[] { "requirements.txt", "pyproject.toml", "setup.py" };
            keyFiles.AddRange(pyFiles.Where(f => File.Exists(Path.Combine(rootDir.FullName, f))));
        }
        
        return keyFiles.Distinct().ToList();
    }

    /// <summary>
    /// Identifies likely entry point files based on project type.
    /// </summary>
    private static List<string> IdentifyEntryPoints(DirectoryInfo rootDir, string projectType)
    {
        var entryPoints = new List<string>();
        
        if (projectType.Contains("dotnet"))
        {
            // Find Program.cs, Startup.cs
            var dotnetEntries = new[] { "Program.cs", "Startup.cs" };
            foreach (var entry in dotnetEntries)
            {
                var files = rootDir.GetFiles(entry, SearchOption.AllDirectories)
                    .Where(f => !f.FullName.Contains("bin") && !f.FullName.Contains("obj"))
                    .Take(3);
                entryPoints.AddRange(files.Select(f => Path.GetRelativePath(rootDir.FullName, f.FullName).Replace('\\', '/')));
            }
        }
        
        if (projectType.Contains("frontend") || projectType.Contains("nodejs"))
        {
            // Find index.tsx, App.tsx, main.ts, etc.
            var frontendEntries = new[] { "index.tsx", "index.ts", "App.tsx", "App.vue", "main.ts", "main.tsx" };
            foreach (var entry in frontendEntries)
            {
                var files = rootDir.GetFiles(entry, SearchOption.AllDirectories)
                    .Where(f => !f.FullName.Contains("node_modules"))
                    .Take(2);
                entryPoints.AddRange(files.Select(f => Path.GetRelativePath(rootDir.FullName, f.FullName).Replace('\\', '/')));
            }
        }
        
        if (projectType.Contains("python"))
        {
            var pyEntries = new[] { "main.py", "app.py", "manage.py", "__main__.py" };
            foreach (var entry in pyEntries)
            {
                var files = rootDir.GetFiles(entry, SearchOption.AllDirectories).Take(2);
                entryPoints.AddRange(files.Select(f => Path.GetRelativePath(rootDir.FullName, f.FullName).Replace('\\', '/')));
            }
        }
        
        if (projectType.Contains("go"))
        {
            var files = rootDir.GetFiles("main.go", SearchOption.AllDirectories).Take(3);
            entryPoints.AddRange(files.Select(f => Path.GetRelativePath(rootDir.FullName, f.FullName).Replace('\\', '/')));
        }
        
        return entryPoints.Distinct().Take(10).ToList();
    }

    /// <summary>
    /// Repository context information for catalog generation.
    /// </summary>
    private class RepositoryContext
    {
        public string ProjectType { get; set; } = "unknown";
        public string DirectoryTree { get; set; } = "";
        public string ReadmeContent { get; set; } = "";
        public List<string> KeyFiles { get; set; } = new();
        public List<string> EntryPoints { get; set; } = new();
    }

    /// <summary>
    /// Builds the base URL for file references in the repository.
    /// Supports GitHub, GitLab, Gitee, Bitbucket, and Azure DevOps URL formats.
    /// </summary>
    /// <param name="gitUrl">The Git repository URL (can be HTTPS or SSH format)</param>
    /// <param name="branchName">The branch name</param>
    /// <returns>The base URL for file references</returns>
    private static string BuildGitFileBaseUrl(string gitUrl, string branchName)
    {
        if (string.IsNullOrEmpty(gitUrl))
        {
            return string.Empty;
        }

        // Normalize the URL - remove .git suffix and convert SSH to HTTPS format
        var normalizedUrl = gitUrl
            .Replace(".git", "")
            .Trim();

        // Convert SSH format to HTTPS format
        // git@github.com:owner/repo -> https://github.com/owner/repo
        if (normalizedUrl.StartsWith("git@"))
        {
            normalizedUrl = normalizedUrl
                .Replace("git@", "https://")
                .Replace(":", "/");
        }

        // Remove trailing slash if present
        normalizedUrl = normalizedUrl.TrimEnd('/');

        // Determine the platform and build appropriate URL
        if (normalizedUrl.Contains("github.com"))
        {
            // GitHub: https://github.com/owner/repo/blob/branch/path
            return $"{normalizedUrl}/blob/{branchName}";
        }
        else if (normalizedUrl.Contains("gitlab.com") || normalizedUrl.Contains("gitlab"))
        {
            // GitLab: https://gitlab.com/owner/repo/-/blob/branch/path
            return $"{normalizedUrl}/-/blob/{branchName}";
        }
        else if (normalizedUrl.Contains("gitee.com"))
        {
            // Gitee: https://gitee.com/owner/repo/blob/branch/path
            return $"{normalizedUrl}/blob/{branchName}";
        }
        else if (normalizedUrl.Contains("bitbucket.org"))
        {
            // Bitbucket: https://bitbucket.org/owner/repo/src/branch/path
            return $"{normalizedUrl}/src/{branchName}";
        }
        else if (normalizedUrl.Contains("dev.azure.com") || normalizedUrl.Contains("visualstudio.com"))
        {
            // Azure DevOps: https://dev.azure.com/org/project/_git/repo?path=/path&version=GBbranch
            // Simplified format for file links
            return $"{normalizedUrl}?version=GB{branchName}&path=";
        }
        else
        {
            // Default: assume GitHub-like format
            return $"{normalizedUrl}/blob/{branchName}";
        }
    }
}
