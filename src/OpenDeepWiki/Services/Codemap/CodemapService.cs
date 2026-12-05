using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LibGit2Sharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenDeepWiki.Agents;
using OpenDeepWiki.Agents.Tools;
using OpenDeepWiki.EFCore;
using OpenDeepWiki.Services.Repositories;
using OpenDeepWiki.Services.Wiki;
using GitRepository = LibGit2Sharp.Repository;

namespace OpenDeepWiki.Services.Codemap;

/// <summary>
/// Abstraction over <see cref="AgentFactory"/> so <see cref="CodemapService"/> can be unit-tested
/// without invoking external LLM endpoints.
/// </summary>
public interface ICodemapClientFactory
{
    IChatClient CreateToolClient(
        string model,
        AITool[] tools,
        AgentRunOptions runOptions,
        AiRequestOptions requestOptions);

    IChatClient CreateSimpleClient(
        string model,
        int maxTokens,
        AiRequestOptions requestOptions);
}

/// <summary>
/// Default <see cref="ICodemapClientFactory"/> backed by <see cref="AgentFactory"/>.
/// </summary>
public sealed class AgentFactoryCodemapClientFactory(AgentFactory agentFactory) : ICodemapClientFactory
{
    public IChatClient CreateToolClient(
        string model,
        AITool[] tools,
        AgentRunOptions runOptions,
        AiRequestOptions requestOptions)
    {
        var (client, _) = agentFactory.CreateChatClientWithTools(model, tools, runOptions, requestOptions);
        return client;
    }

    public IChatClient CreateSimpleClient(
        string model,
        int maxTokens,
        AiRequestOptions requestOptions)
    {
        return agentFactory.CreateSimpleChatClient(model, maxTokens, requestOptions);
    }
}

