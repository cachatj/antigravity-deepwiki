import React from "react";
import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import { render, screen, fireEvent, waitFor, act } from "@testing-library/react";
import { NextIntlClientProvider } from "next-intl";
import adminMessages from "@/i18n/messages/en/admin.json";
import type { ProcessingLogItem, ProcessingLogResponse } from "@/types/repository";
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
});
