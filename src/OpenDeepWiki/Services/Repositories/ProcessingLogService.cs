using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenDeepWiki.EFCore;
using OpenDeepWiki.Entities;

namespace OpenDeepWiki.Services.Repositories;

/// <summary>
/// Processing log service implementation
/// </summary>
public class ProcessingLogService : IProcessingLogService
{
    private static readonly Regex FoundDocumentsRegex = new(
        @"Found\s*(\d+)\s*documents",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CompletedDocumentRegex = new(
        @"Document\s+(?:completed|skipped|failed)\s*\((\d+)/(\d+)\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StartingDocumentRegex = new(
        @"(?:Starting document generation|Generating document)\s*\((\d+)/(\d+)\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SummaryCountRegex = new(
        @"\b(?:(?:succeeded|success|failed|skipped)\s*:\s*(\d+)|(\d+)\s+(?:succeeded|success|failed|skipped))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OutOfTotalRegex = new(
        @"\bout\s+of\s+(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IServiceScopeFactory _scopeFactory;

    public ProcessingLogService(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    /// <inheritdoc />
    public async Task LogAsync(
        string repositoryId,
        ProcessingStep step,
        string message,
        bool isAiOutput = false,
        string? toolName = null,
        CancellationToken cancellationToken = default)
    {
        // Use a separate scope to save logs so other operations are not affected
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IContext>();

        var log = new RepositoryProcessingLog
        {
            Id = Guid.NewGuid().ToString(),
            RepositoryId = repositoryId,
            Step = step,
            Message = message,
            IsAiOutput = isAiOutput,
            ToolName = toolName,
            CreatedAt = DateTime.UtcNow
        };

        context.RepositoryProcessingLogs.Add(log);
        await context.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ProcessingLogResponse> GetLogsAsync(
        string repositoryId,
        DateTime? since = null,
        int limit = 100,
        DateTime? before = null,
        string? sinceId = null,
        string? beforeId = null,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            limit = 100;
        }

        var sinceUtc = NormalizeToUtc(since);
        var beforeUtc = NormalizeToUtc(before);
        var normalizedSinceId = string.IsNullOrWhiteSpace(sinceId) ? null : sinceId;
        var normalizedBeforeId = string.IsNullOrWhiteSpace(beforeId) ? null : beforeId;

        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IContext>();

        var baseQuery = context.RepositoryProcessingLogs
            .AsNoTracking()
            .Where(log => log.RepositoryId == repositoryId);

        var totalCount = await baseQuery.CountAsync(cancellationToken);
        if (totalCount == 0)
        {
            return new ProcessingLogResponse
            {
                CurrentStep = ProcessingStep.Workspace,
                Logs = new List<ProcessingLogItem>(),
                TotalDocuments = 0,
                CompletedDocuments = 0,
                StartedAt = null,
                TotalCount = 0,
                HasMore = false
            };
        }

        var startedAt = NormalizeToUtc(await baseQuery
            .OrderBy(log => log.CreatedAt)
            .ThenBy(log => log.Id)
            .Select(log => (DateTime?)log.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken));

        var currentStep = await baseQuery
            .OrderByDescending(log => log.CreatedAt)
            .ThenByDescending(log => log.Id)
            .Select(log => (ProcessingStep?)log.Step)
            .FirstOrDefaultAsync(cancellationToken) ?? ProcessingStep.Workspace;

        var contentMessages = await baseQuery
            .Where(log => log.Step == ProcessingStep.Content &&
                          !log.IsAiOutput &&
                          (log.ToolName == null || log.ToolName == ""))
            .OrderBy(log => log.CreatedAt)
            .ThenBy(log => log.Id)
            .Select(log => log.Message)
            .ToListAsync(cancellationToken);

        var (totalDocuments, completedDocuments) = ParseDocumentProgress(contentMessages);

        var filteredQuery = baseQuery;

        if (sinceUtc.HasValue)
        {
            var cursorTime = sinceUtc.Value;
            if (normalizedSinceId != null)
            {
                filteredQuery = filteredQuery.Where(log =>
                    log.CreatedAt > cursorTime ||
                    (log.CreatedAt == cursorTime && string.Compare(log.Id, normalizedSinceId) > 0));
            }
            else
            {
                filteredQuery = filteredQuery.Where(log => log.CreatedAt > cursorTime);
            }
        }

        if (beforeUtc.HasValue)
        {
            var cursorTime = beforeUtc.Value;
            if (normalizedBeforeId != null)
            {
                filteredQuery = filteredQuery.Where(log =>
                    log.CreatedAt < cursorTime ||
                    (log.CreatedAt == cursorTime && string.Compare(log.Id, normalizedBeforeId) < 0));
            }
            else
            {
                filteredQuery = filteredQuery.Where(log => log.CreatedAt < cursorTime);
            }
        }

        var isIncrementalTail = sinceUtc.HasValue;
        var orderedQuery = isIncrementalTail
            ? filteredQuery.OrderBy(log => log.CreatedAt).ThenBy(log => log.Id)
            : filteredQuery.OrderByDescending(log => log.CreatedAt).ThenByDescending(log => log.Id);

        var fetchLimit = limit < int.MaxValue ? limit + 1 : int.MaxValue;
        var logs = await orderedQuery
            .Take(fetchLimit)
            .Select(log => new ProcessingLogItem
            {
                Id = log.Id,
                Step = log.Step,
                Message = log.Message,
                IsAiOutput = log.IsAiOutput,
                ToolName = log.ToolName,
                CreatedAt = log.CreatedAt
            })
            .ToListAsync(cancellationToken);

        var hasMore = logs.Count > limit;
        if (hasMore)
        {
            logs.RemoveAt(limit);
        }

        if (!isIncrementalTail)
        {
            // Reverse the list so it is in chronological order (earliest first)
            logs.Reverse();
        }

        foreach (var item in logs)
        {
            item.CreatedAt = NormalizeToUtc(item.CreatedAt);
        }

        return new ProcessingLogResponse
        {
            CurrentStep = currentStep,
            Logs = logs,
            TotalDocuments = totalDocuments,
            CompletedDocuments = completedDocuments,
            StartedAt = startedAt,
            TotalCount = totalCount,
            HasMore = hasMore
        };
    }

    private static DateTime NormalizeToUtc(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
    }

    private static DateTime? NormalizeToUtc(DateTime? value)
    {
        return value.HasValue ? NormalizeToUtc(value.Value) : null;
    }

    /// <summary>
    /// Parse document generation progress from chronological non-AI, non-tool Content log messages
    /// </summary>
    private static (int total, int completed) ParseDocumentProgress(IEnumerable<string> messages)
    {
        int total = 0;
        int completed = 0;

        foreach (var message in messages)
        {
            if (string.IsNullOrEmpty(message))
            {
                continue;
            }

            // Match the "Found X documents to generate" format (starts a new document batch)
            var totalMatch = FoundDocumentsRegex.Match(message);
            if (totalMatch.Success)
            {
                total = int.Parse(totalMatch.Groups[1].Value);
                completed = 0;
                continue;
            }

            // Match "Document completed (X/Y)", "Document skipped (X/Y)", or "Document failed (X/Y)"
            var completedMatch = CompletedDocumentRegex.Match(message);
            if (completedMatch.Success)
            {
                completed = Math.Max(completed, int.Parse(completedMatch.Groups[1].Value));
                if (total == 0)
                {
                    total = int.Parse(completedMatch.Groups[2].Value);
                }
                continue;
            }

            // Match "Starting document generation (X/Y)" or legacy "Generating document (X/Y)" - only used to fill in total
            var progressMatch = StartingDocumentRegex.Match(message);
            if (progressMatch.Success)
            {
                if (total == 0)
                {
                    total = int.Parse(progressMatch.Groups[2].Value);
                }
                continue;
            }

            // Match the "Document generation completed" summary message (supports both "key: N" and "N succeeded|failed|skipped [out of Y]")
            if (message.Contains("Document generation completed", StringComparison.OrdinalIgnoreCase))
            {
                var summaryCount = 0;
                foreach (Match countMatch in SummaryCountRegex.Matches(message))
                {
                    var digits = countMatch.Groups[1].Success
                        ? countMatch.Groups[1].Value
                        : countMatch.Groups[2].Value;
                    summaryCount += int.Parse(digits);
                }

                var outOfMatch = OutOfTotalRegex.Match(message);
                var parsedTotal = outOfMatch.Success
                    ? int.Parse(outOfMatch.Groups[1].Value)
                    : summaryCount;

                if (total == 0 && parsedTotal > 0)
                {
                    total = parsedTotal;
                }

                completed = total > 0 ? total : Math.Max(completed, summaryCount);
            }
        }

        if (total > 0 && completed > total)
        {
            completed = total;
        }

        return (total, completed);
    }

    /// <inheritdoc />
    public async Task ClearLogsAsync(string repositoryId, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IContext>();

        var logs = await context.RepositoryProcessingLogs
            .Where(log => log.RepositoryId == repositoryId)
            .ToListAsync(cancellationToken);

        context.RepositoryProcessingLogs.RemoveRange(logs);
        await context.SaveChangesAsync(cancellationToken);
    }
}