/// <summary>
/// Service providing safe repository file viewing and two-stage streaming codemap generation.
/// </summary>
public interface ICodemapService
{
    Task<RepoFileResponse> ReadRepoFileAsync(
        string owner,
        string repo,
        string relativePath,
        string? branch = null,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<CodemapStreamEvent> GenerateCodemapStreamAsync(
        string owner,
        string repo,
        CodemapRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Implements repository working-directory resolution, safe file reading for the in-app CodeViewer,
/// and the two-stage codemap generation pipeline:
///   1. analyzing       — discover relevant files via GitTool
///   2. initial_codemap — Stage 1 LLM call (with GitTool + StructuredOutputRepair retries) -> grounded skeleton
///   3. diagrams        — Stage 2 LLM call enriching each section with prose guide &amp; Mermaid diagram
/// </summary>
public sealed class CodemapService : ICodemapService
{
    private const int Stage1MaxAttempts = 3;
    private const int Stage2MaxAttempts = 2;
    private const int Stage1MaxToolRoundTrips = 15;
    private const int MaxFileTreeEntries = 200;
    private const int MaxPreseedGrepFiles = 12;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "that", "this", "from", "how", "does", "what",
        "where", "when", "why", "who", "are", "was", "were", "can", "could", "should",
        "would", "into", "about", "using", "used", "work", "works", "code", "file",
        "files", "repo", "repository", "trace", "show", "explain", "guide", "end"
    };

    private readonly IContext _context;
    private readonly IRepositoryAnalyzer _repositoryAnalyzer;
    private readonly RepositoryAnalyzerOptions _analyzerOptions;
    private readonly WikiGeneratorOptions _wikiOptions;
    private readonly ICodemapClientFactory _clientFactory;
    private readonly ILogger<CodemapService> _logger;

    public CodemapService(
        IContext context,
        IRepositoryAnalyzer repositoryAnalyzer,
        IOptions<RepositoryAnalyzerOptions> analyzerOptions,
        IOptions<WikiGeneratorOptions> wikiOptions,
        ICodemapClientFactory clientFactory,
        ILogger<CodemapService> logger)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _repositoryAnalyzer = repositoryAnalyzer ?? throw new ArgumentNullException(nameof(repositoryAnalyzer));
        _analyzerOptions = analyzerOptions?.Value ?? throw new ArgumentNullException(nameof(analyzerOptions));
        _wikiOptions = wikiOptions?.Value ?? throw new ArgumentNullException(nameof(wikiOptions));
        _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<RepoFileResponse> ReadRepoFileAsync(
        string owner,
        string repo,
        string relativePath,
        string? branch = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("Query parameter 'path' is required.", nameof(relativePath));
        }

        var workingDirectory = await ResolveRepositoryDirectoryAsync(owner, repo, branch, allowClone: false, cancellationToken);
        if (workingDirectory is null)
        {
            throw new DirectoryNotFoundException($"Repository '{owner}/{repo}' was not found on disk.");
        }

        // If an explicit branch was requested on a Git repo that is currently on a different branch,
        // read safely from the git object database without mutating the shared working tree.
        if (!string.IsNullOrWhiteSpace(branch) && TryReadFileFromGitBranch(workingDirectory, branch, relativePath, out var branchFile))
        {
            return branchFile!;
        }

        var gitTool = new GitTool(workingDirectory);
        var result = await gitTool.ReadFullFileSafeAsync(relativePath, cancellationToken);

        return new RepoFileResponse
        {
            Path = result.Path,
            Content = result.Content,
            Encoding = result.Encoding,
            LineCount = result.LineCount
        };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<CodemapStreamEvent> GenerateCodemapStreamAsync(
        string owner,
        string repo,
        CodemapRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Question))
        {
            yield return CodemapStreamEvent.ErrorEvent("Question cannot be empty.");
            yield break;
        }

        var language = string.IsNullOrWhiteSpace(request.Language) ? "en" : request.Language.Trim();

        // ---- Phase 1: Analyzing repository files ----
        yield return CodemapStreamEvent.PhaseEvent("analyzing", "active");

        string? workingDirectory = null;
        string? resolveError = null;
        try
        {
            workingDirectory = await ResolveRepositoryDirectoryAsync(
                owner, repo, request.Branch, allowClone: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to resolve repository workspace for {Owner}/{Repo}", owner, repo);
            resolveError = $"Failed to resolve repository '{owner}/{repo}': {ex.Message}";
        }

        if (resolveError is not null)
        {
            yield return CodemapStreamEvent.ErrorEvent(resolveError);
            yield break;
        }

        if (workingDirectory is null)
        {
            yield return CodemapStreamEvent.ErrorEvent($"Repository '{owner}/{repo}' not found on disk.");
            yield break;
        }

        var gitTool = new GitTool(workingDirectory);
        string? analysisContext = null;
        string? analyzeError = null;
        try
        {
            analysisContext = await BuildInitialAnalysisContextAsync(gitTool, request.Question, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to analyze files for {Owner}/{Repo}", owner, repo);
            analyzeError = $"Failed to analyze repository files: {ex.Message}";
        }

        if (analyzeError is not null || analysisContext is null)
        {
            yield return CodemapStreamEvent.ErrorEvent(analyzeError ?? "Failed to analyze repository files.");
            yield break;
        }

        yield return CodemapStreamEvent.PhaseEvent("analyzing", "done");

        // Resolve LLM configuration
        var (model, aiOptions) = await ResolveModelConfigAsync(cancellationToken);

        // ---- Phase 2: Stage 1 — Initial codemap skeleton ----
        yield return CodemapStreamEvent.PhaseEvent("initial_codemap", "active");

        CodemapData? skeleton = null;
        string? stage1Error = null;
        try
        {
            skeleton = await GenerateSkeletonWithRetriesAsync(
                owner,
                repo,
                request.Question,
                language,
                analysisContext,
                gitTool,
                workingDirectory,
                model,
                aiOptions,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stage1Error = ex.Message;
            _logger.LogError(ex, "Codemap Stage 1 skeleton generation failed for {Owner}/{Repo}", owner, repo);
        }

        if (skeleton is null)
        {
            yield return CodemapStreamEvent.ErrorEvent(
                stage1Error ?? "Failed to generate initial codemap skeleton.");
            yield break;
        }

        yield return CodemapStreamEvent.CodemapEvent(skeleton);
        yield return CodemapStreamEvent.PhaseEvent("initial_codemap", "done");

        // ---- Phase 3: Stage 2 — Diagrams and prose guides ----
        yield return CodemapStreamEvent.PhaseEvent("diagrams", "active");

        CodemapData? enriched = null;
        try
        {
            enriched = await EnrichCodemapWithRetriesAsync(
                owner,
                repo,
                request.Question,
                language,
                skeleton,
                model,
                aiOptions,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Non-fatal degradation: keep the valid grounded Stage 1 skeleton
            _logger.LogWarning(ex,
                "Codemap Stage 2 enrichment failed for {Owner}/{Repo}; keeping Stage 1 skeleton",
                owner, repo);
        }

        if (enriched is not null)
        {
            yield return CodemapStreamEvent.CodemapEvent(enriched);
        }

        yield return CodemapStreamEvent.PhaseEvent("diagrams", "done");
        yield return CodemapStreamEvent.DoneEvent();
    }

    /// <summary>
    /// Resolves the local filesystem directory for a repository (supporting local path repos and cloned Git repos).
    /// </summary>
    internal async Task<string?> ResolveRepositoryDirectoryAsync(
        string owner,
        string repo,
        string? branch,
        bool allowClone,
        CancellationToken cancellationToken)
    {
        var repository = await _context.Repositories
            .AsNoTracking()
            .FirstOrDefaultAsync(
                r => !r.IsDeleted && r.OrgName == owner && r.RepoName == repo,
                cancellationToken);

        if (repository is null)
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

        if (repository is not null)
        {
            // 1. Local directory repository (e.g. /path/to/repo or file:///path/to/repo)
            var localPath = ExtractLocalDirectoryPath(repository.GitUrl);
            if (localPath is not null && Directory.Exists(localPath))
            {
                return Path.GetFullPath(localPath);
            }

            // 2. Standard cloned working directory on disk
            var clonedPath = GetClonedWorkingDirectory(repository.OrgName, repository.RepoName);
            if (Directory.Exists(clonedPath))
            {
                return Path.GetFullPath(clonedPath);
            }

            // 3. Optionally prepare workspace via RepositoryAnalyzer for remote repos not yet cloned
            if (allowClone && !string.IsNullOrWhiteSpace(repository.GitUrl))
            {
                var targetBranch = branch;
                if (string.IsNullOrWhiteSpace(targetBranch))
                {
                    targetBranch = await _context.RepositoryBranches
                        .AsNoTracking()
                        .Where(b => b.RepositoryId == repository.Id)
                        .OrderBy(b => b.CreatedAt)
                        .Select(b => b.BranchName)
                        .FirstOrDefaultAsync(cancellationToken) ?? "main";
                }

                var workspace = await _repositoryAnalyzer.PrepareWorkspaceAsync(
                    repository, targetBranch, previousCommitId: null, cancellationToken);
                if (Directory.Exists(workspace.WorkingDirectory))
                {
                    return Path.GetFullPath(workspace.WorkingDirectory);
                }
            }
        }

        // Fallback: check cloned directory directly by owner/repo parameters
        var fallbackPath = GetClonedWorkingDirectory(owner, repo);
        return Directory.Exists(fallbackPath) ? Path.GetFullPath(fallbackPath) : null;
    }

    private string GetClonedWorkingDirectory(string org, string repo)
    {
        var safeOrg = SanitizePathComponent(org);
        var safeRepo = SanitizePathComponent(repo);
        return Path.Combine(_analyzerOptions.RepositoriesDirectory, safeOrg, safeRepo, "tree");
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

    private static string? ExtractLocalDirectoryPath(string? gitUrl)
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
    /// Reads a file from a specific Git branch's commit tree without checking out or mutating the working directory.
    /// Returns false if the directory is not a Git repository, or if the requested branch already matches HEAD.
    /// </summary>
    private bool TryReadFileFromGitBranch(
        string workingDirectory,
        string branchName,
        string relativePath,
        out RepoFileResponse? response)
    {
        response = null;
        if (!Directory.Exists(Path.Combine(workingDirectory, ".git")))
        {
            return false;
        }

        // Validate path safety first using strict traversal checks (same rules as GitTool)
        var trimmed = relativePath.Trim();
        if (trimmed.Contains('\0') || trimmed.StartsWith('/') || trimmed.StartsWith('\\') || Path.IsPathRooted(trimmed))
        {
            throw new ArgumentException($"Access denied. Path '{relativePath}' must be relative to the repository root.", nameof(relativePath));
        }

        if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            throw new ArgumentException($"Access denied. Path '{relativePath}' must be relative to the repository root.", nameof(relativePath));
        }

        var segments = trimmed.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".."))
        {
            throw new ArgumentException($"Access denied. Path traversal ('..') is not allowed in '{relativePath}'.", nameof(relativePath));
        }

        var normalized = string.Join('/', segments.Where(s => s != "."));
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("Relative path cannot be empty.", nameof(relativePath));
        }

        try
        {
            using var gitRepo = new GitRepository(workingDirectory);
            if (string.Equals(gitRepo.Head?.FriendlyName, branchName, StringComparison.OrdinalIgnoreCase))
            {
                return false; // HEAD already matches requested branch; read via GitTool directly
            }

            var targetBranch = gitRepo.Branches[branchName]
                ?? gitRepo.Branches[$"origin/{branchName}"];
            if (targetBranch?.Tip is null)
            {
                return false; // Unknown branch -> fall back to working directory
            }

            var entry = targetBranch.Tip[normalized];
            if (entry?.Target is not Blob blob)
            {
                throw new FileNotFoundException($"File '{normalized}' not found in branch '{branchName}'.", normalized);
            }

            if (blob.IsBinary)
            {
                throw new NotSupportedException($"Binary file '{normalized}' cannot be displayed as text.");
            }

            using var stream = blob.GetContentStream();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();

            var (content, encoding) = GitTool.DecodeBytesWithFallback(bytes);
            var lineCount = CountLines(content);

            response = new RepoFileResponse
            {
                Path = normalized,
                Content = content,
                Encoding = encoding,
                LineCount = lineCount
            };
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or NotSupportedException or ArgumentException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read '{Path}' from git branch '{Branch}'; falling back to working tree", relativePath, branchName);
            return false;
        }
    }

    private async Task<string> BuildInitialAnalysisContextAsync(
        GitTool gitTool,
        string question,
        CancellationToken cancellationToken)
    {
        var files = await gitTool.ListFilesAsync(null, MaxFileTreeEntries, cancellationToken);
        var sb = new StringBuilder();
        sb.AppendLine("## Repository File Tree (partial)");
        foreach (var file in files)
        {
            sb.Append("- ").AppendLine(file);
        }

        // Extract top keywords from the question and pre-run a lightweight Grep to surface candidate files
        var keywords = ExtractKeywords(question);
        if (keywords.Count > 0)
        {
            var grepPattern = string.Join("|", keywords.Select(Regex.Escape));
            var matches = await gitTool.GrepAsync(
                grepPattern,
                glob: null,
                caseSensitive: false,
                contextLines: 1,
                maxResults: 25,
                cancellationToken: cancellationToken);

            var validMatches = matches
                .Where(m => !string.Equals(m.FilePath, "ERROR", StringComparison.OrdinalIgnoreCase))
                .GroupBy(m => m.FilePath, StringComparer.OrdinalIgnoreCase)
                .Take(MaxPreseedGrepFiles)
                .ToList();

            if (validMatches.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Initial Keyword Matches");
                foreach (var group in validMatches)
                {
                    sb.AppendLine($"### {group.Key}");
                    foreach (var match in group.Take(3))
                    {
                        sb.AppendLine($"- L{match.LineNumber}: {match.LineContent}");
                    }
                }
            }
        }

        return sb.ToString();
    }

    private static List<string> ExtractKeywords(string question)
    {
        return Regex.Matches(question, @"[A-Za-z_][A-Za-z0-9_\-]{2,}")
            .Select(m => m.Value)
            .Where(w => !StopWords.Contains(w))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(w => w.Length)
            .Take(5)
            .ToList();
    }

    private async Task<(string Model, AiRequestOptions Options)> ResolveModelConfigAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            var dbModel = await _context.ModelConfigs
                .AsNoTracking()
                .Where(m => m.IsActive && !m.IsDeleted)
                .OrderByDescending(m => m.IsDefault)
                .ThenBy(m => m.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);

            if (dbModel is not null && !string.IsNullOrWhiteSpace(dbModel.ModelId))
            {
                AiRequestType? requestType = null;
                if (!string.IsNullOrWhiteSpace(dbModel.Provider) &&
                    Enum.TryParse<AiRequestType>(dbModel.Provider, ignoreCase: true, out var parsed))
                {
                    requestType = parsed;
                }

                return (dbModel.ModelId, new AiRequestOptions
                {
                    ApiKey = dbModel.ApiKey,
                    Endpoint = dbModel.Endpoint,
                    RequestType = requestType
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not query ModelConfigs; falling back to WikiGeneratorOptions");
        }

        var contentOptions = _wikiOptions.GetContentRequestOptions();
        if (contentOptions.RequestType.HasValue || !string.IsNullOrWhiteSpace(contentOptions.ApiKey))
        {
            var model = !string.IsNullOrWhiteSpace(_wikiOptions.ContentModel)
                ? _wikiOptions.ContentModel
                : _wikiOptions.CatalogModel;

            return (model, contentOptions);
        }

        // Fall back to AiRequestOptions / CHAT_* env vars if WikiGeneratorOptions has no provider/key
        var resolvedAi = AgentFactory.ResolveOptions(null, allowEnvironmentFallback: true);
        var fallbackModel = AgentFactory.ResolveModel(
            Environment.GetEnvironmentVariable("CHAT_MODEL"),
            resolvedAi.RequestType ?? AiRequestType.OpenAI);
        if (string.IsNullOrWhiteSpace(fallbackModel))
        {
            fallbackModel = !string.IsNullOrWhiteSpace(_wikiOptions.ContentModel)
                ? _wikiOptions.ContentModel
                : _wikiOptions.CatalogModel;
        }

        return (fallbackModel, resolvedAi);
    }

    private async Task<CodemapData> GenerateSkeletonWithRetriesAsync(
        string owner,
        string repo,
        string question,
        string language,
        string analysisContext,
        GitTool gitTool,
        string workingDirectory,
        string model,
        AiRequestOptions aiOptions,
        CancellationToken cancellationToken)
    {
        var systemPrompt = BuildStage1SystemPrompt(owner, repo, language);
        var baseUserPrompt = BuildStage1UserPrompt(question, analysisContext);
        var tools = gitTool.GetTools().ToArray();

        Exception? lastException = null;

        for (var attempt = 1; attempt <= Stage1MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var runOptions = new AgentRunOptions
            {
                MaxRoundTrips = Stage1MaxToolRoundTrips,
                BudgetExhaustedReminder =
                    "TOOL BUDGET EXHAUSTED: Do NOT call any more tools. Output ONLY the final codemap JSON object right now with no markdown fences and no commentary.",
                ChatOptions = new ChatOptions
                {
                    Tools = tools,
                    ToolMode = ChatToolMode.Auto,
                    MaxOutputTokens = Math.Min(_wikiOptions.MaxOutputTokens, 16384)
                }
            };

            var chatClient = _clientFactory.CreateToolClient(model, tools, runOptions, aiOptions);
            var userPrompt = attempt == 1
                ? baseUserPrompt
                : baseUserPrompt +
                  $"\n\n[Retry {attempt}/{Stage1MaxAttempts}: Previous response was not valid JSON ({lastException?.Message}). Output ONLY a single valid JSON object matching the exact schema.]";

            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, systemPrompt),
                new(ChatRole.User, userPrompt)
            };

            try
            {
                var raw = await CollectAgentResponseTextAsync(chatClient, messages, runOptions, cancellationToken);
                var parsed = ParseAndNormalizeCodemap(raw);
                if (parsed.Sections.Count == 0)
                {
                    throw new JsonException("Codemap JSON contained no sections.");
                }

                GroundCitations(parsed, workingDirectory);
                return parsed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastException = ex;
                _logger.LogWarning(ex,
                    "Codemap Stage 1 attempt {Attempt}/{MaxAttempts} failed for {Owner}/{Repo}",
                    attempt, Stage1MaxAttempts, owner, repo);
            }
        }

        throw new InvalidOperationException(
            $"Failed to produce valid codemap JSON after {Stage1MaxAttempts} attempts: {lastException?.Message}",
            lastException);
    }

