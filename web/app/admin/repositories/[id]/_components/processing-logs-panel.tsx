"use client";

import React, { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useLocale } from "next-intl";
import { toast } from "sonner";
import {
  Activity,
  AlertCircle,
  ArrowDownToLine,
  CheckCircle2,
  ChevronUp,
  Clock3,
  Loader2,
  Pause,
  Play,
  RefreshCw,
  RotateCcw,
  Search,
  SkipForward,
  Wrench,
  X,
} from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Progress } from "@/components/ui/progress";
import { useTranslations } from "@/hooks/use-translations";
import { fetchProcessingLogs } from "@/lib/repository-api";
import type {
  ProcessingLogItem,
  ProcessingLogResponse,
  ProcessingStep,
  RepositoryStatus,
} from "@/types/repository";
import {
  classifyProcessingLog,
  computeFilterCounts,
  formatElapsedDuration,
  isActiveProcessingStatus,
  matchesLogFilter,
  mergeProcessingLogs,
  type ProcessingLogFilter,
  type ProcessingLogKind,
} from "./processing-log-utils";
import { statusBadgeClass } from "./utils";

const DEFAULT_INITIAL_LIMIT = 500;
const DEFAULT_OLDER_PAGE_LIMIT = 500;
const DEFAULT_LOAD_ALL_LIMIT = 2000;
const DEFAULT_TAIL_PAGE_LIMIT = 500;
const DEFAULT_POLL_INTERVAL_MS = 3000;
const MAX_CATCHUP_PAGES = 20;
const MAX_LOAD_ALL_PAGES = 25;
const AUTO_SCROLL_BOTTOM_THRESHOLD_PX = 48;

interface ProcessingLogMeta {
  status: number;
  statusName: RepositoryStatus;
  currentStep: number;
  currentStepName: ProcessingStep;
  totalDocuments: number;
  completedDocuments: number;
  startedAt: string | null;
}

export interface ProcessingLogsSummary {
  loadedCount: number;
  totalCount: number;
  statusName?: string;
}

export interface ProcessingLogsPanelProps {
  owner: string;
  repo: string;
  repositoryStatus?: string;
  reloadKey?: number;
  pollIntervalMs?: number;
  initialLimit?: number;
  olderPageLimit?: number;
  loadAllPageLimit?: number;
  tailPageLimit?: number;
  onSummaryChange?: (summary: ProcessingLogsSummary) => void;
}

function extractMeta(response: ProcessingLogResponse): ProcessingLogMeta {
  return {
    status: response.status,
    statusName: response.statusName,
    currentStep: response.currentStep,
    currentStepName: response.currentStepName,
    totalDocuments: response.totalDocuments,
    completedDocuments: response.completedDocuments,
    startedAt: response.startedAt ?? null,
  };
}

function computeHasOlderFromResponse(
  response: ProcessingLogResponse,
  loadedCount: number
): boolean {
  if (response.hasMore !== undefined) {
    return Boolean(response.hasMore);
  }
  if (response.totalCount !== undefined) {
    return response.totalCount > loadedCount;
  }
  return false;
}

function getStepBadgeClass(stepName: string): string {
  switch (stepName.toLowerCase()) {
    case "workspace":
      return "border-slate-300/70 bg-slate-100 text-slate-700 dark:border-slate-700 dark:bg-slate-800/80 dark:text-slate-300";
    case "catalog":
      return "border-sky-300/70 bg-sky-100 text-sky-800 dark:border-sky-800 dark:bg-sky-950/60 dark:text-sky-300";
    case "content":
      return "border-indigo-300/70 bg-indigo-100 text-indigo-800 dark:border-indigo-800 dark:bg-indigo-950/60 dark:text-indigo-300";
    case "translation":
      return "border-violet-300/70 bg-violet-100 text-violet-800 dark:border-violet-800 dark:bg-violet-950/60 dark:text-violet-300";
    case "mindmap":
      return "border-amber-300/70 bg-amber-100 text-amber-800 dark:border-amber-800 dark:bg-amber-950/60 dark:text-amber-300";
    case "complete":
      return "border-emerald-300/70 bg-emerald-100 text-emerald-800 dark:border-emerald-800 dark:bg-emerald-950/60 dark:text-emerald-300";
    default:
      return "border-border bg-muted text-muted-foreground";
  }
}

function getRowVisualClasses(kind: ProcessingLogKind): string {
  switch (kind) {
    case "error":
      return "border-l-2 border-l-red-500 bg-red-500/5 hover:bg-red-500/10 dark:bg-red-950/25 dark:hover:bg-red-950/40";
    case "retry":
      return "border-l-2 border-l-amber-500 bg-amber-500/5 hover:bg-amber-500/10 dark:bg-amber-950/20 dark:hover:bg-amber-950/35";
    case "skipped":
      return "border-l-2 border-l-yellow-500 bg-yellow-500/5 hover:bg-yellow-500/10 dark:bg-yellow-950/20 dark:hover:bg-yellow-950/35";
    case "completed":
      return "border-l-2 border-l-emerald-500 bg-emerald-500/5 hover:bg-emerald-500/10 dark:bg-emerald-950/20 dark:hover:bg-emerald-950/35";
    case "tool":
      return "border-l-2 border-l-purple-500/70 hover:bg-purple-500/5 dark:hover:bg-purple-950/20";
    default:
      return "border-l-2 border-l-transparent hover:bg-muted/40";
  }
}

