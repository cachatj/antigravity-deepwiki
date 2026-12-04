import type { ProcessingLogItem } from "@/types/repository";

export type ProcessingLogKind =
  | "error"
  | "retry"
  | "skipped"
  | "completed"
  | "tool"
  | "info";

export type ProcessingLogFilter =
  | "all"
  | "errors"
  | "skippedRetries"
  | "toolCalls"
  | "progress";

export interface ProcessingLogFilterCounts {
  all: number;
  errors: number;
  skippedRetries: number;
  toolCalls: number;
  progress: number;
}

const EXPLICIT_ERROR_TAG_RE = /\[(?:error|failed)\]/i;
const EXPLICIT_RETRY_TAG_RE = /\[(?:retry|recreate)\]/i;
const EXPLICIT_SKIPPED_TAG_RE = /\[(?:skipped|skip)\]/i;

const COMPLETED_MILESTONE_RE =
  /\b(?:document completed|document generation completed|processing completed|catalog (?:structure )?generation completed|translation(?: task)? completed|mind\s*map(?:\s+(?:generation|translation|worker))?\s+completed|incremental(?: wiki)? update completed|completed successfully|finished successfully)\b/i;

const TOOL_ERROR_PHRASE_RE =
  /^(?:\[[^\]]+\]\s*)*(?:(?:error|failed|fatal)\s*[:!]|failed\s+to\b|(?:tool(?:\s+call|\s+execution)?|[a-z0-9_.-]+)\s+(?:failed(?=$|\s*(?:[:!(]|with\b|to\b|after\b|due\b|for\b))|timed[\s-]+out\b|threw\s+(?:an?\s+)?exception\b))/i;

const DOC_TITLE_PROGRESS_RE =
  /^(?:starting document generation|translating document|translated document)\b/i;
const LEADING_RETRY_RE = /^(?:retrying|retry|recreating|recreate)\b/i;
const ZERO_ERROR_OR_FAILURE_COUNT_RE =
  /\b(?:0|no|without)\s+(?:failed|failures?|errors?)\b|\b(?:failed|errors?)\s*:\s*0\b/gi;
const ZERO_SKIPPED_COUNT_RE =
  /\b(?:0|no|without)\s+skipped\b|\bskipped\s*:\s*0\b/gi;
const ERROR_KEYWORD_RE =
  /\b(?:failed|failure|exception|timed?[\s-]+out|fatal|unhandled)\b/i;
const STANDALONE_ERROR_WORD_RE = /(?:^|[\s([:])error(?:s)?(?=$|[\s.,:;!?\])])/;
const RETRY_KEYWORD_RE =
  /\b(?:recreat\w*|retr(?:y|ying|ied|ies)|regenerat\w*|backoff)\b/i;
const SKIPPED_WORD_RE = /(?:^|[\s([:])skipped(?=$|[\s.,:;!?\])])/;

/**
 * Determine whether a repository status represents active processing.
 */
export function isActiveProcessingStatus(status?: string | null): boolean {
  if (!status) return false;
  const normalized = status.trim().toLowerCase();
  return normalized === "processing" || normalized === "pending";
}

/**
 * Classify a processing log entry for visual highlighting and quick filtering.
 * Detects explicit tags ([Error], [Retry], [Recreate], [Skipped]) as well as
 * natural-language keywords case-insensitively while avoiding false positives
 * on file paths or document titles.
 */
export function classifyProcessingLog(log: ProcessingLogItem): ProcessingLogKind {
  const message = log.message ?? "";
  const trimmed = message.trim();

  // 1. Explicit bracket tags always win
  if (EXPLICIT_ERROR_TAG_RE.test(message)) return "error";
  if (EXPLICIT_RETRY_TAG_RE.test(message)) return "retry";
  if (EXPLICIT_SKIPPED_TAG_RE.test(message)) return "skipped";

  // 2. Tool calls: only escalate on clear untagged tool failure phrasing;
  // normal file paths and grep patterns stay classified as "tool"
  if (log.toolName) {
    if (TOOL_ERROR_PHRASE_RE.test(trimmed)) return "error";
    return "tool";
  }

  // 3. Explicit completion milestones
  if (COMPLETED_MILESTONE_RE.test(message)) return "completed";

  // 4. Document-title progress lines must not misclassify when titles include
  // words such as "Exception Handling" or "Retry Strategy"
  if (DOC_TITLE_PROGRESS_RE.test(trimmed)) return "info";

  // 5. Natural-language retry/error/skipped fallbacks
  if (LEADING_RETRY_RE.test(trimmed)) return "retry";

  const withoutZeroErrors = message.replace(ZERO_ERROR_OR_FAILURE_COUNT_RE, "");
  const lowerWithoutZeroErrors = withoutZeroErrors.toLowerCase();

  if (ERROR_KEYWORD_RE.test(withoutZeroErrors)) return "error";

  if (STANDALONE_ERROR_WORD_RE.test(lowerWithoutZeroErrors)) {
    return "error";
  }

  if (RETRY_KEYWORD_RE.test(message)) return "retry";

  const lowerWithoutZeroSkipped = message
    .replace(ZERO_SKIPPED_COUNT_RE, "")
    .toLowerCase();
  if (SKIPPED_WORD_RE.test(lowerWithoutZeroSkipped)) return "skipped";

  return "info";
}

/**
 * Check whether a log entry matches the active quick filter and search query.
 */
export function matchesLogFilter(
  log: ProcessingLogItem,
  filter: ProcessingLogFilter,
  searchQuery: string
): boolean {
  const kind = classifyProcessingLog(log);

  switch (filter) {
    case "errors":
      if (kind !== "error") return false;
      break;
    case "skippedRetries":
      if (kind !== "skipped" && kind !== "retry") return false;
      break;
    case "toolCalls":
      if (!log.toolName) return false;
      break;
    case "progress":
      if (kind !== "completed" && (Boolean(log.toolName) || log.isAiOutput || kind !== "info")) {
        return false;
      }
      break;
    case "all":
    default:
      break;
  }

  const trimmedQuery = searchQuery.trim().toLowerCase();
  if (!trimmedQuery) return true;

  const messageMatch = (log.message ?? "").toLowerCase().includes(trimmedQuery);
  const toolMatch = (log.toolName ?? "").toLowerCase().includes(trimmedQuery);
  const stepMatch = (log.stepName ?? "").toLowerCase().includes(trimmedQuery);

  return messageMatch || toolMatch || stepMatch;
}

/**
 * Count loaded logs per filter pill in a single pass.
 */
export function computeFilterCounts(logs: ProcessingLogItem[]): ProcessingLogFilterCounts {
  const counts: ProcessingLogFilterCounts = {
    all: logs.length,
    errors: 0,
    skippedRetries: 0,
    toolCalls: 0,
    progress: 0,
  };

  for (const log of logs) {
    const kind = classifyProcessingLog(log);
    if (kind === "error") counts.errors += 1;
    if (kind === "skipped" || kind === "retry") counts.skippedRetries += 1;
    if (log.toolName) counts.toolCalls += 1;
    if (kind === "completed" || (!log.toolName && !log.isAiOutput && kind === "info")) {
      counts.progress += 1;
    }
  }

  return counts;
}

/**
 * Merge incoming logs into existing logs (either prepending older logs or
 * appending newer logs), deduplicating by id and keeping chronological order.
 * Preserves relative order when timestamps are equal.
 */
export function mergeProcessingLogs(
  existing: ProcessingLogItem[],
  incoming: ProcessingLogItem[],
  position: "prepend" | "append" = "append"
): ProcessingLogItem[] {
  if (incoming.length === 0) return existing;

  const ordered =
    existing.length === 0
      ? incoming
      : position === "prepend"
        ? [...incoming, ...existing]
        : [...existing, ...incoming];

  const seen = new Set<string>();
  const deduped: ProcessingLogItem[] = [];
  for (const item of ordered) {
    if (!seen.has(item.id)) {
      seen.add(item.id);
      deduped.push(item);
    }
  }

  return deduped.sort((a, b) => {
    const timeA = Date.parse(a.createdAt);
    const timeB = Date.parse(b.createdAt);
    if (Number.isNaN(timeA) || Number.isNaN(timeB) || timeA === timeB) {
      return 0;
    }
    return timeA - timeB;
  });
}

/**
 * Format elapsed duration from an ISO timestamp.
 */
export function formatElapsedDuration(
  startedAt: string | null | undefined,
  nowMs: number
): string | null {
  if (!startedAt) return null;
  const startMs = Date.parse(startedAt);
  if (Number.isNaN(startMs)) return null;

  const totalSeconds = Math.max(0, Math.floor((nowMs - startMs) / 1000));
  const hours = Math.floor(totalSeconds / 3600);
  const minutes = Math.floor((totalSeconds % 3600) / 60);
  const seconds = totalSeconds % 60;

  if (hours > 0) {
    return `${hours}h ${minutes.toString().padStart(2, "0")}m ${seconds.toString().padStart(2, "0")}s`;
  }
  if (minutes > 0) {
    return `${minutes}m ${seconds.toString().padStart(2, "0")}s`;
  }
  return `${seconds}s`;
}
