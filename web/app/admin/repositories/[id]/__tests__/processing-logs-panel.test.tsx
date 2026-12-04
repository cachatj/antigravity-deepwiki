import React from "react";
import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import { render, screen, fireEvent, waitFor, act } from "@testing-library/react";
import { NextIntlClientProvider } from "next-intl";
import adminMessages from "@/i18n/messages/en/admin.json";
import {
  ProcessingStepMap,
  type ProcessingLogItem,
  type ProcessingLogResponse,
} from "@/types/repository";
import { fetchProcessingLogs } from "@/lib/repository-api";
import { ProcessingLogsPanel } from "../_components/processing-logs-panel";
import {
  classifyProcessingLog,
  mergeProcessingLogs,
} from "../_components/processing-log-utils";

vi.mock("sonner", () => ({
  toast: {
    error: vi.fn(),
    success: vi.fn(),
    warning: vi.fn(),
  },
}));

vi.mock("@/lib/repository-api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/lib/repository-api")>();
  return {
    ...actual,
    fetchProcessingLogs: vi.fn(),
  };
});

const mockedFetchProcessingLogs = vi.mocked(fetchProcessingLogs);

const intlMessages = {
  admin: adminMessages,
  common: {},
  theme: {},
  sidebar: {},
  auth: {},
  authUi: {},
  home: {},
  recommend: {},
  mindmap: {},
  ui: {},
  settings: {},
  profile: {},
  apps: {},
};

function renderPanel(props?: Partial<React.ComponentProps<typeof ProcessingLogsPanel>>) {
  return render(
    <NextIntlClientProvider locale="en" messages={intlMessages}>
      <ProcessingLogsPanel owner="acme" repo="docs-repo" {...props} />
    </NextIntlClientProvider>
  );
}

function makeLog(index: number, overrides?: Partial<ProcessingLogItem>): ProcessingLogItem {
  const baseMs = Date.parse("2026-01-15T10:00:00.000Z");
  return {
    id: `log-${index}`,
    step: 2,
    stepName: "Content",
    message: `Processing step item #${index}`,
    isAiOutput: false,
    toolName: null,
    createdAt: new Date(baseMs + index * 1000).toISOString(),
    ...overrides,
  };
}

function makeResponse(
  logs: ProcessingLogItem[],
  overrides?: Partial<ProcessingLogResponse>
): ProcessingLogResponse {
  return {
    status: 1,
    statusName: "Processing",
    currentStep: 2,
    currentStepName: "Content",
    totalDocuments: 10,
    completedDocuments: 4,
    startedAt: "2026-01-15T09:59:00.000Z",
    totalCount: logs.length,
    hasMore: false,
    logs,
    ...overrides,
  };
}

