using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenDeepWiki.EFCore;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Services.Repositories;
using OpenDeepWiki.Services.Wiki;

namespace OpenDeepWiki.Services.MindMap;

/// <summary>
/// Mind map generation background service
/// Runs independently of the documentation generation flow and processes mind map generation tasks asynchronously
/// Query repositories that finished processing but have no mind map yet
/// </summary>
public class MindMapWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<MindMapWorker> _logger;
    private static readonly TimeSpan PollingInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FailedRetryCooldown = TimeSpan.FromMinutes(5);
    private const int MaxConsecutiveFailures = 3;
    private readonly Dictionary<string, (int Attempts, DateTime LastAttemptUtc)> _failureBackoff = new();

    public MindMapWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<MindMapWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("MindMap worker started. Polling interval: {PollingInterval}s",
            PollingInterval.TotalSeconds);

        try
        {
            await RecoverStuckProcessingMindMapsAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("MindMap worker is shutting down");
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to recover stuck processing mind maps on startup");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingMindMapsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation("MindMap worker is shutting down");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "MindMap processing loop failed unexpectedly");
            }

            await Task.Delay(PollingInterval, stoppingToken);
        }

        _logger.LogInformation("MindMap worker stopped");
    }

    /// <summary>
    /// Resets any MindMapStatus.Processing records left orphaned by a prior crash, restart, or incomplete run.
    /// Safe because MindMapWorker processes one task at a time.
    /// </summary>
    private async Task RecoverStuckProcessingMindMapsAsync(CancellationToken stoppingToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetService<IContext>();
        if (context == null)
        {
            return;
        }

        var stuckItems = await context.BranchLanguages
            .Where(bl => !bl.IsDeleted && bl.MindMapStatus == MindMapStatus.Processing)
            .ToListAsync(stoppingToken);

        if (stuckItems.Count == 0)
        {
            return;
        }

        foreach (var item in stuckItems)
        {
            item.MindMapStatus = MindMapStatus.Pending;
            item.UpdateTimestamp();
        }

        await context.SaveChangesAsync(stoppingToken);
        _logger.LogWarning(
            "Recovered {Count} orphaned mind map task(s) stuck in Processing state back to Pending",
            stuckItems.Count);
    }

    private async Task ProcessPendingMindMapsAsync(CancellationToken stoppingToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetService<IContext>();
        var repositoryAnalyzer = scope.ServiceProvider.GetService<IRepositoryAnalyzer>();
        var wikiGenerator = scope.ServiceProvider.GetService<IWikiGenerator>();
        var processingLogService = scope.ServiceProvider.GetService<IProcessingLogService>();

        if (context == null || repositoryAnalyzer == null || wikiGenerator == null)
        {
            _logger.LogWarning("Required services not registered, skip mindmap processing");
            return;
        }

        var attemptedThisCycle = new HashSet<string>(StringComparer.Ordinal);

        while (!stoppingToken.IsCancellationRequested)
        {
            // Query branch languages that finished processing but whose mind map status is Pending or Failed
            var candidates = await context.BranchLanguages
                .Include(bl => bl.RepositoryBranch)
                .ThenInclude(rb => rb!.Repository)
                .Where(bl => !bl.IsDeleted &&
                             bl.RepositoryBranch != null &&
                             !bl.RepositoryBranch.IsDeleted &&
                             bl.RepositoryBranch.Repository != null &&
                             !bl.RepositoryBranch.Repository.IsDeleted &&
                             bl.RepositoryBranch.Repository.Status == RepositoryStatus.Completed &&
                             (bl.MindMapStatus == MindMapStatus.Pending || bl.MindMapStatus == MindMapStatus.Failed))
                .OrderBy(bl => bl.MindMapStatus == MindMapStatus.Pending ? 0 : 1)
                .ThenBy(bl => bl.CreatedAt)
                .ToListAsync(stoppingToken);

            var nowUtc = DateTime.UtcNow;
            var branchLanguage = candidates.FirstOrDefault(bl =>
            {
                if (attemptedThisCycle.Contains(bl.Id))
                {
                    return false;
                }

                // Always allow Pending (e.g. newly created or explicitly regenerated)
                if (bl.MindMapStatus == MindMapStatus.Pending)
                {
                    _failureBackoff.Remove(bl.Id);
                    return true;
                }

                // Apply cooldown and retry cap for Failed items to prevent tight spin loops
                if (_failureBackoff.TryGetValue(bl.Id, out var backoff))
                {
                    if (backoff.Attempts >= MaxConsecutiveFailures)
                    {
                        return false;
                    }

                    if (nowUtc - backoff.LastAttemptUtc < FailedRetryCooldown)
                    {
                        return false;
                    }
                }

                return true;
            });

            if (branchLanguage == null)
            {
                _logger.LogDebug("No eligible pending mindmap tasks found");
                break;
            }

            attemptedThisCycle.Add(branchLanguage.Id);

            var succeeded = await ProcessMindMapAsync(
                branchLanguage,
                context,
                repositoryAnalyzer,
                wikiGenerator,
                processingLogService,
                stoppingToken);

            if (succeeded)
            {
                _failureBackoff.Remove(branchLanguage.Id);
            }
            else
            {
                var prevAttempts = _failureBackoff.TryGetValue(branchLanguage.Id, out var prev)
                    ? prev.Attempts
                    : 0;
                _failureBackoff[branchLanguage.Id] = (prevAttempts + 1, DateTime.UtcNow);
            }
        }
    }

    private async Task<bool> ProcessMindMapAsync(
        BranchLanguage branchLanguage,
        IContext context,
        IRepositoryAnalyzer repositoryAnalyzer,
        IWikiGenerator wikiGenerator,
        IProcessingLogService? processingLogService,
        CancellationToken stoppingToken)
    {
        var repository = branchLanguage.RepositoryBranch!.Repository!;
        var branch = branchLanguage.RepositoryBranch;
        var stopwatch = Stopwatch.StartNew();

        _logger.LogInformation(
            "Starting mindmap generation. BranchLanguageId: {BranchLanguageId}, Repository: {Org}/{Repo}, Language: {Lang}",
            branchLanguage.Id, repository.OrgName, repository.RepoName, branchLanguage.LanguageCode);

        // Set the current repository ID on WikiGenerator (for logging)
        if (wikiGenerator is WikiGenerator generator)
        {
            generator.SetCurrentRepository(repository.Id);
        }

        var isRetryAfterFailure = branchLanguage.MindMapStatus == MindMapStatus.Failed;
        var shortCommit = ProcessingLogFormatter.ShortCommit(branch.LastCommitId);

        // Record generation start
        if (processingLogService != null)
        {
            var startMessage = isRetryAfterFailure
                ? $"[Recreate] [mindmap] Retrying previously failed mind map generation for {repository.OrgName}/{repository.RepoName}@{branch.BranchName} ({branchLanguage.LanguageCode}, commit {shortCommit})"
                : $"[mindmap] Starting mind map generation for {repository.OrgName}/{repository.RepoName}@{branch.BranchName} ({branchLanguage.LanguageCode}, commit {shortCommit})";

            await processingLogService.LogAsync(
                repository.Id,
                ProcessingStep.MindMap,
                startMessage,
                cancellationToken: stoppingToken);
        }

        try
        {
            // Prepare workspace
            var workspace = await repositoryAnalyzer.PrepareWorkspaceAsync(
                repository,
                branch!.BranchName,
                branch.LastCommitId,
                stoppingToken);

            try
            {
                // Run mind map generation
                await wikiGenerator.GenerateMindMapAsync(workspace, branchLanguage, stoppingToken);

                stopwatch.Stop();
                _logger.LogInformation(
                    "MindMap generation completed. BranchLanguageId: {BranchLanguageId}, Duration: {Duration}ms",
                    branchLanguage.Id, stopwatch.ElapsedMilliseconds);

                // Record completion
                if (processingLogService != null)
                {
                    await processingLogService.LogAsync(
                        repository.Id,
                        ProcessingStep.MindMap,
                        $"[mindmap] Mind map worker completed for {repository.OrgName}/{repository.RepoName}@{branch.BranchName} ({branchLanguage.LanguageCode}) in {ProcessingLogFormatter.FormatDuration(stopwatch.Elapsed)}",
                        cancellationToken: stoppingToken);
                }

                return true;
            }
            finally
            {
                // Clean up workspace
                await repositoryAnalyzer.CleanupWorkspaceAsync(workspace, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex,
                "MindMap generation failed. BranchLanguageId: {BranchLanguageId}, Duration: {Duration}ms",
                branchLanguage.Id, stopwatch.ElapsedMilliseconds);

            if (branchLanguage.MindMapStatus != MindMapStatus.Failed)
            {
                branchLanguage.MindMapStatus = MindMapStatus.Failed;
                branchLanguage.UpdateTimestamp();
                await context.SaveChangesAsync(stoppingToken);
            }

            // Record failure
            if (processingLogService != null)
            {
                await processingLogService.LogAsync(
                    repository.Id,
                    ProcessingStep.MindMap,
                    $"[Error] [mindmap] Mind map generation failed for {repository.OrgName}/{repository.RepoName}@{branch.BranchName} ({branchLanguage.LanguageCode}) after {ProcessingLogFormatter.FormatDuration(stopwatch.Elapsed)}: {ProcessingLogFormatter.FormatExceptionSummary(ex)}",
                    cancellationToken: stoppingToken);
            }

            return false;
        }
    }
}