export function ProcessingLogsPanel({
  owner,
  repo,
  repositoryStatus,
  reloadKey = 0,
  pollIntervalMs = DEFAULT_POLL_INTERVAL_MS,
  initialLimit = DEFAULT_INITIAL_LIMIT,
  olderPageLimit = DEFAULT_OLDER_PAGE_LIMIT,
  loadAllPageLimit = DEFAULT_LOAD_ALL_LIMIT,
  tailPageLimit = DEFAULT_TAIL_PAGE_LIMIT,
  onSummaryChange,
}: ProcessingLogsPanelProps) {
  const t = useTranslations();
  const locale = useLocale();

  const [meta, setMeta] = useState<ProcessingLogMeta | null>(null);
  const [logs, setLogs] = useState<ProcessingLogItem[]>([]);
  const [totalCount, setTotalCount] = useState<number>(0);
  const [hasOlderLogs, setHasOlderLogs] = useState(false);

  const [initialLoading, setInitialLoading] = useState(false);
  const [refreshing, setRefreshing] = useState(false);
  const [loadingOlder, setLoadingOlder] = useState(false);
  const [loadingAll, setLoadingAll] = useState(false);

  const [isLive, setIsLive] = useState(() => isActiveProcessingStatus(repositoryStatus));
  const [autoScroll, setAutoScroll] = useState(true);
  const [activeFilter, setActiveFilter] = useState<ProcessingLogFilter>("all");
  const [searchQuery, setSearchQuery] = useState("");
  const [nowMs, setNowMs] = useState(() => Date.now());

  const logsRef = useRef<ProcessingLogItem[]>([]);
  const autoScrollRef = useRef(true);
  const inFlightTailRef = useRef(false);
  const inFlightOlderRef = useRef(false);
  const mountedRef = useRef(true);
  const requestEpochRef = useRef(0);
  const userPausedLiveRef = useRef(false);
  const userForcedLiveRef = useRef(false);
  const isProgrammaticScrollRef = useRef(false);
  const scrollContainerRef = useRef<HTMLDivElement | null>(null);
  const onSummaryChangeRef = useRef(onSummaryChange);

  useEffect(() => {
    onSummaryChangeRef.current = onSummaryChange;
  }, [onSummaryChange]);

  useEffect(() => {
    autoScrollRef.current = autoScroll;
  }, [autoScroll]);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  const notifySummary = useCallback((loaded: number, total: number, statusName?: string) => {
    onSummaryChangeRef.current?.({
      loadedCount: loaded,
      totalCount: total,
      statusName,
    });
  }, []);

  const scrollToBottom = useCallback(() => {
    const el = scrollContainerRef.current;
    if (!el) return;
    el.scrollTop = el.scrollHeight;
    requestAnimationFrame(() => {
      const current = scrollContainerRef.current;
      if (current && autoScrollRef.current) {
        current.scrollTop = current.scrollHeight;
      }
    });
  }, []);

  const preserveScrollOnPrepend = useCallback((prevScrollHeight: number, prevScrollTop: number) => {
    requestAnimationFrame(() => {
      const el = scrollContainerRef.current;
      if (!el) return;
      isProgrammaticScrollRef.current = true;
      const delta = el.scrollHeight - prevScrollHeight;
      if (delta > 0) {
        el.scrollTop = prevScrollTop + delta;
      }
      requestAnimationFrame(() => {
        isProgrammaticScrollRef.current = false;
      });
    });
  }, []);

  const loadInitialLogs = useCallback(async () => {
    if (!owner || !repo) return;

    const epoch = ++requestEpochRef.current;
    inFlightTailRef.current = false;
    inFlightOlderRef.current = false;
    setInitialLoading(true);

    try {
      const response = await fetchProcessingLogs(owner, repo, { limit: initialLimit });
      if (!mountedRef.current || epoch !== requestEpochRef.current) return;

      const deduped = mergeProcessingLogs([], response.logs, "append");
      const nextMeta = extractMeta(response);
      const nextTotal = Math.max(response.totalCount ?? 0, deduped.length);
      const nextHasOlder = computeHasOlderFromResponse(response, deduped.length);

      logsRef.current = deduped;
      setLogs(deduped);
      setMeta(nextMeta);
      setTotalCount(nextTotal);
      setHasOlderLogs(nextHasOlder);
      setNowMs(Date.now());
      notifySummary(deduped.length, nextTotal, nextMeta.statusName);

      const active = isActiveProcessingStatus(nextMeta.statusName);
      if (active && !userPausedLiveRef.current) {
        setIsLive(true);
      } else if (!active && !userForcedLiveRef.current) {
        setIsLive(false);
      }

      if (autoScrollRef.current && deduped.length > 0) {
        scrollToBottom();
      }
    } catch (error) {
      if (!mountedRef.current || epoch !== requestEpochRef.current) return;
      console.error("Failed to load processing logs:", error);
      toast.error(t("admin.repositories.management.toasts.loadLogsFailed"));
    } finally {
      if (mountedRef.current && epoch === requestEpochRef.current) {
        setInitialLoading(false);
      }
    }
  }, [owner, repo, initialLimit, notifySummary, scrollToBottom, t]);

  const pollLatestLogs = useCallback(
    async (options?: { showErrorToast?: boolean }) => {
      if (!owner || !repo || inFlightTailRef.current) return;

      const epoch = requestEpochRef.current;
      inFlightTailRef.current = true;
      setRefreshing(true);

      try {
        const currentLogs = logsRef.current;

        if (currentLogs.length === 0) {
          const response = await fetchProcessingLogs(owner, repo, { limit: initialLimit });
          if (!mountedRef.current || epoch !== requestEpochRef.current) return;

          const deduped = mergeProcessingLogs([], response.logs, "append");
          const nextMeta = extractMeta(response);
          const nextTotal = Math.max(response.totalCount ?? 0, deduped.length);
          const nextHasOlder = computeHasOlderFromResponse(response, deduped.length);

          logsRef.current = deduped;
          setLogs(deduped);
          setMeta(nextMeta);
          setTotalCount(nextTotal);
          setHasOlderLogs(nextHasOlder);
          setNowMs(Date.now());
          notifySummary(deduped.length, nextTotal, nextMeta.statusName);

          if (!isActiveProcessingStatus(nextMeta.statusName) && !userForcedLiveRef.current) {
            setIsLive(false);
          }

          if (autoScrollRef.current && deduped.length > 0) {
            scrollToBottom();
          }
          return;
        }

        let cursor = currentLogs[currentLogs.length - 1];
        const collected: ProcessingLogItem[] = [];
        let latestResponse: ProcessingLogResponse | null = null;
        let pages = 0;

        while (pages < MAX_CATCHUP_PAGES) {
          pages += 1;
          const response = await fetchProcessingLogs(owner, repo, {
            since: cursor.createdAt,
            sinceId: cursor.id,
            limit: tailPageLimit,
          });
          if (!mountedRef.current || epoch !== requestEpochRef.current) return;

          latestResponse = response;

          // Detect if backend logs were reset/regenerated (fewer total logs than loaded)
          if (
            pages === 1 &&
            response.totalCount !== undefined &&
            response.totalCount < currentLogs.length &&
            response.logs.length === 0
          ) {
            inFlightTailRef.current = false;
            setRefreshing(false);
            await loadInitialLogs();
            return;
          }

          if (response.logs.length > 0) {
            collected.push(...response.logs);
            const lastItem = response.logs[response.logs.length - 1];
            if (lastItem.id === cursor.id) {
              break;
            }
            cursor = lastItem;
          }

          if (!response.hasMore || response.logs.length === 0) {
            break;
          }
        }

        if (latestResponse) {
          const nextMeta = extractMeta(latestResponse);
          const merged =
            collected.length > 0
              ? mergeProcessingLogs(logsRef.current, collected, "append")
              : logsRef.current;
          const hadNewLogs = merged.length !== logsRef.current.length;
          const nextTotal = Math.max(latestResponse.totalCount ?? 0, merged.length);

          if (hadNewLogs) {
            logsRef.current = merged;
            setLogs(merged);
          }
          setMeta(nextMeta);
          setTotalCount(nextTotal);
          setNowMs(Date.now());
          notifySummary(merged.length, nextTotal, nextMeta.statusName);

          if (!isActiveProcessingStatus(nextMeta.statusName) && !userForcedLiveRef.current) {
            setIsLive(false);
          }

          if (hadNewLogs && autoScrollRef.current) {
            scrollToBottom();
          }
        }
      } catch (error) {
        if (!mountedRef.current || epoch !== requestEpochRef.current) return;
        console.error("Failed to poll processing logs:", error);
        if (options?.showErrorToast) {
          toast.error(t("admin.repositories.management.toasts.loadLogsFailed"));
        }
      } finally {
        if (epoch === requestEpochRef.current) {
          inFlightTailRef.current = false;
          if (mountedRef.current) {
            setRefreshing(false);
          }
        }
      }
    },
    [owner, repo, initialLimit, tailPageLimit, loadInitialLogs, notifySummary, scrollToBottom, t]
  );

  const handleLoadOlder = useCallback(async () => {
    if (!owner || !repo || inFlightOlderRef.current || !hasOlderLogs) return;
    const currentLogs = logsRef.current;
    if (currentLogs.length === 0) return;

    const epoch = requestEpochRef.current;
    inFlightOlderRef.current = true;
    setLoadingOlder(true);

    const scrollEl = scrollContainerRef.current;
    const prevScrollHeight = scrollEl?.scrollHeight ?? 0;
    const prevScrollTop = scrollEl?.scrollTop ?? 0;

    try {
      const oldest = currentLogs[0];
      const response = await fetchProcessingLogs(owner, repo, {
        before: oldest.createdAt,
        beforeId: oldest.id,
        limit: olderPageLimit,
      });
      if (!mountedRef.current || epoch !== requestEpochRef.current) return;

      const merged = mergeProcessingLogs(logsRef.current, response.logs, "prepend");
      const nextTotal = Math.max(response.totalCount ?? 0, merged.length);
      const nextHasOlder =
        response.logs.length > 0 && computeHasOlderFromResponse(response, merged.length);

      logsRef.current = merged;
      setLogs(merged);
      setTotalCount(nextTotal);
      setHasOlderLogs(nextHasOlder);
      notifySummary(merged.length, nextTotal, meta?.statusName);

      if (scrollEl && response.logs.length > 0) {
        preserveScrollOnPrepend(prevScrollHeight, prevScrollTop);
      }
    } catch (error) {
      if (!mountedRef.current || epoch !== requestEpochRef.current) return;
      console.error("Failed to load older processing logs:", error);
      toast.error(t("admin.repositories.management.toasts.loadLogsFailed"));
    } finally {
      if (epoch === requestEpochRef.current) {
        inFlightOlderRef.current = false;
        if (mountedRef.current) {
          setLoadingOlder(false);
        }
      }
    }
  }, [
    owner,
    repo,
    hasOlderLogs,
    olderPageLimit,
    meta?.statusName,
    notifySummary,
    preserveScrollOnPrepend,
    t,
  ]);

  const handleLoadAll = useCallback(async () => {
    if (!owner || !repo || inFlightOlderRef.current || !hasOlderLogs) return;
    if (logsRef.current.length === 0) return;

    const epoch = requestEpochRef.current;
    inFlightOlderRef.current = true;
    setLoadingAll(true);

    const scrollEl = scrollContainerRef.current;
    const prevScrollHeight = scrollEl?.scrollHeight ?? 0;
    const prevScrollTop = scrollEl?.scrollTop ?? 0;

    try {
      let pages = 0;
      let more = true;

      while (more && pages < MAX_LOAD_ALL_PAGES) {
        const currentLogs = logsRef.current;
        if (currentLogs.length === 0) break;

        pages += 1;
        const oldest = currentLogs[0];
        const response = await fetchProcessingLogs(owner, repo, {
          before: oldest.createdAt,
          beforeId: oldest.id,
          limit: loadAllPageLimit,
        });
        if (!mountedRef.current || epoch !== requestEpochRef.current) return;

        if (response.logs.length === 0) {
          more = false;
          setHasOlderLogs(false);
          break;
        }

        const merged = mergeProcessingLogs(logsRef.current, response.logs, "prepend");
        const nextTotal = Math.max(response.totalCount ?? 0, merged.length);
        const cursorAdvanced = merged[0]?.id !== oldest.id;
        more = cursorAdvanced && computeHasOlderFromResponse(response, merged.length);

        logsRef.current = merged;
        setLogs(merged);
        setTotalCount(nextTotal);
        setHasOlderLogs(more);
        notifySummary(merged.length, nextTotal, meta?.statusName);
      }

      if (scrollEl) {
        preserveScrollOnPrepend(prevScrollHeight, prevScrollTop);
      }
    } catch (error) {
      if (!mountedRef.current || epoch !== requestEpochRef.current) return;
      console.error("Failed to load all processing logs:", error);
      toast.error(t("admin.repositories.management.toasts.loadLogsFailed"));
    } finally {
      if (epoch === requestEpochRef.current) {
        inFlightOlderRef.current = false;
        if (mountedRef.current) {
          setLoadingAll(false);
        }
      }
    }
  }, [
    owner,
    repo,
    hasOlderLogs,
    loadAllPageLimit,
    meta?.statusName,
    notifySummary,
    preserveScrollOnPrepend,
    t,
  ]);

  // Initial load on mount / repo change / reloadKey bump
  useEffect(() => {
    userPausedLiveRef.current = false;
    void loadInitialLogs();
  }, [loadInitialLogs, reloadKey]);

  // Live incremental tailing timer
  useEffect(() => {
    if (!isLive || !owner || !repo) return;

    const timer = setInterval(() => {
      void pollLatestLogs();
    }, pollIntervalMs);

    return () => clearInterval(timer);
  }, [isLive, owner, repo, pollIntervalMs, pollLatestLogs]);

  const effectiveStatus = meta?.statusName ?? repositoryStatus ?? "";
  const isActivelyProcessing = isActiveProcessingStatus(effectiveStatus);

  // Elapsed timer while actively processing
  useEffect(() => {
    if (!isActivelyProcessing || !meta?.startedAt) return;

    const timer = setInterval(() => {
      setNowMs(Date.now());
    }, 1000);

    return () => clearInterval(timer);
  }, [isActivelyProcessing, meta?.startedAt]);

  const handleToggleLive = () => {
    setIsLive((prev) => {
      const next = !prev;
      if (next) {
        userPausedLiveRef.current = false;
        userForcedLiveRef.current = !isActivelyProcessing;
        void pollLatestLogs();
      } else {
        userPausedLiveRef.current = isActivelyProcessing;
        userForcedLiveRef.current = false;
      }
      return next;
    });
  };

  const handleToggleAutoScroll = () => {
    setAutoScroll((prev) => {
      const next = !prev;
      if (next) {
        scrollToBottom();
      }
      return next;
    });
  };

  const handleContainerScroll = () => {
    if (isProgrammaticScrollRef.current) return;
    const el = scrollContainerRef.current;
    if (!el) return;
    const distanceFromBottom = el.scrollHeight - el.scrollTop - el.clientHeight;
    if (distanceFromBottom > AUTO_SCROLL_BOTTOM_THRESHOLD_PX && autoScrollRef.current) {
      setAutoScroll(false);
    }
  };

  const handleManualRefresh = () => {
    void pollLatestLogs({ showErrorToast: true });
  };

  const logProgress = useMemo(() => {
    const total = meta?.totalDocuments ?? 0;
    const completed = meta?.completedDocuments ?? 0;
    return {
      total,
      completed,
      percent: total > 0 ? Math.min(100, Math.round((completed / total) * 100)) : 0,
    };
  }, [meta]);

  const processingFlow = useMemo(() => {
    const steps: { index: number; key: ProcessingStep; label: string }[] = [
      { index: 0, key: "Workspace", label: t("admin.repositories.management.steps.prepareWorkspace") },
      { index: 1, key: "Catalog", label: t("admin.repositories.management.steps.buildCatalog") },
      { index: 2, key: "Content", label: t("admin.repositories.management.steps.generateDocs") },
      { index: 3, key: "Translation", label: t("admin.repositories.management.steps.translateDocs") },
      { index: 4, key: "MindMap", label: t("admin.repositories.management.steps.generateMindMap") },
      { index: 5, key: "Complete", label: t("admin.repositories.management.steps.archiveComplete") },
    ];
    const currentStep = meta?.currentStep ?? -1;
    const failed = effectiveStatus.toLowerCase() === "failed";
    const completed = effectiveStatus.toLowerCase() === "completed";

    return steps.map((step) => {
      if (completed) {
        return { ...step, state: "done" as const };
      }
      if (failed && step.index === currentStep) {
        return { ...step, state: "failed" as const };
      }
      if (step.index < currentStep) {
        return { ...step, state: "done" as const };
      }
      if (step.index === currentStep) {
        return { ...step, state: "active" as const };
      }
      return { ...step, state: "pending" as const };
    });
  }, [meta?.currentStep, effectiveStatus, t]);

  const filterCounts = useMemo(() => computeFilterCounts(logs), [logs]);

  const filteredLogs = useMemo(
    () => logs.filter((log) => matchesLogFilter(log, activeFilter, searchQuery)),
    [logs, activeFilter, searchQuery]
  );

  const isFiltered = activeFilter !== "all" || searchQuery.trim().length > 0;
  const effectiveTotalCount = Math.max(totalCount, logs.length);
  const remainingOlderCount = Math.max(0, effectiveTotalCount - logs.length);
  const latestLog = logs.length > 0 ? logs[logs.length - 1] : null;
  const elapsedDisplay = formatElapsedDuration(meta?.startedAt, nowMs);

  const getLocalizedStepName = useCallback(
    (stepName: string) => {
      const key = stepName.toLowerCase();
      if (
        key === "workspace" ||
        key === "catalog" ||
        key === "content" ||
        key === "translation" ||
        key === "mindmap" ||
        key === "complete"
      ) {
        return t(`admin.repositories.management.logViewer.stepNames.${key}`);
      }
      return stepName;
    },
    [t]
  );

  const getLocalizedStatusLabel = useCallback(
    (status: string) => {
      switch (status.toLowerCase()) {
        case "pending":
          return t("admin.repositories.pending");
        case "processing":
          return t("admin.repositories.processing");
        case "completed":
          return t("admin.repositories.completed");
        case "failed":
          return t("admin.repositories.failed");
        default:
          return status;
      }
    },
    [t]
  );

  const formatLogTimestamp = useCallback(
    (iso: string) => {
      const date = new Date(iso);
      if (Number.isNaN(date.getTime())) return iso;
      return date.toLocaleTimeString(locale, {
        hour: "2-digit",
        minute: "2-digit",
        second: "2-digit",
      });
    },
    [locale]
  );

  const formatFullTimestamp = useCallback(
    (iso: string) => {
      const date = new Date(iso);
      if (Number.isNaN(date.getTime())) return iso;
      return date.toLocaleString(locale);
    },
    [locale]
  );

  const filterPills: {
    id: ProcessingLogFilter;
    label: string;
    count: number;
    accentClass?: string;
  }[] = [
    {
      id: "all",
      label: t("admin.repositories.management.logViewer.filters.all"),
      count: filterCounts.all,
    },
    {
      id: "errors",
      label: t("admin.repositories.management.logViewer.filters.errors"),
      count: filterCounts.errors,
      accentClass:
        filterCounts.errors > 0
          ? "text-red-600 dark:text-red-400"
          : undefined,
    },
    {
      id: "skippedRetries",
      label: t("admin.repositories.management.logViewer.filters.skippedRetries"),
      count: filterCounts.skippedRetries,
      accentClass:
        filterCounts.skippedRetries > 0
          ? "text-amber-600 dark:text-amber-400"
          : undefined,
    },
    {
      id: "toolCalls",
      label: t("admin.repositories.management.logViewer.filters.toolCalls"),
      count: filterCounts.toolCalls,
      accentClass:
        filterCounts.toolCalls > 0
          ? "text-purple-600 dark:text-purple-400"
          : undefined,
    },
    {
      id: "progress",
      label: t("admin.repositories.management.logViewer.filters.progress"),
      count: filterCounts.progress,
    },
  ];

  return (
    <div className="space-y-4">
      {/* Compact Active Processing Summary Header */}
      <Card className="p-4 transition-all duration-300 hover:shadow-sm">
          <div className="flex flex-wrap items-start justify-between gap-3">
            <div className="space-y-1.5">
              <div className="flex flex-wrap items-center gap-2">
                <h3 className="font-semibold">
                  {t("admin.repositories.management.logsTitle")}
                </h3>
                {effectiveStatus && (
                  <span
                    className={`inline-flex items-center gap-1.5 rounded-full px-2.5 py-0.5 text-xs font-medium ${statusBadgeClass(effectiveStatus)}`}
                  >
                    {isActivelyProcessing && (
                      <Loader2 className="h-3 w-3 animate-spin" />
                    )}
                    {getLocalizedStatusLabel(effectiveStatus)}
                  </span>
                )}
                {meta?.currentStepName && (
                  <Badge
                    variant="outline"
                    className={`text-xs ${getStepBadgeClass(meta.currentStepName)}`}
                  >
                    {getLocalizedStepName(meta.currentStepName)}
                  </Badge>
                )}
                {elapsedDisplay && (
                  <span
                    data-testid="processing-elapsed"
                    className="inline-flex items-center gap-1 text-xs text-muted-foreground"
                  >
                    <Clock3 className="h-3.5 w-3.5" />
                    {t("admin.repositories.management.logViewer.elapsed")}: {elapsedDisplay}
                  </span>
                )}
              </div>

              <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted-foreground">
                {meta && (
                  <span>
                    {t("admin.repositories.management.currentStepProgress", {
                      step: getLocalizedStepName(meta.currentStepName),
                      completed: meta.completedDocuments,
                      total: meta.totalDocuments,
                    })}
                  </span>
                )}
                <span data-testid="log-count-indicator" className="font-medium text-foreground/80">
                  {isFiltered
                    ? t("admin.repositories.management.logViewer.showingFilteredCount", {
                        filtered: filteredLogs.length,
                        loaded: logs.length,
                        total: effectiveTotalCount,
                      })
                    : t("admin.repositories.management.logViewer.showingCount", {
                        shown: logs.length,
                        total: effectiveTotalCount,
                      })}
                </span>
              </div>
            </div>

            {/* Live / Auto-scroll / Manual refresh controls */}
            <div className="flex flex-wrap items-center gap-2">
              <Button
                type="button"
                variant={isLive ? "default" : "outline"}
                size="sm"
                onClick={handleToggleLive}
                aria-pressed={isLive}
                title={
                  isLive
                    ? t("admin.repositories.management.logViewer.pauseLive")
                    : t("admin.repositories.management.logViewer.enableLive")
                }
              >
                {isLive ? (
                  <>
                    <span className="mr-1.5 inline-block h-2 w-2 rounded-full bg-emerald-400 animate-pulse" />
                    <Pause className="mr-1.5 h-3.5 w-3.5" />
                    {t("admin.repositories.management.logViewer.live")}
                  </>
                ) : (
                  <>
                    <Play className="mr-1.5 h-3.5 w-3.5" />
                    {t("admin.repositories.management.logViewer.paused")}
                  </>
                )}
              </Button>

              <Button
                type="button"
                variant={autoScroll ? "secondary" : "outline"}
                size="sm"
                onClick={handleToggleAutoScroll}
                aria-pressed={autoScroll}
                title={
                  autoScroll
                    ? t("admin.repositories.management.logViewer.autoScrollOn")
                    : t("admin.repositories.management.logViewer.autoScrollOff")
                }
              >
                <ArrowDownToLine className="mr-1.5 h-3.5 w-3.5" />
                {t("admin.repositories.management.logViewer.autoScroll")}
              </Button>

              <Button
                type="button"
                variant="outline"
                size="sm"
                onClick={handleManualRefresh}
                disabled={initialLoading || refreshing}
              >
                {initialLoading || refreshing ? (
                  <Loader2 className="mr-1.5 h-3.5 w-3.5 animate-spin" />
                ) : (
                  <RefreshCw className="mr-1.5 h-3.5 w-3.5" />
                )}
                {t("admin.repositories.management.refreshLogs")}
              </Button>
            </div>
          </div>

          {/* Document progress bar */}
          <div className="mt-3 rounded-lg border bg-muted/30 p-3">
            <div className="mb-2 flex items-center justify-between text-xs text-muted-foreground">
              <span className="inline-flex items-center gap-1.5">
                <Clock3 className="h-3.5 w-3.5" />
                {t("admin.repositories.management.logProgress")}
              </span>
              <span className="font-medium text-foreground">
                {logProgress.completed} / {logProgress.total} ({logProgress.percent}%)
              </span>
            </div>
            <Progress value={logProgress.percent} className="h-2.5" />
          </div>

          {/* 6-step pipeline indicator */}
          <div className="mt-3 grid gap-2 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-6">
            {processingFlow.map((step) => (
              <div
                key={step.index}
                data-testid={`processing-step-${step.index}`}
                data-step-state={step.state}
                className={`rounded-md border px-3 py-2 text-xs transition-all ${
                  step.state === "done"
                    ? "border-emerald-500/30 bg-emerald-500/10 text-emerald-700 dark:text-emerald-300"
                    : step.state === "active"
                      ? "border-blue-500/30 bg-blue-500/10 text-blue-700 ring-1 ring-blue-500/20 dark:text-blue-300"
                      : step.state === "failed"
                        ? "border-red-500/30 bg-red-500/10 text-red-700 dark:text-red-300"
                        : "text-muted-foreground"
                }`}
              >
                <div className="flex items-center justify-between">
                  <span>{step.label}</span>
                  <span className="text-[10px]">
                    {step.state === "done"
                      ? t("admin.repositories.management.stepState.done")
                      : step.state === "active"
                        ? t("admin.repositories.management.stepState.active")
                        : step.state === "failed"
                          ? t("admin.repositories.management.stepState.failed")
                          : t("admin.repositories.management.stepState.pending")}
                  </span>
                </div>
              </div>
            ))}
          </div>

          {/* Latest active message / tool banner */}
          {latestLog && (
            <div
              data-testid="latest-activity-banner"
              className="mt-3 flex flex-wrap items-center gap-2 rounded-md border bg-background/70 px-3 py-2 text-xs"
            >
              <span className="inline-flex shrink-0 items-center gap-1 font-medium text-muted-foreground">
                <Activity
                  className={`h-3.5 w-3.5 ${isActivelyProcessing ? "text-blue-500 animate-pulse" : "text-muted-foreground"}`}
                />
                {t("admin.repositories.management.logViewer.latestActivity")}:
              </span>
              {latestLog.toolName && (
                <Badge
                  variant="outline"
                  className="shrink-0 gap-1 border-purple-500/30 bg-purple-500/10 text-purple-700 dark:text-purple-300"
                >
                  <Wrench className="h-3 w-3" />
                  {latestLog.toolName}
                </Badge>
              )}
              <span className="min-w-0 flex-1 truncate font-mono text-foreground/90" title={latestLog.message}>
                {latestLog.message}
              </span>
              <span
                className="shrink-0 font-mono text-[11px] text-muted-foreground"
                title={formatFullTimestamp(latestLog.createdAt)}
              >
                {formatLogTimestamp(latestLog.createdAt)}
              </span>
            </div>
          )}
      </Card>

      {/* Filter pills, search bar, and log viewer */}
      <Card className="overflow-hidden p-0 transition-all duration-300 hover:shadow-sm">
        {/* Toolbar: filter pills + text search */}
        <div className="flex flex-wrap items-center justify-between gap-3 border-b bg-muted/20 px-4 py-3">
          <div className="flex flex-wrap items-center gap-1.5" role="group" aria-label="Log filters">
            {filterPills.map((pill) => {
              const isSelected = activeFilter === pill.id;
              return (
                <button
                  key={pill.id}
                  type="button"
                  onClick={() => setActiveFilter(pill.id)}
                  aria-pressed={isSelected}
                  data-testid={`log-filter-${pill.id}`}
                  className={`inline-flex items-center gap-1.5 rounded-full border px-2.5 py-1 text-xs font-medium transition-colors ${
                    isSelected
                      ? "border-primary bg-primary text-primary-foreground shadow-xs"
                      : "border-border bg-background text-foreground/80 hover:bg-muted"
                  }`}
                >
                  <span>{pill.label}</span>
                  <span
                    className={`rounded-full px-1.5 text-[10px] leading-4 ${
                      isSelected
                        ? "bg-primary-foreground/20 text-primary-foreground"
                        : `bg-muted ${pill.accentClass ?? "text-muted-foreground"}`
                    }`}
                  >
                    {pill.count}
                  </span>
                </button>
              );
            })}
          </div>

          <div className="relative w-full sm:w-72">
            <Search className="pointer-events-none absolute left-2.5 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-muted-foreground" />
            <Input
              type="text"
              value={searchQuery}
              onChange={(event) => setSearchQuery(event.target.value)}
              placeholder={t("admin.repositories.management.logViewer.searchPlaceholder")}
              aria-label={t("admin.repositories.management.logViewer.searchPlaceholder")}
              className="h-8 pl-8 pr-8 text-xs"
            />
            {searchQuery && (
              <button
                type="button"
                onClick={() => setSearchQuery("")}
                aria-label={t("admin.repositories.management.logViewer.clearSearch")}
                className="absolute right-2 top-1/2 -translate-y-1/2 rounded p-0.5 text-muted-foreground hover:bg-muted hover:text-foreground"
              >
                <X className="h-3.5 w-3.5" />
              </button>
            )}
          </div>
        </div>

        {/* Load older / Load all banner */}
        {hasOlderLogs && (
          <div
            data-testid="older-logs-banner"
            className="flex flex-wrap items-center justify-between gap-2 border-b bg-muted/40 px-4 py-2 text-xs"
          >
            <span className="text-muted-foreground">
              {remainingOlderCount > 0
                ? t("admin.repositories.management.logViewer.olderLogsAvailable", {
                    count: remainingOlderCount,
                  })
                : t("admin.repositories.management.logViewer.moreOlderLogsAvailable")}
            </span>
            <div className="flex items-center gap-2">
              <Button
                type="button"
                variant="outline"
                size="sm"
                className="h-7 px-2.5 text-xs"
                onClick={handleLoadOlder}
                disabled={loadingOlder || loadingAll}
              >
                {loadingOlder ? (
                  <Loader2 className="mr-1.5 h-3.5 w-3.5 animate-spin" />
                ) : (
                  <ChevronUp className="mr-1.5 h-3.5 w-3.5" />
                )}
                {loadingOlder
                  ? t("admin.repositories.management.logViewer.loadingOlder")
                  : t("admin.repositories.management.logViewer.loadOlder")}
              </Button>
              <Button
                type="button"
                variant="secondary"
                size="sm"
                className="h-7 px-2.5 text-xs"
                onClick={handleLoadAll}
                disabled={loadingOlder || loadingAll}
              >
                {loadingAll && <Loader2 className="mr-1.5 h-3.5 w-3.5 animate-spin" />}
                {loadingAll
                  ? t("admin.repositories.management.logViewer.loadingAll")
                  : t("admin.repositories.management.logViewer.loadAll")}
              </Button>
            </div>
          </div>
        )}

        {/* Log rows container */}
        <div
          ref={scrollContainerRef}
          onScroll={handleContainerScroll}
          data-testid="processing-logs-scroll-container"
          className="max-h-[600px] overflow-auto"
        >
          {initialLoading && logs.length === 0 ? (
            <div className="flex h-48 items-center justify-center">
              <Loader2 className="h-6 w-6 animate-spin text-muted-foreground" />
            </div>
          ) : (
            <table className="w-full border-collapse">
              <thead className="sticky top-0 z-10 border-b bg-muted/90 backdrop-blur">
                <tr>
                  <th className="w-[100px] px-3 py-2.5 text-left text-xs font-medium text-muted-foreground">
                    {t("admin.repositories.management.logColumns.time")}
                  </th>
                  <th className="w-[110px] px-3 py-2.5 text-left text-xs font-medium text-muted-foreground">
                    {t("admin.repositories.management.logColumns.step")}
                  </th>
                  <th className="w-[170px] px-3 py-2.5 text-left text-xs font-medium text-muted-foreground">
                    {t("admin.repositories.management.logColumns.type")}
                  </th>
                  <th className="px-3 py-2.5 text-left text-xs font-medium text-muted-foreground">
                    {t("admin.repositories.management.logColumns.message")}
                  </th>
                </tr>
              </thead>
              <tbody className="divide-y divide-border/60">
                {filteredLogs.map((log) => {
                  const kind = classifyProcessingLog(log);
                  return (
                    <tr
                      key={log.id}
                      data-testid="processing-log-row"
                      data-log-kind={kind}
                      className={`transition-colors ${getRowVisualClasses(kind)}`}
                    >
                      <td
                        className="whitespace-nowrap px-3 py-2 align-top font-mono text-[11px] text-muted-foreground"
                        title={formatFullTimestamp(log.createdAt)}
                      >
                        {formatLogTimestamp(log.createdAt)}
                      </td>
                      <td className="whitespace-nowrap px-3 py-2 align-top text-xs">
                        <span
                          className={`inline-flex rounded border px-1.5 py-0.5 text-[11px] font-medium ${getStepBadgeClass(log.stepName)}`}
                        >
                          {getLocalizedStepName(log.stepName)}
                        </span>
                      </td>
                      <td className="px-3 py-2 align-top text-xs">
                        <div className="flex flex-wrap items-center gap-1">
                          {kind === "error" && (
                            <Badge
                              variant="destructive"
                              className="h-5 gap-1 px-1.5 text-[10px]"
                            >
                              <AlertCircle className="h-3 w-3" />
                              {t("admin.repositories.management.logViewer.badges.error")}
                            </Badge>
                          )}
                          {kind === "retry" && (
                            <Badge
                              variant="outline"
                              className="h-5 gap-1 border-amber-500/40 bg-amber-500/15 px-1.5 text-[10px] text-amber-700 dark:text-amber-300"
                            >
                              <RotateCcw className="h-3 w-3" />
                              {t("admin.repositories.management.logViewer.badges.retry")}
                            </Badge>
                          )}
                          {kind === "skipped" && (
                            <Badge
                              variant="outline"
                              className="h-5 gap-1 border-yellow-500/40 bg-yellow-500/15 px-1.5 text-[10px] text-yellow-700 dark:text-yellow-300"
                            >
                              <SkipForward className="h-3 w-3" />
                              {t("admin.repositories.management.logViewer.badges.skipped")}
                            </Badge>
                          )}
                          {kind === "completed" && (
                            <Badge
                              variant="outline"
                              className="h-5 gap-1 border-emerald-500/40 bg-emerald-500/15 px-1.5 text-[10px] text-emerald-700 dark:text-emerald-300"
                            >
                              <CheckCircle2 className="h-3 w-3" />
                              {t("admin.repositories.management.logViewer.badges.completed")}
                            </Badge>
                          )}
                          {log.toolName ? (
                            <Badge
                              variant="outline"
                              className="h-5 max-w-[150px] gap-1 truncate border-purple-500/40 bg-purple-500/10 px-1.5 text-[10px] text-purple-700 dark:text-purple-300"
                              title={log.toolName}
                            >
                              <Wrench className="h-3 w-3 shrink-0" />
                              <span className="truncate">{log.toolName}</span>
                            </Badge>
                          ) : kind === "info" ? (
                            log.isAiOutput ? (
                              <Badge variant="secondary" className="h-5 px-1.5 text-[10px]">
                                {t("admin.repositories.management.logViewer.badges.ai")}
                              </Badge>
                            ) : (
                              <Badge variant="outline" className="h-5 px-1.5 text-[10px]">
                                {t("admin.repositories.management.logViewer.badges.system")}
                              </Badge>
                            )
                          ) : null}
                        </div>
                      </td>
                      <td
                        className={`px-3 py-2 align-top font-mono text-xs leading-5 break-words whitespace-pre-wrap ${
                          kind === "error"
                            ? "text-red-700 dark:text-red-300"
                            : kind === "retry"
                              ? "text-amber-800 dark:text-amber-200"
                              : kind === "skipped"
                                ? "text-yellow-800 dark:text-yellow-200"
                                : kind === "completed"
                                  ? "text-emerald-800 dark:text-emerald-200"
                                  : "text-foreground/90"
                        }`}
                      >
                        {log.message}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          )}

          {!initialLoading && logs.length === 0 && (
            <div className="p-8 text-center text-sm text-muted-foreground">
              {t("admin.repositories.management.noLogs")}
            </div>
          )}

          {!initialLoading && logs.length > 0 && filteredLogs.length === 0 && (
            <div className="flex flex-col items-center justify-center gap-2 p-8 text-center text-sm text-muted-foreground">
              <span>{t("admin.repositories.management.logViewer.noMatchingLogs")}</span>
              <Button
                type="button"
                variant="outline"
                size="sm"
                onClick={() => {
                  setActiveFilter("all");
                  setSearchQuery("");
                }}
              >
                {t("admin.repositories.management.logViewer.resetFilters")}
              </Button>
            </div>
          )}
        </div>
      </Card>
    </div>
  );
}