describe("processing-log-utils", () => {
  it("deduplicates by ID and preserves chronological order including equal timestamps", () => {
    const t = "2026-01-15T10:00:05.000Z";
    const existing = [
      makeLog(2, { id: "b", createdAt: t }),
      makeLog(3, { id: "c", createdAt: t }),
    ];
    const older = [
      makeLog(1, { id: "a", createdAt: t }),
      makeLog(2, { id: "b", createdAt: t }),
    ];
    const prepended = mergeProcessingLogs(existing, older, "prepend");
    expect(prepended.map((l) => l.id)).toEqual(["a", "b", "c"]);

    const newer = [
      makeLog(3, { id: "c", createdAt: t }),
      makeLog(4, { id: "d", createdAt: t }),
    ];
    const appended = mergeProcessingLogs(prepended, newer, "append");
    expect(appended.map((l) => l.id)).toEqual(["a", "b", "c", "d"]);
  });

  it("classifies errors, retries/recreates, skipped, completed, and avoids tool filename false positives", () => {
    expect(classifyProcessingLog(makeLog(1, { message: "[Error] Generation failed: HTTP 500" }))).toBe("error");
    expect(classifyProcessingLog(makeLog(2, { message: "Unhandled exception in parser" }))).toBe("error");
    expect(classifyProcessingLog(makeLog(3, { message: "[Retry] Attempt 2/3 after HTTP 429" }))).toBe("retry");
    expect(classifyProcessingLog(makeLog(4, { message: "[Recreate] Recreating empty doc [intro]" }))).toBe("retry");
    expect(classifyProcessingLog(makeLog(5, { message: "Recreating missing page overview" }))).toBe("retry");
    expect(classifyProcessingLog(makeLog(6, { message: "[Skipped] Overview already exists" }))).toBe("skipped");
    expect(classifyProcessingLog(makeLog(7, { message: "Skipped page faq (unchanged)" }))).toBe("skipped");
    expect(classifyProcessingLog(makeLog(8, { message: "Document completed (3/10): Overview [overview]" }))).toBe("completed");
    expect(
      classifyProcessingLog(
        makeLog(9, { toolName: "ReadFile", message: "Read src/error-handler.ts" })
      )
    ).toBe("tool");
  });

  it("classifies wiki-logging completion summaries with 0 failed as completed, not error", () => {
    expect(
      classifyProcessingLog(
        makeLog(10, {
          step: 3,
          stepName: "Translation",
          message: "Translation completed (en -> zh): 5 succeeded, 0 failed, 0 skipped in 12.1s",
        })
      )
    ).toBe("completed");

    expect(
      classifyProcessingLog(
        makeLog(11, {
          step: 1,
          stepName: "Catalog",
          message:
            "Catalog structure generation completed (en): planned 12 documents (18 catalog nodes) in 9.3s",
        })
      )
    ).toBe("completed");

    expect(
      classifyProcessingLog(
        makeLog(12, {
          step: 3,
          stepName: "Translation",
          message: "Translation task completed (en -> zh) for acme/docs-repo@main in 25.0s",
        })
      )
    ).toBe("completed");

    expect(
      classifyProcessingLog(
        makeLog(13, {
          step: 4,
          stepName: "MindMap",
          message:
            "Architecture mind map generation completed (en): 24 nodes (3.8 KB) in 14.2s",
        })
      )
    ).toBe("completed");

    expect(
      classifyProcessingLog(
        makeLog(14, {
          step: 4,
          stepName: "MindMap",
          message: "[mindmap] Mind map worker completed for acme/docs-repo@main (en) in 14.2s",
        })
      )
    ).toBe("completed");

    expect(
      classifyProcessingLog(
        makeLog(15, {
          step: 3,
          stepName: "Translation",
          message: "Mind map translation completed (-> zh) in 5.1s",
        })
      )
    ).toBe("completed");

    expect(
      classifyProcessingLog(
        makeLog(16, {
          step: 2,
          stepName: "Content",
          message:
            "Incremental wiki update completed (en) for 3 changed file(s) in 18.4s",
        })
      )
    ).toBe("completed");

    expect(
      classifyProcessingLog(
        makeLog(17, {
          step: 2,
          stepName: "Content",
          message:
            "[incremental] Incremental update completed for acme/docs-repo@main (abc1234..def5678): 3 changed file(s), 1 language(s) updated in 18.4s",
        })
      )
    ).toBe("completed");

    // Non-milestone zero-failure summaries must stay info while real failure counts stay error
    expect(
      classifyProcessingLog(
        makeLog(18, { message: "Summary: 5 succeeded, 0 failed, 0 skipped" })
      )
    ).toBe("info");
    expect(
      classifyProcessingLog(
        makeLog(19, { message: "Summary: 4 succeeded, 1 failed, 0 skipped" })
      )
    ).toBe("error");
    expect(
      classifyProcessingLog(
        makeLog(20, { message: "Summary: 2 succeeded, 10 failed, 0 skipped" })
      )
    ).toBe("error");
  });

  it("avoids false positives on startup timeout config and document-title keywords", () => {
    expect(
      classifyProcessingLog(
        makeLog(21, {
          message:
            "Found 12 documents to generate (parallelism: 5, maxRetries: 2, timeout: 60m)",
        })
      )
    ).toBe("info");

    expect(
      classifyProcessingLog(
        makeLog(22, {
          message:
            "Starting document generation (3/12): Exception Handling [exception-handling]",
        })
      )
    ).toBe("info");

    expect(
      classifyProcessingLog(
        makeLog(23, {
          message:
            "Starting document generation (4/12): Retry Strategy [retry-strategy]",
        })
      )
    ).toBe("info");

    expect(
      classifyProcessingLog(
        makeLog(24, {
          message:
            "Starting document generation (5/12): Error Handling & Failure Recovery [error-handling]",
        })
      )
    ).toBe("info");

    expect(
      classifyProcessingLog(
        makeLog(25, {
          step: 3,
          stepName: "Translation",
          message:
            "Translating document (2/5): Exception Handling [exception-handling] (en -> zh)",
        })
      )
    ).toBe("info");

    // Real untagged timeouts still classify as errors
    expect(
      classifyProcessingLog(
        makeLog(26, { message: "Document generation timed out after 60m" })
      )
    ).toBe("error");
    expect(
      classifyProcessingLog(
        makeLog(27, { message: "Upstream request time out while cloning repository" })
      )
    ).toBe("error");
    expect(
      classifyProcessingLog(
        makeLog(28, { message: "Agent request timed-out after 30s" })
      )
    ).toBe("error");
  });

  it("keeps normal tool paths/grep patterns as tool while escalating tool failures to error", () => {
    expect(
      classifyProcessingLog(
        makeLog(30, {
          toolName: "ReadFile",
          message: "ReadFile: src/error-handling/exception-handler.ts",
        })
      )
    ).toBe("tool");

    expect(
      classifyProcessingLog(
        makeLog(31, {
          toolName: "ReadFile",
          message: "ReadFile: docs/failure-recovery.md",
        })
      )
    ).toBe("tool");

    expect(
      classifyProcessingLog(
        makeLog(32, {
          toolName: "Grep",
          message: 'Grep: "ERROR:" in "src/**/*.cs"',
        })
      )
    ).toBe("tool");

    expect(
      classifyProcessingLog(
        makeLog(33, {
          toolName: "ReadFile",
          message: "[docs/error-handling] ReadFile: src/failed-jobs/handler.ts",
        })
      )
    ).toBe("tool");

    expect(
      classifyProcessingLog(
        makeLog(34, {
          toolName: "ReadFile",
          message: "[Error] ReadFile failed (src/missing.ts): File not found",
        })
      )
    ).toBe("error");

    expect(
      classifyProcessingLog(
        makeLog(35, {
          toolName: "Grep",
          message: "[Error] [catalog] Grep failed: Invalid regex",
        })
      )
    ).toBe("error");

    expect(
      classifyProcessingLog(
        makeLog(36, {
          toolName: "ReadFile",
          message: "ReadFile failed (src/missing.ts): Permission denied",
        })
      )
    ).toBe("error");
  });

  it("aligns ProcessingStepMap with backend enum values 0..5", () => {
    expect(ProcessingStepMap).toEqual({
      0: "Workspace",
      1: "Catalog",
      2: "Content",
      3: "Translation",
      4: "MindMap",
      5: "Complete",
    });
  });
});

