using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenDeepWiki.EFCore;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Services.Repositories;
using OpenDeepWiki.Sqlite;
using Xunit;

namespace OpenDeepWiki.Tests.Services.Repositories;

public class ProcessingLogServiceTests
{
    public enum DbProvider
    {
        InMemory,
        Sqlite
    }

    [Theory]
    [InlineData(DbProvider.InMemory)]
    [InlineData(DbProvider.Sqlite)]
    public async Task GetLogsAsync_Over200Rows_PaginatesBackwardWithAccurateMetadata(DbProvider provider)
    {
        await using var harness = await TestHarness.CreateAsync(provider);
        var repoId = await harness.SeedRepositoryAsync("org", "large-repo");

        var baseTime = new DateTime(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        var seededLogs = new List<RepositoryProcessingLog>();

        for (var i = 0; i < 250; i++)
        {
            var step = i switch
            {
                0 => ProcessingStep.Workspace,
                1 => ProcessingStep.Catalog,
                < 249 => ProcessingStep.Content,
                _ => ProcessingStep.Complete
            };

            var message = i switch
            {
                0 => "Preparing workspace",
                1 => "Generating catalog",
                2 => "Found 12 documents to generate, parallelism: 3",
                3 => "Starting document generation (1/12): Overview",
                4 => "Document completed (1/12): Overview - success",
                5 => "Document completed (7/12): Architecture - success",
                249 => "Processing completed",
                _ => $"Tool call #{i}"
            };

            seededLogs.Add(new RepositoryProcessingLog
            {
                Id = $"log-{i:D4}",
                RepositoryId = repoId,
                Step = step,
                Message = message,
                IsAiOutput = i >= 6 && i < 249 && i % 2 == 0,
                ToolName = i >= 6 && i < 249 && i % 2 == 1 ? "ReadFile" : null,
                CreatedAt = baseTime.AddSeconds(i)
            });
        }

        await harness.SeedLogsAsync(seededLogs);

        // 1. Initial load: newest 100 entries in chronological order
        var page1 = await harness.Service.GetLogsAsync(repoId, limit: 100);
        Assert.Equal(250, page1.TotalCount);
        Assert.True(page1.HasMore);
        Assert.Equal(100, page1.Logs.Count);
        Assert.Equal("log-0150", page1.Logs[0].Id);
        Assert.Equal("log-0249", page1.Logs[^1].Id);
        Assert.Equal(baseTime, page1.StartedAt);
        Assert.Equal(DateTimeKind.Utc, page1.StartedAt!.Value.Kind);
        Assert.Equal(ProcessingStep.Complete, page1.CurrentStep);
        Assert.Equal(12, page1.TotalDocuments);
        Assert.Equal(7, page1.CompletedDocuments);

        // 2. Load older page using oldest item from page 1
        var page2 = await harness.Service.GetLogsAsync(
            repoId,
            limit: 100,
            before: page1.Logs[0].CreatedAt,
            beforeId: page1.Logs[0].Id);

        Assert.Equal(250, page2.TotalCount);
        Assert.True(page2.HasMore);
        Assert.Equal(100, page2.Logs.Count);
        Assert.Equal("log-0050", page2.Logs[0].Id);
        Assert.Equal("log-0149", page2.Logs[^1].Id);
        Assert.Equal(baseTime, page2.StartedAt);
        Assert.Equal(ProcessingStep.Complete, page2.CurrentStep);
        Assert.Equal(12, page2.TotalDocuments);
        Assert.Equal(7, page2.CompletedDocuments);

        // 3. Load final oldest page (50 remaining rows)
        var page3 = await harness.Service.GetLogsAsync(
            repoId,
            limit: 100,
            before: page2.Logs[0].CreatedAt,
            beforeId: page2.Logs[0].Id);

        Assert.Equal(250, page3.TotalCount);
        Assert.False(page3.HasMore);
        Assert.Equal(50, page3.Logs.Count);
        Assert.Equal("log-0000", page3.Logs[0].Id);
        Assert.Equal("log-0049", page3.Logs[^1].Id);

        // Combine all 3 pages and verify zero drops, zero duplicates, exact chronological order
        var combined = page3.Logs.Concat(page2.Logs).Concat(page1.Logs).ToList();
        Assert.Equal(250, combined.Count);
        Assert.Equal(
            Enumerable.Range(0, 250).Select(i => $"log-{i:D4}"),
            combined.Select(l => l.Id));
    }

    [Theory]
    [InlineData(DbProvider.InMemory)]
    [InlineData(DbProvider.Sqlite)]
    public async Task GetLogsAsync_IncrementalSinceTail_ReturnsAscendingOrderWithoutSkippingMiddleRows(DbProvider provider)
    {
        await using var harness = await TestHarness.CreateAsync(provider);
        var repoId = await harness.SeedRepositoryAsync("org", "tail-repo");

        var baseTime = new DateTime(2026, 3, 2, 12, 0, 0, DateTimeKind.Utc);
        var seededLogs = new List<RepositoryProcessingLog>();

        for (var i = 0; i < 250; i++)
        {
            seededLogs.Add(new RepositoryProcessingLog
            {
                Id = $"tail-{i:D4}",
                RepositoryId = repoId,
                Step = i == 0 ? ProcessingStep.Workspace : ProcessingStep.Content,
                Message = i switch
                {
                    1 => "Found 10 documents to generate",
                    2 => "Document completed (4/10): Guide - success",
                    _ => $"Log entry {i}"
                },
                CreatedAt = baseTime.AddSeconds(i)
            });
        }

        await harness.SeedLogsAsync(seededLogs);

        // Client already has logs 0..49; burst of 200 new logs arrived (50..249)
        var cursorTime = seededLogs[49].CreatedAt;
        var cursorId = seededLogs[49].Id;
        var collected = new List<ProcessingLogItem>();

        var batches = 0;
        while (true)
        {
            var response = await harness.Service.GetLogsAsync(
                repoId,
                since: cursorTime,
                limit: 60,
                sinceId: cursorId);

            batches++;
            Assert.Equal(250, response.TotalCount);
            Assert.Equal(baseTime, response.StartedAt);
            Assert.Equal(ProcessingStep.Content, response.CurrentStep);
            Assert.Equal(10, response.TotalDocuments);
            Assert.Equal(4, response.CompletedDocuments);

            collected.AddRange(response.Logs);

            if (!response.HasMore)
            {
                break;
            }

            Assert.Equal(60, response.Logs.Count);
            cursorTime = response.Logs[^1].CreatedAt;
            cursorId = response.Logs[^1].Id;
        }

        // 200 rows at 60/batch = 4 batches (60, 60, 60, 20)
        Assert.Equal(4, batches);
        Assert.Equal(200, collected.Count);
        Assert.Equal(
            Enumerable.Range(50, 200).Select(i => $"tail-{i:D4}"),
            collected.Select(l => l.Id));

        // Polling after the newest log still preserves metadata
        var caughtUp = await harness.Service.GetLogsAsync(
            repoId,
            since: collected[^1].CreatedAt,
            limit: 60,
            sinceId: collected[^1].Id);

        Assert.Empty(caughtUp.Logs);
        Assert.False(caughtUp.HasMore);
        Assert.Equal(250, caughtUp.TotalCount);
        Assert.Equal(baseTime, caughtUp.StartedAt);
        Assert.Equal(ProcessingStep.Content, caughtUp.CurrentStep);
        Assert.Equal(10, caughtUp.TotalDocuments);
        Assert.Equal(4, caughtUp.CompletedDocuments);
    }

    [Theory]
    [InlineData(DbProvider.InMemory)]
    [InlineData(DbProvider.Sqlite)]
    public async Task GetLogsAsync_SameTimestampTieBreaking_WalksAllRowsForwardAndBackward(DbProvider provider)
    {
        await using var harness = await TestHarness.CreateAsync(provider);
        var repoId = await harness.SeedRepositoryAsync("org", "tie-repo");

        var t0 = new DateTime(2026, 3, 3, 8, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddSeconds(1);
        var t2 = t0.AddSeconds(2);

        var seededLogs = new List<RepositoryProcessingLog>
        {
            new() { Id = "a-00", RepositoryId = repoId, Step = ProcessingStep.Workspace, Message = "Start", CreatedAt = t0 }
        };

        for (var i = 1; i <= 10; i++)
        {
            seededLogs.Add(new RepositoryProcessingLog
            {
                Id = $"b-{i:D2}",
                RepositoryId = repoId,
                Step = ProcessingStep.Content,
                Message = $"Burst {i}",
                CreatedAt = t1
            });
        }

        seededLogs.Add(new RepositoryProcessingLog
        {
            Id = "c-00",
            RepositoryId = repoId,
            Step = ProcessingStep.Complete,
            Message = "End",
            CreatedAt = t2
        });

        await harness.SeedLogsAsync(seededLogs);

        var expectedOrder = seededLogs.Select(l => l.Id).ToList();

        // Walk backward using before + beforeId with limit = 3
        var backwardPages = new List<List<ProcessingLogItem>>();
        var firstPage = await harness.Service.GetLogsAsync(repoId, limit: 3);
        backwardPages.Add(firstPage.Logs);

        var current = firstPage;
        while (current.HasMore)
        {
            current = await harness.Service.GetLogsAsync(
                repoId,
                limit: 3,
                before: current.Logs[0].CreatedAt,
                beforeId: current.Logs[0].Id);
            backwardPages.Add(current.Logs);
        }

        backwardPages.Reverse();
        var backwardAll = backwardPages.SelectMany(p => p).Select(l => l.Id).ToList();
        Assert.Equal(expectedOrder, backwardAll);

        // Walk forward from the first row using since + sinceId with limit = 3
        var forwardAll = new List<string> { seededLogs[0].Id };
        var sinceTime = seededLogs[0].CreatedAt;
        var sinceId = seededLogs[0].Id;

        while (true)
        {
            var next = await harness.Service.GetLogsAsync(
                repoId,
                since: sinceTime,
                limit: 3,
                sinceId: sinceId);

            forwardAll.AddRange(next.Logs.Select(l => l.Id));
            if (!next.HasMore)
            {
                break;
            }

            sinceTime = next.Logs[^1].CreatedAt;
            sinceId = next.Logs[^1].Id;
        }

        Assert.Equal(expectedOrder, forwardAll);
    }

    [Theory]
    [InlineData(DbProvider.InMemory)]
    [InlineData(DbProvider.Sqlite)]
    public async Task GetLogsAsync_NormalizesUtcLocalAndUnspecifiedCursors(DbProvider provider)
    {
        await using var harness = await TestHarness.CreateAsync(provider);
        var repoId = await harness.SeedRepositoryAsync("org", "tz-repo");

        var baseTime = new DateTime(2026, 6, 15, 14, 30, 0, DateTimeKind.Utc);
        var seededLogs = Enumerable.Range(0, 5)
            .Select(i => new RepositoryProcessingLog
            {
                Id = $"tz-{i:D2}",
                RepositoryId = repoId,
                Step = ProcessingStep.Content,
                Message = $"Entry {i}",
                CreatedAt = baseTime.AddMinutes(i)
            })
            .ToList();

        await harness.SeedLogsAsync(seededLogs);

        var pivotUtc = seededLogs[2].CreatedAt;
        var pivotLocal = pivotUtc.ToLocalTime();
        var pivotUnspecified = DateTime.SpecifyKind(pivotUtc, DateTimeKind.Unspecified);

        foreach (var cursor in new[] { pivotUtc, pivotLocal, pivotUnspecified })
        {
            var after = await harness.Service.GetLogsAsync(repoId, since: cursor, limit: 10);
            Assert.Equal(new[] { "tz-03", "tz-04" }, after.Logs.Select(l => l.Id));
            Assert.All(after.Logs, l => Assert.Equal(DateTimeKind.Utc, l.CreatedAt.Kind));

            var before = await harness.Service.GetLogsAsync(repoId, before: cursor, limit: 10);
            Assert.Equal(new[] { "tz-00", "tz-01" }, before.Logs.Select(l => l.Id));
            Assert.All(before.Logs, l => Assert.Equal(DateTimeKind.Utc, l.CreatedAt.Kind));
        }
    }

    [Theory]
    [InlineData(DbProvider.InMemory)]
    [InlineData(DbProvider.Sqlite)]
    public async Task GetLogsAsync_DocumentProgress_HandlesSkippedFailedMultiPassAndIgnoresNoise(DbProvider provider)
    {
        await using var harness = await TestHarness.CreateAsync(provider);
        var repoId = await harness.SeedRepositoryAsync("org", "progress-repo");
        var otherRepoId = await harness.SeedRepositoryAsync("org", "other-repo");

        var t = new DateTime(2026, 4, 1, 9, 0, 0, DateTimeKind.Utc);
        var logs = new List<RepositoryProcessingLog>
        {
            // Other repo noise should never leak
            new() { Id = "other-1", RepositoryId = otherRepoId, Step = ProcessingStep.Content, Message = "Found 999 documents", CreatedAt = t },

            // Batch 1
            new() { Id = "p-01", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "Found 5 documents to generate, parallelism: 2", CreatedAt = t.AddSeconds(1) },
            // Noise that must be ignored: AI output, Tool call, Translation step, Retry line
            new() { Id = "p-02", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "Found 999 documents", IsAiOutput = true, CreatedAt = t.AddSeconds(2) },
            new() { Id = "p-03", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "Document completed (99/99)", ToolName = "WriteDoc", CreatedAt = t.AddSeconds(3) },
            new() { Id = "p-04", RepositoryId = repoId, Step = ProcessingStep.Translation, Message = "Found 50 documents to translate -> zh", CreatedAt = t.AddSeconds(4) },
            new() { Id = "p-05", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "Starting document generation (1/5): Intro", CreatedAt = t.AddSeconds(5) },
            new() { Id = "p-06", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "Retrying document (2/3) in 2000ms: Intro - HTTP 429", CreatedAt = t.AddSeconds(6) },
            new() { Id = "p-07", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "Document completed (1/5): Intro - success", CreatedAt = t.AddSeconds(7) },
            new() { Id = "p-08", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "[Skipped] Document skipped (2/5): Legacy - already exists", CreatedAt = t.AddSeconds(8) },
            new() { Id = "p-09", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "Document failed (3/5): Broken - timeout", CreatedAt = t.AddSeconds(9) }
        };

        await harness.SeedLogsAsync(logs);

        // Query only last 1 log: progress must still reflect 3/5 from full history
        var midResult = await harness.Service.GetLogsAsync(repoId, limit: 1);
        Assert.Equal(5, midResult.TotalDocuments);
        Assert.Equal(3, midResult.CompletedDocuments);
        Assert.Equal(9, midResult.TotalCount);

        // Completion summary with success/skipped/failed counts
        await harness.SeedLogsAsync(new[]
        {
            new RepositoryProcessingLog
            {
                Id = "p-10",
                RepositoryId = repoId,
                Step = ProcessingStep.Content,
                Message = "Document generation completed, success: 3, skipped: 1, failed: 1, took: 5000ms",
                CreatedAt = t.AddSeconds(10)
            }
        });

        var doneResult = await harness.Service.GetLogsAsync(repoId, limit: 1);
        Assert.Equal(5, doneResult.TotalDocuments);
        Assert.Equal(5, doneResult.CompletedDocuments);

        // Second batch (e.g. incremental regeneration) resets batch total/completed cleanly
        await harness.SeedLogsAsync(new[]
        {
            new RepositoryProcessingLog
            {
                Id = "p-11",
                RepositoryId = repoId,
                Step = ProcessingStep.Content,
                Message = "Found 2 documents to generate, parallelism: 1",
                CreatedAt = t.AddSeconds(11)
            },
            new RepositoryProcessingLog
            {
                Id = "p-12",
                RepositoryId = repoId,
                Step = ProcessingStep.Content,
                Message = "Document completed (1/2): Updated API",
                CreatedAt = t.AddSeconds(12)
            }
        });

        var secondPass = await harness.Service.GetLogsAsync(repoId, limit: 1);
        Assert.Equal(2, secondPass.TotalDocuments);
        Assert.Equal(1, secondPass.CompletedDocuments);
    }

    [Theory]
    [InlineData("Document generation completed, success: 6, skipped: 2, failed: 1, took: 1200ms", 9, 9)]
    [InlineData("Document generation completed: 11 succeeded, 1 failed, 0 skipped out of 12 in 2m 15s", 12, 12)]
    [InlineData("Document generation completed: 8 succeeded, 2 failed, 1 skipped", 11, 11)]
    public async Task GetLogsAsync_SummaryWithoutFoundMessage_DerivesTotalFromSuccessSkippedFailedCounts(
        string summaryMessage,
        int expectedTotal,
        int expectedCompleted)
    {
        await using var harness = await TestHarness.CreateAsync(DbProvider.Sqlite);
        var repoId = await harness.SeedRepositoryAsync("org", "summary-only");

        await harness.SeedLogsAsync(new[]
        {
            new RepositoryProcessingLog
            {
                Id = "s-01",
                RepositoryId = repoId,
                Step = ProcessingStep.Content,
                Message = summaryMessage,
                CreatedAt = new DateTime(2026, 4, 2, 10, 0, 0, DateTimeKind.Utc)
            }
        });

        var result = await harness.Service.GetLogsAsync(repoId, limit: 10);
        Assert.Equal(expectedTotal, result.TotalDocuments);
        Assert.Equal(expectedCompleted, result.CompletedDocuments);
    }

    [Fact]
    public async Task GetLogsAsync_Sqlite_FractionalTickJsonRoundTrip_PreservesExactCursorPagination()
    {
        await using var harness = await TestHarness.CreateAsync(DbProvider.Sqlite);
        var repoId = await harness.SeedRepositoryAsync("org", "tick-repo", status: RepositoryStatus.Processing);

        var baseTime = new DateTime(2026, 6, 15, 14, 30, 0, DateTimeKind.Utc);
        var seededLogs = new List<RepositoryProcessingLog>
        {
            new() { Id = "t-01", RepositoryId = repoId, Step = ProcessingStep.Workspace, Message = "Whole second", CreatedAt = baseTime },
            new() { Id = "t-02", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "100ms (.1)", CreatedAt = baseTime.AddTicks(1_000_000) },
            new() { Id = "t-03", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "Fractional tick A", CreatedAt = baseTime.AddTicks(1_234_567) },
            new() { Id = "t-04", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "Fractional tick B (same tick)", CreatedAt = baseTime.AddTicks(1_234_567) },
            new() { Id = "t-05", RepositoryId = repoId, Step = ProcessingStep.Content, Message = "Next tick (+1 tick)", CreatedAt = baseTime.AddTicks(1_234_568) },
            new() { Id = "t-06", RepositoryId = repoId, Step = ProcessingStep.Complete, Message = "Max sub-second tick", CreatedAt = baseTime.AddTicks(9_999_999) }
        };

        await harness.SeedLogsAsync(seededLogs);

        var webJsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var expectedIds = seededLogs.Select(l => l.Id).ToList();

        // Helper mimicking ASP.NET Core JSON serialization -> query string DateTime.TryParse round-trip
        static (DateTime parsedLocal, DateTime parsedRoundtrip, string id) RoundTripCursorViaJson(
            ProcessingLogResponse response,
            int index,
            JsonSerializerOptions options)
        {
            var apiResponse = new ProcessingLogApiResponse
            {
                Status = RepositoryStatus.Processing,
                StatusName = RepositoryStatus.Processing.ToString(),
                CurrentStep = response.CurrentStep,
                CurrentStepName = response.CurrentStep.ToString(),
                TotalDocuments = response.TotalDocuments,
                CompletedDocuments = response.CompletedDocuments,
                StartedAt = response.StartedAt,
                TotalCount = response.TotalCount,
                HasMore = response.HasMore,
                Logs = response.Logs.Select(l => new ProcessingLogApiItem
                {
                    Id = l.Id,
                    Step = l.Step,
                    StepName = l.Step.ToString(),
                    Message = l.Message,
                    IsAiOutput = l.IsAiOutput,
                    ToolName = l.ToolName,
                    CreatedAt = l.CreatedAt
                }).ToList()
            };

            var json = JsonSerializer.Serialize(apiResponse, options);
            using var doc = JsonDocument.Parse(json);
            var item = doc.RootElement.GetProperty("logs")[index];
            var rawCreatedAt = item.GetProperty("createdAt").GetString()!;
            var id = item.GetProperty("id").GetString()!;

            // Verify UTC 'Z' suffix is serialized so browsers and parsers preserve exact UTC instant
            Assert.EndsWith("Z", rawCreatedAt, StringComparison.Ordinal);

            // Parse using default DateTime.TryParse (produces DateTimeKind.Local) and RoundtripKind (DateTimeKind.Utc)
            Assert.True(DateTime.TryParse(rawCreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedLocal));
            Assert.True(DateTime.TryParse(rawCreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedRoundtrip));

            return (parsedLocal, parsedRoundtrip, id);
        }

        // 1. Walk backward with limit = 2 using JSON-roundtripped before + beforeId cursors (Local kind)
        var backwardPages = new List<List<ProcessingLogItem>>();
        var current = await harness.Service.GetLogsAsync(repoId, limit: 2);
        backwardPages.Add(current.Logs);

        while (current.HasMore)
        {
            var (beforeLocal, _, beforeId) = RoundTripCursorViaJson(current, 0, webJsonOptions);
            current = await harness.Service.GetLogsAsync(repoId, limit: 2, before: beforeLocal, beforeId: beforeId);
            backwardPages.Add(current.Logs);
        }

        backwardPages.Reverse();
        Assert.Equal(expectedIds, backwardPages.SelectMany(p => p).Select(l => l.Id));

        // 2. Walk forward with limit = 2 from the first entry using JSON-roundtripped since + sinceId cursors
        var firstPage = new ProcessingLogResponse { Logs = new List<ProcessingLogItem> { backwardPages[0][0] } };
        var (sinceCursor, _, sinceId) = RoundTripCursorViaJson(firstPage, 0, webJsonOptions);
        var forwardIds = new List<string> { sinceId };

        while (true)
        {
            var next = await harness.Service.GetLogsAsync(repoId, since: sinceCursor, limit: 2, sinceId: sinceId);
            forwardIds.AddRange(next.Logs.Select(l => l.Id));

            if (!next.HasMore)
            {
                // Verify one more poll at the very last fractional-tick cursor returns zero duplicates
                var (_, lastRoundtrip, lastId) = RoundTripCursorViaJson(next, next.Logs.Count - 1, webJsonOptions);
                var tailEnd = await harness.Service.GetLogsAsync(repoId, since: lastRoundtrip, limit: 2, sinceId: lastId);
                Assert.Empty(tailEnd.Logs);
                Assert.False(tailEnd.HasMore);
                break;
            }

            (sinceCursor, _, sinceId) = RoundTripCursorViaJson(next, next.Logs.Count - 1, webJsonOptions);
        }

        Assert.Equal(expectedIds, forwardIds);
    }

    [Fact]
    public async Task GetLogsAsync_StartingAndLegacyMessages_FillTotalDocumentsWithoutFoundLine()
    {
        await using var harness = await TestHarness.CreateAsync(DbProvider.Sqlite);
        var repoA = await harness.SeedRepositoryAsync("org", "starting-only");
        var repoB = await harness.SeedRepositoryAsync("org", "legacy-only");
        var t = new DateTime(2026, 4, 3, 10, 0, 0, DateTimeKind.Utc);

        await harness.SeedLogsAsync(new[]
        {
            new RepositoryProcessingLog
            {
                Id = "a-1",
                RepositoryId = repoA,
                Step = ProcessingStep.Content,
                Message = "Starting document generation (1/8): Overview",
                CreatedAt = t
            },
            new RepositoryProcessingLog
            {
                Id = "b-1",
                RepositoryId = repoB,
                Step = ProcessingStep.Content,
                Message = "Generating document (2/6): Legacy Guide",
                CreatedAt = t
            }
        });

        var resultA = await harness.Service.GetLogsAsync(repoA, limit: 10);
        Assert.Equal(8, resultA.TotalDocuments);
        Assert.Equal(0, resultA.CompletedDocuments);

        var resultB = await harness.Service.GetLogsAsync(repoB, limit: 10);
        Assert.Equal(6, resultB.TotalDocuments);
        Assert.Equal(0, resultB.CompletedDocuments);
    }

    [Fact]
    public async Task GetLogsAsync_EmptyRepository_ReturnsDefaults()
    {
        await using var harness = await TestHarness.CreateAsync(DbProvider.Sqlite);
        var repoId = await harness.SeedRepositoryAsync("org", "empty-repo");

        var result = await harness.Service.GetLogsAsync(repoId, limit: 100);

        Assert.Empty(result.Logs);
        Assert.Equal(0, result.TotalCount);
        Assert.False(result.HasMore);
        Assert.Null(result.StartedAt);
        Assert.Equal(ProcessingStep.Workspace, result.CurrentStep);
        Assert.Equal(0, result.TotalDocuments);
        Assert.Equal(0, result.CompletedDocuments);
    }

    [Fact]
    public async Task ProcessingLogApiService_FiltersDeletedRepos_ClampsLimit_AndMapsResponseFields()
    {
        await using var harness = await TestHarness.CreateAsync(DbProvider.InMemory);

        // Seed a deleted repository and an active repository with the same owner/repo
        await harness.SeedRepositoryAsync("acme", "deleted-only", isDeleted: true);
        await harness.SeedRepositoryAsync("acme", "widget", isDeleted: true);
        var activeRepoId = await harness.SeedRepositoryAsync("acme", "widget", isDeleted: false, status: RepositoryStatus.Processing);

        var spy = new SpyProcessingLogService(new ProcessingLogResponse
        {
            CurrentStep = ProcessingStep.Content,
            TotalDocuments = 10,
            CompletedDocuments = 4,
            StartedAt = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc),
            TotalCount = 350,
            HasMore = true,
            Logs = new List<ProcessingLogItem>
            {
                new()
                {
                    Id = "log-1",
                    Step = ProcessingStep.Content,
                    Message = "Working",
                    IsAiOutput = false,
                    ToolName = "ReadFile",
                    CreatedAt = new DateTime(2026, 5, 1, 12, 5, 0, DateTimeKind.Utc)
                }
            }
        });

        using var scope = harness.ScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IContext>();
        var api = new ProcessingLogApiService(context, spy);

        // 1. Deleted-only repo returns 404
        var notFound = await api.GetProcessingLogsAsync("acme", "deleted-only");
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(notFound);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)notFound).StatusCode);

        // 2. Active repo is matched (ignoring deleted duplicate), limit <= 0 defaults to 100
        var since = new DateTime(2026, 5, 1, 12, 1, 0, DateTimeKind.Utc);
        var before = new DateTime(2026, 5, 1, 12, 10, 0, DateTimeKind.Utc);
        var okDefault = await api.GetProcessingLogsAsync("acme", "widget", since, before, "s-1", "b-1", limit: 0);
        Assert.Equal(activeRepoId, spy.LastRepositoryId);
        Assert.Equal(100, spy.LastLimit);
        Assert.Equal(since, spy.LastSince);
        Assert.Equal(before, spy.LastBefore);
        Assert.Equal("s-1", spy.LastSinceId);
        Assert.Equal("b-1", spy.LastBeforeId);

        var okResult = Assert.IsType<Ok<ProcessingLogApiResponse>>(okDefault);
        var body = okResult.Value!;
        Assert.Equal(350, body.TotalCount);
        Assert.True(body.HasMore);
        Assert.Equal(10, body.TotalDocuments);
        Assert.Equal(4, body.CompletedDocuments);
        Assert.Equal(RepositoryStatus.Processing, body.Status);
        Assert.Single(body.Logs);

        // Verify JSON camelCase property names expected by frontend
        var json = JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(350, doc.RootElement.GetProperty("totalCount").GetInt32());
        Assert.True(doc.RootElement.GetProperty("hasMore").GetBoolean());

        // 3. Limit up to 2000 is allowed; above 2000 is clamped to 2000; negative defaults to 100
        await api.GetProcessingLogsAsync("acme", "widget", limit: 1500);
        Assert.Equal(1500, spy.LastLimit);

        await api.GetProcessingLogsAsync("acme", "widget", limit: 2000);
        Assert.Equal(2000, spy.LastLimit);

        await api.GetProcessingLogsAsync("acme", "widget", limit: 5000);
        Assert.Equal(2000, spy.LastLimit);

        await api.GetProcessingLogsAsync("acme", "widget", limit: -10);
        Assert.Equal(100, spy.LastLimit);
    }

    private sealed class SpyProcessingLogService : IProcessingLogService
    {
        private readonly ProcessingLogResponse _response;

        public SpyProcessingLogService(ProcessingLogResponse response)
        {
            _response = response;
        }

        public string? LastRepositoryId { get; private set; }
        public DateTime? LastSince { get; private set; }
        public int LastLimit { get; private set; }
        public DateTime? LastBefore { get; private set; }
        public string? LastSinceId { get; private set; }
        public string? LastBeforeId { get; private set; }

        public Task LogAsync(
            string repositoryId,
            ProcessingStep step,
            string message,
            bool isAiOutput = false,
            string? toolName = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ProcessingLogResponse> GetLogsAsync(
            string repositoryId,
            DateTime? since = null,
            int limit = 100,
            DateTime? before = null,
            string? sinceId = null,
            string? beforeId = null,
            CancellationToken cancellationToken = default)
        {
            LastRepositoryId = repositoryId;
            LastSince = since;
            LastLimit = limit;
            LastBefore = before;
            LastSinceId = sinceId;
            LastBeforeId = beforeId;
            return Task.FromResult(_response);
        }

        public Task ClearLogsAsync(string repositoryId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class TestInMemoryDbContext : MasterDbContext
    {
        public TestInMemoryDbContext(DbContextOptions<TestInMemoryDbContext> options)
            : base(options)
        {
        }
    }

    private sealed class TestHarness : IAsyncDisposable
    {
        private readonly ServiceProvider _serviceProvider;
        private readonly SqliteConnection? _sqliteConnection;

        private TestHarness(ServiceProvider serviceProvider, SqliteConnection? sqliteConnection)
        {
            _serviceProvider = serviceProvider;
            _sqliteConnection = sqliteConnection;
            ScopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();
            Service = new ProcessingLogService(ScopeFactory);
        }

        public IServiceScopeFactory ScopeFactory { get; }
        public ProcessingLogService Service { get; }

        public static async Task<TestHarness> CreateAsync(DbProvider provider)
        {
            var services = new ServiceCollection();
            SqliteConnection? sqliteConnection = null;

            if (provider == DbProvider.InMemory)
            {
                var dbName = Guid.NewGuid().ToString();
                services.AddDbContext<TestInMemoryDbContext>(options =>
                    options.UseInMemoryDatabase(dbName));
                services.AddScoped<IContext>(sp => sp.GetRequiredService<TestInMemoryDbContext>());
            }
            else
            {
                sqliteConnection = new SqliteConnection("DataSource=:memory:");
                await sqliteConnection.OpenAsync();
                services.AddDbContext<SqliteDbContext>(options =>
                    options.UseSqlite(sqliteConnection));
                services.AddScoped<IContext>(sp => sp.GetRequiredService<SqliteDbContext>());
            }

            var serviceProvider = services.BuildServiceProvider();

            if (provider == DbProvider.Sqlite)
            {
                using var scope = serviceProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<SqliteDbContext>();
                await db.Database.EnsureCreatedAsync();
            }

            return new TestHarness(serviceProvider, sqliteConnection);
        }

        public async Task<string> SeedRepositoryAsync(
            string orgName,
            string repoName,
            bool isDeleted = false,
            RepositoryStatus status = RepositoryStatus.Completed)
        {
            using var scope = ScopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<IContext>();

            var ownerId = Guid.NewGuid().ToString();
            context.Users.Add(new User
            {
                Id = ownerId,
                Name = $"user-{ownerId[..8]}",
                Email = $"{ownerId[..8]}@example.test"
            });

            var repo = new Repository
            {
                Id = Guid.NewGuid().ToString(),
                OwnerUserId = ownerId,
                GitUrl = $"https://github.com/{orgName}/{repoName}.git",
                OrgName = orgName,
                RepoName = repoName,
                Status = status,
                IsDeleted = isDeleted
            };

            context.Repositories.Add(repo);
            await context.SaveChangesAsync();
            return repo.Id;
        }

        public async Task SeedLogsAsync(IEnumerable<RepositoryProcessingLog> logs)
        {
            using var scope = ScopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<IContext>();
            context.RepositoryProcessingLogs.AddRange(logs);
            await context.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _serviceProvider.DisposeAsync();
            if (_sqliteConnection != null)
            {
                await _sqliteConnection.DisposeAsync();
            }
        }
    }
}