    private async Task<CodemapData> EnrichCodemapWithRetriesAsync(
        string owner,
        string repo,
        string question,
        string language,
        CodemapData skeleton,
        string model,
        AiRequestOptions aiOptions,
        CancellationToken cancellationToken)
    {
        var systemPrompt = BuildStage2SystemPrompt(owner, repo, language);
        var skeletonJson = JsonSerializer.Serialize(skeleton, SerializerOptions);
        var baseUserPrompt =
            $"User question: {question}\n\n<SKELETON>\n{skeletonJson}\n</SKELETON>\n\n" +
            "Return ONLY a single JSON object containing the enriched `guide` and `d2` fields for every section.";

        Exception? lastException = null;

        for (var attempt = 1; attempt <= Stage2MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var chatClient = _clientFactory.CreateSimpleClient(
                model,
                Math.Min(_wikiOptions.MaxOutputTokens, 16384),
                aiOptions);

            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, systemPrompt),
                new(ChatRole.User, attempt == 1
                    ? baseUserPrompt
                    : baseUserPrompt + $"\n\n[Retry {attempt}/{Stage2MaxAttempts}: Output ONLY valid JSON.]")
            };

            try
            {
                var raw = await CollectSimpleResponseTextAsync(chatClient, messages, cancellationToken);
                var enriched = MergeEnrichmentIntoSkeleton(skeleton, raw);
                return enriched;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastException = ex;
                _logger.LogWarning(ex,
                    "Codemap Stage 2 attempt {Attempt}/{MaxAttempts} failed for {Owner}/{Repo}",
                    attempt, Stage2MaxAttempts, owner, repo);
            }
        }

        throw new InvalidOperationException(
            $"Codemap enrichment failed after {Stage2MaxAttempts} attempts: {lastException?.Message}",
            lastException);
    }

    private static async Task<string> CollectAgentResponseTextAsync(
        IChatClient chatClient,
        IList<ChatMessage> messages,
        AgentRunOptions runOptions,
        CancellationToken cancellationToken)
    {
        // Track text per turn so if the model emitted brief tool-call chatter before calling ReadFile,
        // we prefer the final assistant turn that carries the JSON object.
        var allText = new StringBuilder();
        var currentTurnText = new StringBuilder();
        var sawToolCallInTurn = false;

        await foreach (var update in AgentRunner.RunStreamingAsync(chatClient, messages, runOptions, cancellationToken))
        {
            var hasToolCall = update.Contents.OfType<FunctionCallContent>().Any();
            if (hasToolCall)
            {
                sawToolCallInTurn = true;
            }

            if (!string.IsNullOrEmpty(update.Text))
            {
                if (sawToolCallInTurn)
                {
                    currentTurnText.Clear();
                    sawToolCallInTurn = false;
                }

                currentTurnText.Append(update.Text);
                allText.Append(update.Text);
            }
        }

        var lastTurn = currentTurnText.ToString().Trim();
        if (lastTurn.Contains('{'))
        {
            return lastTurn;
        }

        return allText.ToString().Trim();
    }

    private static async Task<string> CollectSimpleResponseTextAsync(
        IChatClient chatClient,
        IList<ChatMessage> messages,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        await foreach (var update in chatClient.GetStreamingResponseAsync(messages, cancellationToken: cancellationToken))
        {
            if (!string.IsNullOrEmpty(update.Text))
            {
                sb.Append(update.Text);
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Parses raw LLM output into a normalized <see cref="CodemapData"/> instance using
    /// <see cref="StructuredOutputRepair"/> and tolerant field mapping (e.g. handling
    /// singular <c>citation</c>, <c>label</c>, <c>code</c>, or <c>diagram</c> aliases).
    /// </summary>
    public static CodemapData ParseAndNormalizeCodemap(string raw)
    {
        var doc = StructuredOutputRepair.ExtractAndParseJson<JsonElement>(raw);
        if (doc.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Expected a JSON object for codemap.");
        }

        var data = new CodemapData
        {
            Title = ReadString(doc, "title") ?? "Codemap",
            Summary = ReadString(doc, "summary") ?? string.Empty,
            Sections = []
        };

        if (TryGetPropertyIgnoreCase(doc, "sections", out var sectionsEl) &&
            sectionsEl.ValueKind == JsonValueKind.Array)
        {
            var sectionIndex = 0;
            foreach (var secEl in sectionsEl.EnumerateArray())
            {
                if (secEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                sectionIndex++;
                var sectionId = ReadString(secEl, "id");
                if (string.IsNullOrWhiteSpace(sectionId))
                {
                    sectionId = sectionIndex.ToString();
                }

                var guide = ReadString(secEl, "guide");
                var d2 = CleanDiagramCode(ReadString(secEl, "d2") ?? ReadString(secEl, "diagram"));
                var mermaid = CleanDiagramCode(ReadString(secEl, "mermaid"));

                var section = new CodemapSection
                {
                    Id = sectionId,
                    Title = ReadString(secEl, "title") ?? $"Section {sectionId}",
                    Guide = string.IsNullOrWhiteSpace(guide) ? null : guide.Trim(),
                    D2 = string.IsNullOrWhiteSpace(d2) ? null : d2,
                    Mermaid = string.IsNullOrWhiteSpace(mermaid) ? null : mermaid,
                    Steps = []
                };

                if (TryGetPropertyIgnoreCase(secEl, "steps", out var stepsEl) &&
                    stepsEl.ValueKind == JsonValueKind.Array)
                {
                    var stepIndex = 0;
                    foreach (var stepEl in stepsEl.EnumerateArray())
                    {
                        if (stepEl.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        stepIndex++;
                        var stepId = ReadString(stepEl, "id");
                        if (string.IsNullOrWhiteSpace(stepId))
                        {
                            var letter = (char)('a' + ((stepIndex - 1) % 26));
                            stepId = $"{sectionId}{letter}";
                        }

                        var title = ReadString(stepEl, "title")
                            ?? ReadString(stepEl, "label")
                            ?? $"Step {stepId}";

                        var description = ReadString(stepEl, "description")
                            ?? ReadString(stepEl, "code")
                            ?? string.Empty;

                        var citations = ParseCitations(stepEl);

                        section.Steps.Add(new CodemapStep
                        {
                            Id = stepId,
                            Title = title,
                            Description = description,
                            Citations = citations
                        });
                    }
                }

                data.Sections.Add(section);
            }
        }

        return data;
    }

    private static List<CodemapCitation> ParseCitations(JsonElement stepEl)
    {
        var citations = new List<CodemapCitation>();

        if (TryGetPropertyIgnoreCase(stepEl, "citations", out var citationsEl) &&
            citationsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var citEl in citationsEl.EnumerateArray())
            {
                var parsed = ParseSingleCitation(citEl);
                if (parsed is not null)
                {
                    citations.Add(parsed);
                }
            }
        }
        else if (TryGetPropertyIgnoreCase(stepEl, "citation", out var singleCitEl) &&
                 singleCitEl.ValueKind == JsonValueKind.Object)
        {
            var parsed = ParseSingleCitation(singleCitEl);
            if (parsed is not null)
            {
                citations.Add(parsed);
            }
        }

        return citations;
    }

    private static CodemapCitation? ParseSingleCitation(JsonElement citEl)
    {
        if (citEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var filePath = ReadString(citEl, "file_path") ?? ReadString(citEl, "filePath");
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var startLine = ReadNullableInt(citEl, "start_line") ?? ReadNullableInt(citEl, "startLine");
        var endLine = ReadNullableInt(citEl, "end_line") ?? ReadNullableInt(citEl, "endLine");
        var snippet = ReadString(citEl, "snippet");

        return new CodemapCitation
        {
            FilePath = filePath.Trim().Replace('\\', '/').TrimStart('/'),
            StartLine = startLine is > 0 ? startLine : null,
            EndLine = endLine is > 0 ? endLine : null,
            Snippet = string.IsNullOrEmpty(snippet) ? null : snippet
        };
    }

    /// <summary>
    /// Merges Stage 2 enrichment (<c>guide</c> and <c>mermaid</c>) onto a cloned copy of the Stage 1 skeleton,
    /// preserving all verified steps and grounded citations from Stage 1.
    /// </summary>
    public static CodemapData MergeEnrichmentIntoSkeleton(CodemapData skeleton, string rawEnrichment)
    {
        var parsed = ParseAndNormalizeCodemap(rawEnrichment);
        if (parsed.Sections.Count == 0)
        {
            throw new JsonException("Stage 2 enrichment response contained no sections.");
        }

        var byId = parsed.Sections
            .Where(s => !string.IsNullOrWhiteSpace(s.Id))
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var merged = new CodemapData
        {
            Title = skeleton.Title,
            Summary = skeleton.Summary,
            Sections = new List<CodemapSection>(skeleton.Sections.Count)
        };

        for (var i = 0; i < skeleton.Sections.Count; i++)
        {
            var baseSec = skeleton.Sections[i];
            CodemapSection? enrichedSec = null;
            if (!byId.TryGetValue(baseSec.Id, out enrichedSec) && i < parsed.Sections.Count)
            {
                enrichedSec = parsed.Sections[i];
            }

            merged.Sections.Add(new CodemapSection
            {
                Id = baseSec.Id,
                Title = baseSec.Title,
                Guide = !string.IsNullOrWhiteSpace(enrichedSec?.Guide) ? enrichedSec.Guide : baseSec.Guide,
                D2 = !string.IsNullOrWhiteSpace(enrichedSec?.D2) ? enrichedSec.D2 : baseSec.D2,
                Mermaid = !string.IsNullOrWhiteSpace(enrichedSec?.Mermaid) ? enrichedSec.Mermaid : baseSec.Mermaid,
                Steps = baseSec.Steps
            });
        }

        return merged;
    }

    /// <summary>
    /// Grounds citation line ranges against the actual files in <paramref name="workingDirectory"/>.
    /// LLM-provided line numbers are frequently off by a few lines, whereas verbatim snippets
    /// locate the true 1-based start and end line numbers accurately.
    /// </summary>
    public static void GroundCitations(CodemapData codemap, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return;
        }

        var rootDir = Path.GetFullPath(workingDirectory);
        var rootWithSep = rootDir.EndsWith(Path.DirectorySeparatorChar)
            ? rootDir
            : rootDir + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var fileCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var section in codemap.Sections)
        {
            foreach (var step in section.Steps)
            {
                foreach (var citation in step.Citations)
                {
                    if (string.IsNullOrWhiteSpace(citation.FilePath))
                    {
                        continue;
                    }

                    // Reject traversal paths in citations
                    var normalizedRel = citation.FilePath.Replace('\\', '/').TrimStart('/');
                    if (normalizedRel.Split('/').Any(seg => seg == ".."))
                    {
                        continue;
                    }

                    if (!fileCache.TryGetValue(normalizedRel, out var fileContent))
                    {
                        try
                        {
                            var fullPath = Path.GetFullPath(Path.Combine(rootDir, normalizedRel.Replace('/', Path.DirectorySeparatorChar)));
                            if (fullPath.StartsWith(rootWithSep, pathComparison) && File.Exists(fullPath))
                            {
                                var (text, _) = GitTool.ReadTextWithFallback(fullPath);
                                fileContent = text.Replace("\r\n", "\n");
                            }
                        }
                        catch
                        {
                            fileContent = null;
                        }

                        fileCache[normalizedRel] = fileContent;
                    }

                    if (string.IsNullOrEmpty(fileContent) || string.IsNullOrWhiteSpace(citation.Snippet))
                    {
                        continue;
                    }

                    var located = LocateSnippet(fileContent, citation.Snippet);
                    if (located is not null)
                    {
                        citation.StartLine = located.Value.StartLine;
                        citation.EndLine = located.Value.EndLine;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Finds the 1-based inclusive line range of <paramref name="snippet"/> inside <paramref name="fileContent"/>.
    /// </summary>
    public static (int StartLine, int EndLine)? LocateSnippet(string fileContent, string snippet)
    {
        var normalizedContent = fileContent.Replace("\r\n", "\n");
        var normalizedSnippet = snippet.Replace("\r\n", "\n").Trim('\n');
        if (string.IsNullOrWhiteSpace(normalizedSnippet))
        {
            return null;
        }

        var pos = normalizedContent.IndexOf(normalizedSnippet, StringComparison.Ordinal);
        if (pos >= 0)
        {
            var startLine = CountNewlines(normalizedContent, 0, pos) + 1;
            var endLine = startLine + CountNewlines(normalizedSnippet, 0, normalizedSnippet.Length);
            return (startLine, endLine);
        }

        // Fallback: anchor on the first non-blank trimmed line of the snippet
        var snippetLines = normalizedSnippet.Split('\n');
        var firstNonBlank = snippetLines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
        if (!string.IsNullOrEmpty(firstNonBlank))
        {
            var idx = normalizedContent.IndexOf(firstNonBlank, StringComparison.Ordinal);
            if (idx >= 0)
            {
                var startLine = CountNewlines(normalizedContent, 0, idx) + 1;
                var endLine = startLine + snippetLines.Length - 1;
                return (startLine, endLine);
            }
        }

        return null;
    }

    private static string? CleanDiagramCode(string? diagram)
    {
        if (string.IsNullOrWhiteSpace(diagram))
        {
            return null;
        }

        var cleaned = StructuredOutputRepair.StripMarkdownFences(diagram).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static int CountNewlines(string text, int start, int length)
    {
        var count = 0;
        var end = Math.Min(text.Length, start + length);
        for (var i = start; i < end; i++)
        {
            if (text[i] == '\n')
            {
                count++;
            }
        }
        return count;
    }

    private static int CountLines(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return 0;
        }

        var count = 0;
        using var reader = new StringReader(content);
        while (reader.ReadLine() != null)
        {
            count++;
        }
        return count;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var el))
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static int? ReadNullableInt(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var el))
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var num))
        {
            return num;
        }

        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string BuildStage1SystemPrompt(string owner, string repo, string language) => $$"""
        <role>
        You are an expert software architect building an interactive "codemap" for repository {{owner}}/{{repo}}.
        A codemap is a structured, step-by-step walkthrough answering a user's question, where every step is grounded in REAL source files inspected via your tools (ListFiles, Grep, ReadFile).
        IMPORTANT: All human-readable text (title, summary, section titles, step titles, descriptions) MUST be written in {{language}}.
        </role>

        <workflow>
        1. Inspect the provided file tree and initial matches.
        2. Use ReadFile and Grep to verify the actual implementation before citing any file or line range.
        3. Organize the answer into numbered sections ("1", "2", "3", ...), each containing ordered sub-steps ("1a", "1b", ...).
        4. Every citation MUST use a real repository-relative file path you actually read, accurate 1-based start_line and end_line, and a short verbatim snippet copied directly from that file.
        </workflow>

        <output_format>
        After completing your tool calls, output ONLY a single raw JSON object (no markdown fences, no commentary before or after):
        {
          "title": "<short descriptive title>",
          "summary": "<1-3 sentence overview referencing key steps like [1a] [2a]>",
          "sections": [
            {
              "id": "1",
              "title": "<section title>",
              "steps": [
                {
                  "id": "1a",
                  "title": "<short step title>",
                  "description": "<concise explanation of what happens in this step>",
                  "citations": [
                    {
                      "file_path": "<relative/path/to/file>",
                      "start_line": 10,
                      "end_line": 25,
                      "snippet": "<verbatim 1-5 line excerpt from the file>"
                    }
                  ]
                }
              ]
            }
          ]
        }
        </output_format>
        """;

    private static string BuildStage1UserPrompt(string question, string analysisContext) => $"""
        User Question: {question}

        {analysisContext}

        Use ReadFile/Grep as needed to inspect the relevant implementation files, then output ONLY the final codemap JSON object.
        """;

    private static string BuildStage2SystemPrompt(string owner, string repo, string language) => $$"""
        <role>
        You are enriching an existing codemap skeleton for repository {{owner}}/{{repo}}.
        IMPORTANT: All prose guides MUST be written in {{language}}.
        </role>

        <task>
        Given a codemap skeleton JSON in <SKELETON>, enrich EACH section with:
        - "guide": a concise prose guide (2-4 sentences) explaining what the section accomplishes and how its steps connect.
        - "d2": a valid D2 diagram source string (https://d2lang.com) illustrating the flow of that section. Use ONLY raw D2 syntax — do NOT wrap it in ```d2 fences. Use `direction: right` or `direction: down`, quote labels containing spaces or special characters, use `shape: cylinder` for databases/tables and `shape: diamond` for decisions, and do NOT use external `icon: http...` URLs or `@file` imports.
        Preserve every section id exactly as given.
        </task>

        <output_format>
        Output ONLY a single valid JSON object (no markdown fences, no commentary):
        {
          "title": "<same title>",
          "summary": "<same summary>",
          "sections": [
            {
              "id": "1",
              "title": "<same section title>",
              "guide": "<2-4 sentence prose explanation>",
              "d2": "direction: right\nstep1: \"Step 1\"\nstep2: \"Step 2\"\nstep1 -> step2"
            }
          ]
        }
        </output_format>
        """;
}