describe("fetchProcessingLogs query serialization", () => {
  it("serializes cursor pagination options and preserves legacy positional signature", async () => {
    const actualApi = await vi.importActual<typeof import("@/lib/repository-api")>(
      "@/lib/repository-api"
    );
    const fetchSpy = vi.spyOn(globalThis, "fetch").mockImplementation(() =>
      Promise.resolve(
        new Response(JSON.stringify(makeResponse([])), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        })
      )
    );

    try {
      await actualApi.fetchProcessingLogs("acme", "docs-repo", {
        since: "2026-01-15T10:00:00.000Z",
        sinceId: "log-10",
        before: "2026-01-15T10:05:00.000Z",
        beforeId: "log-99",
        limit: 500,
      });

      const firstUrl = new URL(String(fetchSpy.mock.calls[0]?.[0]), "http://localhost");
      expect(firstUrl.pathname).toBe("/api/v1/repos/acme/docs-repo/processing-logs");
      expect(firstUrl.searchParams.get("since")).toBe("2026-01-15T10:00:00.000Z");
      expect(firstUrl.searchParams.get("sinceId")).toBe("log-10");
      expect(firstUrl.searchParams.get("before")).toBe("2026-01-15T10:05:00.000Z");
      expect(firstUrl.searchParams.get("beforeId")).toBe("log-99");
      expect(firstUrl.searchParams.get("limit")).toBe("500");

      const legacyDate = new Date("2026-01-15T10:01:00.000Z");
      await actualApi.fetchProcessingLogs("acme", "docs-repo", legacyDate, 250);

      const secondUrl = new URL(String(fetchSpy.mock.calls[1]?.[0]), "http://localhost");
      expect(secondUrl.searchParams.get("since")).toBe("2026-01-15T10:01:00.000Z");
      expect(secondUrl.searchParams.get("limit")).toBe("250");
    } finally {
      fetchSpy.mockRestore();
    }
  });
});

describe("ProcessingLogsPanel", () => {
  beforeEach(() => {
    mockedFetchProcessingLogs.mockReset();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("tails incrementally past 200 rows, catches up on bursts (hasMore: true), and deduplicates by ID", async () => {
    vi.useFakeTimers();

    const initialBatch = Array.from({ length: 180 }, (_, idx) => makeLog(idx + 1));
    // First tail returns a burst (50 new + 2 overlapping IDs) with hasMore: true
    const burstPage1 = [
      makeLog(179),
      makeLog(180),
      ...Array.from({ length: 50 }, (_, idx) => makeLog(181 + idx)),
    ];
    // Catch-up page returns 30 more logs with hasMore: false -> total 260 unique logs
    const burstPage2 = Array.from({ length: 30 }, (_, idx) => makeLog(231 + idx));

    mockedFetchProcessingLogs
      .mockResolvedValueOnce(
        makeResponse(initialBatch, {
          statusName: "Processing",
          totalCount: 180,
          hasMore: false,
        })
      )
      .mockResolvedValueOnce(
        makeResponse(burstPage1, {
          statusName: "Processing",
          totalCount: 260,
          hasMore: true,
        })
      )
      .mockResolvedValueOnce(
        makeResponse(burstPage2, {
          statusName: "Processing",
          totalCount: 260,
          hasMore: false,
        })
      );

    renderPanel({ repositoryStatus: "Processing" });

    // Wait for initial load microtasks to flush
    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(mockedFetchProcessingLogs).toHaveBeenNthCalledWith(1, "acme", "docs-repo", {
      limit: 500,
    });
    expect(screen.getAllByTestId("processing-log-row")).toHaveLength(180);

    // Advance 3s to trigger live incremental poll + burst catch-up
    await act(async () => {
      await vi.advanceTimersByTimeAsync(3000);
    });

    expect(mockedFetchProcessingLogs).toHaveBeenNthCalledWith(2, "acme", "docs-repo", {
      since: initialBatch[179].createdAt,
      sinceId: "log-180",
      limit: 500,
    });
    expect(mockedFetchProcessingLogs).toHaveBeenNthCalledWith(3, "acme", "docs-repo", {
      since: burstPage1[burstPage1.length - 1].createdAt,
      sinceId: "log-230",
      limit: 500,
    });

    expect(screen.getAllByTestId("processing-log-row")).toHaveLength(260);
    expect(screen.getByTestId("log-count-indicator")).toHaveTextContent("Showing 260 of 260 logs");
  });

  it("supports Load older cursor pagination (before/beforeId) and Load all", async () => {
    const newestLogs = [makeLog(8), makeLog(9), makeLog(10)];
    const middleLogs = [makeLog(5), makeLog(6), makeLog(7), makeLog(8)]; // includes duplicate log-8
    const oldestLogs = [makeLog(1), makeLog(2), makeLog(3), makeLog(4)];

    mockedFetchProcessingLogs
      .mockResolvedValueOnce(
        makeResponse(newestLogs, {
          status: 2,
          statusName: "Completed",
          totalCount: 10,
          hasMore: true,
        })
      )
      .mockResolvedValueOnce(
        makeResponse(middleLogs, {
          status: 2,
          statusName: "Completed",
          totalCount: 10,
          hasMore: true,
        })
      )
      .mockResolvedValueOnce(
        makeResponse(oldestLogs, {
          status: 2,
          statusName: "Completed",
          totalCount: 10,
          hasMore: false,
        })
      );

    renderPanel({ repositoryStatus: "Completed" });

    await waitFor(() => {
      expect(screen.getAllByTestId("processing-log-row")).toHaveLength(3);
    });

    expect(screen.getByTestId("older-logs-banner")).toHaveTextContent("7 older logs available");

    // Click "Load older logs"
    fireEvent.click(screen.getByRole("button", { name: "Load older logs" }));

    await waitFor(() => {
      expect(screen.getAllByTestId("processing-log-row")).toHaveLength(6);
    });

    expect(mockedFetchProcessingLogs).toHaveBeenNthCalledWith(2, "acme", "docs-repo", {
      before: newestLogs[0].createdAt,
      beforeId: "log-8",
      limit: 500,
    });

    // Verify chronological order after prepending + deduplicating
    const rowsAfterOlder = screen.getAllByTestId("processing-log-row");
    expect(rowsAfterOlder[0]).toHaveTextContent("Processing step item #5");
    expect(rowsAfterOlder[5]).toHaveTextContent("Processing step item #10");

    // Click "Load all" to fetch the remaining logs
    fireEvent.click(screen.getByRole("button", { name: "Load all" }));

    await waitFor(() => {
      expect(screen.getAllByTestId("processing-log-row")).toHaveLength(10);
    });

    expect(mockedFetchProcessingLogs).toHaveBeenNthCalledWith(3, "acme", "docs-repo", {
      before: middleLogs[0].createdAt,
      beforeId: "log-5",
      limit: 2000,
    });

    expect(screen.queryByTestId("older-logs-banner")).toBeNull();
    const allRows = screen.getAllByTestId("processing-log-row");
    expect(allRows[0]).toHaveTextContent("Processing step item #1");
    expect(allRows[9]).toHaveTextContent("Processing step item #10");
  });

  it("filters logs by quick pills (Errors, Skipped/Retries, Tool Calls, Progress) and search query", async () => {
    const sampleLogs: ProcessingLogItem[] = [
      makeLog(1, {
        step: 0,
        stepName: "Workspace",
        message: "Prepared workspace on branch main",
      }),
      makeLog(2, {
        step: 2,
        stepName: "Content",
        toolName: "ReadFile",
        message: "Read src/auth/error-handler.ts",
      }),
      makeLog(3, {
        step: 2,
        stepName: "Content",
        message: "[Error] Document [auth-flow] failed: HTTP 500 Internal Server Error",
      }),
      makeLog(4, {
        step: 2,
        stepName: "Content",
        message: "[Retry] Retrying [auth-flow] (attempt 2/3) after rate limit",
      }),
      makeLog(5, {
        step: 2,
        stepName: "Content",
        message: "[Skipped] Overview [overview]: already exists with content",
      }),
      makeLog(6, {
        step: 2,
        stepName: "Content",
        message: "[Recreate] Recreating empty doc [getting-started]",
      }),
      makeLog(7, {
        step: 2,
        stepName: "Content",
        message: "Document completed (3/10): Architecture [architecture] in 11.4s",
      }),
      makeLog(8, {
        step: 2,
        stepName: "Content",
        isAiOutput: true,
        message: "Drafting section summary...",
      }),
    ];

    mockedFetchProcessingLogs.mockResolvedValueOnce(
      makeResponse(sampleLogs, {
        status: 2,
        statusName: "Completed",
        totalDocuments: 10,
        completedDocuments: 10,
        totalCount: sampleLogs.length,
        hasMore: false,
      })
    );

    renderPanel({ repositoryStatus: "Completed" });

    await waitFor(() => {
      expect(screen.getAllByTestId("processing-log-row")).toHaveLength(8);
    });

    // Check filter pill counts
    expect(screen.getByTestId("log-filter-all")).toHaveTextContent("8");
    expect(screen.getByTestId("log-filter-errors")).toHaveTextContent("1");
    expect(screen.getByTestId("log-filter-skippedRetries")).toHaveTextContent("3");
    expect(screen.getByTestId("log-filter-toolCalls")).toHaveTextContent("1");
    expect(screen.getByTestId("log-filter-progress")).toHaveTextContent("2");

    // Filter: Errors
    fireEvent.click(screen.getByTestId("log-filter-errors"));
    let rows = screen.getAllByTestId("processing-log-row");
    expect(rows).toHaveLength(1);
    expect(rows[0]).toHaveAttribute("data-log-kind", "error");
    expect(rows[0]).toHaveTextContent("HTTP 500");

    // Filter: Skipped / Retries
    fireEvent.click(screen.getByTestId("log-filter-skippedRetries"));
    rows = screen.getAllByTestId("processing-log-row");
    expect(rows).toHaveLength(3);
    expect(rows.map((r) => r.getAttribute("data-log-kind"))).toEqual([
      "retry",
      "skipped",
      "retry",
    ]);

    // Combine with search query ("getting-started")
    const searchInput = screen.getByPlaceholderText(
      "Filter by filename, doc slug, tool, or error..."
    );
    fireEvent.change(searchInput, { target: { value: "getting-started" } });
    rows = screen.getAllByTestId("processing-log-row");
    expect(rows).toHaveLength(1);
    expect(rows[0]).toHaveTextContent("[Recreate] Recreating empty doc [getting-started]");

    // Clear search and switch to Tool Calls
    fireEvent.click(screen.getByRole("button", { name: "Clear search" }));
    fireEvent.click(screen.getByTestId("log-filter-toolCalls"));
    rows = screen.getAllByTestId("processing-log-row");
    expect(rows).toHaveLength(1);
    expect(rows[0]).toHaveAttribute("data-log-kind", "tool");
    expect(rows[0]).toHaveTextContent("ReadFile");
    expect(rows[0]).toHaveTextContent("src/auth/error-handler.ts");

    // Switch to All and search by filename
    fireEvent.click(screen.getByTestId("log-filter-all"));
    fireEvent.change(searchInput, { target: { value: "error-handler.ts" } });
    rows = screen.getAllByTestId("processing-log-row");
    expect(rows).toHaveLength(1);
    expect(rows[0]).toHaveTextContent("Read src/auth/error-handler.ts");
  });

  it("toggles live tailing pause/resume and pauses auto-scroll when user scrolls up", async () => {
    vi.useFakeTimers();

    mockedFetchProcessingLogs
      .mockResolvedValueOnce(
        makeResponse([makeLog(1)], { statusName: "Processing", totalCount: 1 })
      )
      .mockResolvedValueOnce(
        makeResponse([makeLog(2)], { statusName: "Processing", totalCount: 2 })
      );

    renderPanel({ repositoryStatus: "Processing" });

    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });

    // Live is enabled automatically for Processing status
    const liveButton = screen.getByRole("button", { name: /Live/i });
    expect(liveButton).toHaveAttribute("aria-pressed", "true");

    // Pause live tailing -> advancing timer should NOT trigger another fetch
    fireEvent.click(liveButton);
    expect(screen.getByRole("button", { name: /Paused/i })).toHaveAttribute("aria-pressed", "false");

    await act(async () => {
      await vi.advanceTimersByTimeAsync(9000);
    });
    expect(mockedFetchProcessingLogs).toHaveBeenCalledTimes(1);

    // Re-enabling Live immediately polls
    fireEvent.click(screen.getByRole("button", { name: /Paused/i }));
    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });
    expect(mockedFetchProcessingLogs).toHaveBeenCalledTimes(2);
    expect(screen.getAllByTestId("processing-log-row")).toHaveLength(2);

    // Simulate scrolling up in the container -> Auto-scroll pauses automatically
    const autoScrollButton = screen.getByRole("button", { name: /Auto-scroll/i });
    expect(autoScrollButton).toHaveAttribute("aria-pressed", "true");

    const scrollContainer = screen.getByTestId("processing-logs-scroll-container");
    Object.defineProperty(scrollContainer, "scrollHeight", { value: 1200, configurable: true });
    Object.defineProperty(scrollContainer, "clientHeight", { value: 400, configurable: true });
    Object.defineProperty(scrollContainer, "scrollTop", { value: 100, writable: true, configurable: true });

    fireEvent.scroll(scrollContainer);
    expect(autoScrollButton).toHaveAttribute("aria-pressed", "false");
  });

  it("renders 6-step processing flow accurately for Translation (3), MindMap (4), Failed states, and Complete (5)", async () => {
    // 1. Translation (3) in progress: Complete (5) must remain pending
    mockedFetchProcessingLogs.mockResolvedValueOnce(
      makeResponse(
        [
          makeLog(1, {
            step: 3,
            stepName: "Translation",
            message: "Translating document (1/5): Overview [overview] (en -> zh)",
          }),
        ],
        {
          status: 1,
          statusName: "Processing",
          currentStep: 3,
          currentStepName: "Translation",
        }
      )
    );

    const { unmount } = renderPanel({ repositoryStatus: "Processing" });

    await waitFor(() => {
      expect(screen.getByTestId("processing-step-3")).toHaveAttribute(
        "data-step-state",
        "active"
      );
    });

    expect(screen.getByTestId("processing-step-0")).toHaveAttribute("data-step-state", "done");
    expect(screen.getByTestId("processing-step-1")).toHaveAttribute("data-step-state", "done");
    expect(screen.getByTestId("processing-step-2")).toHaveAttribute("data-step-state", "done");
    expect(screen.getByTestId("processing-step-3")).toHaveTextContent("Translate documents");
    expect(screen.getByTestId("processing-step-3")).toHaveTextContent("In progress");
    expect(screen.getByTestId("processing-step-4")).toHaveAttribute("data-step-state", "pending");
    expect(screen.getByTestId("processing-step-5")).toHaveAttribute("data-step-state", "pending");
    expect(screen.getByTestId("processing-step-5")).toHaveTextContent("Pending");
    expect(screen.getAllByText("Translation").length).toBeGreaterThanOrEqual(1);
    unmount();

    // 2. MindMap (4) in progress: Complete (5) must NEVER be Done while MindMap is running
    mockedFetchProcessingLogs.mockResolvedValueOnce(
      makeResponse(
        [
          makeLog(2, {
            step: 4,
            stepName: "MindMap",
            message: "Starting architecture mind map generation (en)",
          }),
        ],
        {
          status: 1,
          statusName: "Processing",
          currentStep: 4,
          currentStepName: "MindMap",
        }
      )
    );

    const mindMapRender = renderPanel({ repositoryStatus: "Processing" });

    await waitFor(() => {
      expect(screen.getByTestId("processing-step-4")).toHaveAttribute(
        "data-step-state",
        "active"
      );
    });

    expect(screen.getByTestId("processing-step-3")).toHaveAttribute("data-step-state", "done");
    expect(screen.getByTestId("processing-step-4")).toHaveTextContent("Generate mind map");
    expect(screen.getByTestId("processing-step-4")).toHaveTextContent("In progress");
    expect(screen.getByTestId("processing-step-5")).toHaveAttribute("data-step-state", "pending");
    expect(screen.getByTestId("processing-step-5")).not.toHaveTextContent("Done");
    expect(screen.getAllByText("Mind Map").length).toBeGreaterThanOrEqual(1);
    mindMapRender.unmount();

    // 3. MindMap (4) failed: MindMap step must show Failed and Complete remains pending
    mockedFetchProcessingLogs.mockResolvedValueOnce(
      makeResponse(
        [
          makeLog(3, {
            step: 4,
            stepName: "MindMap",
            message: "[Error] [mindmap] Architecture mind map generation failed",
          }),
        ],
        {
          status: 3,
          statusName: "Failed",
          currentStep: 4,
          currentStepName: "MindMap",
        }
      )
    );

    const mindMapFailedRender = renderPanel({ repositoryStatus: "Failed" });

    await waitFor(() => {
      expect(screen.getByTestId("processing-step-4")).toHaveAttribute(
        "data-step-state",
        "failed"
      );
    });

    expect(screen.getByTestId("processing-step-3")).toHaveAttribute("data-step-state", "done");
    expect(screen.getByTestId("processing-step-4")).toHaveTextContent("Failed");
    expect(screen.getByTestId("processing-step-5")).toHaveAttribute("data-step-state", "pending");
    mindMapFailedRender.unmount();

    // 4. Translation (3) failed: Translation step shows Failed, MindMap & Complete remain pending
    mockedFetchProcessingLogs.mockResolvedValueOnce(
      makeResponse(
        [
          makeLog(4, {
            step: 3,
            stepName: "Translation",
            message: "[Error] Wiki translation failed (en -> zh)",
          }),
        ],
        {
          status: 3,
          statusName: "Failed",
          currentStep: 3,
          currentStepName: "Translation",
        }
      )
    );

    const translationFailedRender = renderPanel({ repositoryStatus: "Failed" });

    await waitFor(() => {
      expect(screen.getByTestId("processing-step-3")).toHaveAttribute(
        "data-step-state",
        "failed"
      );
    });

    expect(screen.getByTestId("processing-step-2")).toHaveAttribute("data-step-state", "done");
    expect(screen.getByTestId("processing-step-3")).toHaveTextContent("Failed");
    expect(screen.getByTestId("processing-step-4")).toHaveAttribute("data-step-state", "pending");
    expect(screen.getByTestId("processing-step-5")).toHaveAttribute("data-step-state", "pending");
    translationFailedRender.unmount();

    // 5. Complete (5) completed: all 6 steps are done
    mockedFetchProcessingLogs.mockResolvedValueOnce(
      makeResponse(
        [
          makeLog(5, {
            step: 5,
            stepName: "Complete",
            message: "Repository processing completed for acme/docs-repo in 2m 10s",
          }),
        ],
        {
          status: 2,
          statusName: "Completed",
          currentStep: 5,
          currentStepName: "Complete",
        }
      )
    );

    renderPanel({ repositoryStatus: "Completed" });

    await waitFor(() => {
      expect(screen.getByTestId("processing-step-5")).toHaveAttribute(
        "data-step-state",
        "done"
      );
    });

    for (let i = 0; i <= 5; i += 1) {
      expect(screen.getByTestId(`processing-step-${i}`)).toHaveAttribute(
        "data-step-state",
        "done"
      );
    }
    expect(screen.getAllByText("Complete").length).toBeGreaterThanOrEqual(1);
  });
});
