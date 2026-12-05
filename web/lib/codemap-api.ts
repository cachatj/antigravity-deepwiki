/**
 * Codemap API client and NDJSON streaming parser.
 *
 * Consumes `POST /api/v1/repos/{owner}/{repo}/codemap` with `{ question, branch?, language? }`
 * and streams newline-delimited JSON events:
 * - `{"type":"phase","phase":"analyzing"|"initial_codemap"|"diagrams","status":"active"|"done"}`
 * - `{"type":"codemap","data":{...}}`
 * - `{"type":"error","message":"..."}`
 * - `{"type":"done"}`
 */

import { buildApiUrl } from "./api-client";
import { getToken } from "./auth-api";

export type CodemapPhase = "analyzing" | "initial_codemap" | "diagrams";
export type CodemapPhaseStatus = "pending" | "active" | "done";

export interface CodemapCitation {
  file_path: string;
  start_line: number | null;
  end_line: number | null;
  snippet?: string;
}

export interface CodemapStep {
  id: string;
  title: string;
  description: string;
  citations: CodemapCitation[];
}

export interface CodemapSection {
  id: string;
  title: string;
  guide?: string;
  d2?: string;
  mermaid?: string;
  steps: CodemapStep[];
}

export interface CodemapData {
  title: string;
  summary: string;
  sections: CodemapSection[];
}

export type CodemapEvent =
  | { type: "phase"; phase: CodemapPhase; status: "active" | "done" }
  | { type: "codemap"; data: CodemapData }
  | { type: "error"; message: string }
  | { type: "done" };

export interface CodemapRequest {
  question: string;
  branch?: string;
  language?: string;
}

export interface StreamCodemapOptions {
  onEvent: (event: CodemapEvent) => void;
  signal?: AbortSignal;
}

const VALID_PHASES = new Set<string>(["analyzing", "initial_codemap", "diagrams"]);

function normalizeCitation(raw: unknown): CodemapCitation | null {
  if (!raw || typeof raw !== "object") return null;
  const obj = raw as Record<string, unknown>;
  const filePath = typeof obj.file_path === "string" ? obj.file_path.trim() : "";
  if (!filePath) return null;

  const startLine =
    typeof obj.start_line === "number" && Number.isFinite(obj.start_line)
      ? obj.start_line
      : null;
  const endLine =
    typeof obj.end_line === "number" && Number.isFinite(obj.end_line)
      ? obj.end_line
      : null;
  const snippet = typeof obj.snippet === "string" ? obj.snippet : undefined;

  return {
    file_path: filePath,
    start_line: startLine,
    end_line: endLine,
    ...(snippet !== undefined ? { snippet } : {}),
  };
}

function normalizeStep(raw: unknown, index: number): CodemapStep | null {
  if (!raw || typeof raw !== "object") return null;
  const obj = raw as Record<string, unknown>;

  const id = typeof obj.id === "string" && obj.id ? obj.id : String(index + 1);
  const title =
    typeof obj.title === "string"
      ? obj.title
      : typeof obj.label === "string"
        ? obj.label
        : `Step ${id}`;
  const description =
    typeof obj.description === "string"
      ? obj.description
      : typeof obj.code === "string"
        ? obj.code
        : "";

  const citations: CodemapCitation[] = [];
  if (Array.isArray(obj.citations)) {
    for (const item of obj.citations) {
      const normalized = normalizeCitation(item);
      if (normalized) citations.push(normalized);
    }
  } else if (obj.citation) {
    const normalized = normalizeCitation(obj.citation);
    if (normalized) citations.push(normalized);
  }

  return { id, title, description, citations };
}

function normalizeSection(raw: unknown, index: number): CodemapSection | null {
  if (!raw || typeof raw !== "object") return null;
  const obj = raw as Record<string, unknown>;

  const id = typeof obj.id === "string" && obj.id ? obj.id : String(index + 1);
  const title = typeof obj.title === "string" ? obj.title : `Section ${id}`;
  const guide = typeof obj.guide === "string" && obj.guide ? obj.guide : undefined;
  const d2 = typeof obj.d2 === "string" && obj.d2 ? obj.d2 : undefined;
  const mermaid =
    typeof obj.mermaid === "string" && obj.mermaid
      ? obj.mermaid
      : !d2 && typeof obj.diagram === "string" && obj.diagram
        ? obj.diagram
        : undefined;

  const steps: CodemapStep[] = [];
  if (Array.isArray(obj.steps)) {
    obj.steps.forEach((step, stepIdx) => {
      const normalized = normalizeStep(step, stepIdx);
      if (normalized) steps.push(normalized);
    });
  }

  return {
    id,
    title,
    ...(guide !== undefined ? { guide } : {}),
    ...(d2 !== undefined ? { d2 } : {}),
    ...(mermaid !== undefined ? { mermaid } : {}),
    steps,
  };
}

function normalizeCodemapData(raw: unknown): CodemapData | null {
  if (!raw || typeof raw !== "object") return null;
  const obj = raw as Record<string, unknown>;
  const title = typeof obj.title === "string" ? obj.title : "Codemap";
  const summary = typeof obj.summary === "string" ? obj.summary : "";
  const sections: CodemapSection[] = [];

  if (Array.isArray(obj.sections)) {
    obj.sections.forEach((sec, idx) => {
      const normalized = normalizeSection(sec, idx);
      if (normalized) sections.push(normalized);
    });
  }

  return { title, summary, sections };
}

/**
 * Parse a single NDJSON line into a typed CodemapEvent, or return null if invalid/ignored.
 */
export function parseNdjsonLine(line: string): CodemapEvent | null {
  const trimmed = line.trim();
  if (!trimmed) return null;

  let parsed: unknown;
  try {
    parsed = JSON.parse(trimmed);
  } catch {
    return null;
  }

  if (!parsed || typeof parsed !== "object") return null;
  const obj = parsed as Record<string, unknown>;
  const type = obj.type;

  if (type === "phase") {
    const phase = typeof obj.phase === "string" ? obj.phase : "";
    if (!VALID_PHASES.has(phase)) return null;
    const rawStatus = obj.status;
    const status: "active" | "done" =
      rawStatus === "done" ? "done" : "active";
    return {
      type: "phase",
      phase: phase as CodemapPhase,
      status,
    };
  }

  if (type === "codemap") {
    const data = normalizeCodemapData(obj.data);
    if (!data) return null;
    return { type: "codemap", data };
  }

  if (type === "error") {
    const message =
      typeof obj.message === "string" && obj.message.trim()
        ? obj.message
        : "Codemap generation failed";
    return { type: "error", message };
  }

  if (type === "done") {
    return { type: "done" };
  }

  return null;
}

/**
 * Incrementally parse a chunk of NDJSON text against an existing line buffer.
 * Returns parsed events and any trailing incomplete line remainder.
 */
export function parseNdjsonChunk(
  buffer: string,
  chunk: string,
  flush = false,
): { events: CodemapEvent[]; remainder: string } {
  let working = buffer + chunk;
  const events: CodemapEvent[] = [];

  let newlineIdx: number;
  while ((newlineIdx = working.indexOf("\n")) !== -1) {
    const line = working.slice(0, newlineIdx);
    working = working.slice(newlineIdx + 1);
    const event = parseNdjsonLine(line);
    if (event) {
      events.push(event);
    }
  }

  if (flush && working.trim()) {
    const event = parseNdjsonLine(working);
    if (event) {
      events.push(event);
    }
    working = "";
  }

  return { events, remainder: working };
}

/**
 * Consume a ReadableStream of UTF-8 NDJSON bytes and emit parsed CodemapEvents.
 */
export async function parseCodemapStream(
  stream: ReadableStream<Uint8Array>,
  onEvent: (event: CodemapEvent) => void,
  signal?: AbortSignal,
): Promise<void> {
  const reader = stream.getReader();
  const decoder = new TextDecoder();
  let buffer = "";

  try {
    while (true) {
      if (signal?.aborted) {
        await reader.cancel();
        return;
      }

      const { done, value } = await reader.read();
      if (done) {
        const finalChunk = decoder.decode();
        const { events } = parseNdjsonChunk(buffer, finalChunk, true);
        for (const event of events) {
          onEvent(event);
        }
        break;
      }

      const text = decoder.decode(value, { stream: true });
      const { events, remainder } = parseNdjsonChunk(buffer, text, false);
      buffer = remainder;
      for (const event of events) {
        onEvent(event);
      }
    }
  } finally {
    reader.releaseLock();
  }
}

/**
 * Extract a deduplicated ordered list of all cited file paths from a CodemapData object.
 */
export function extractCitedFiles(data: CodemapData | null): string[] {
  if (!data) return [];
  const seen = new Set<string>();
  const files: string[] = [];

  for (const section of data.sections) {
    for (const step of section.steps) {
      for (const citation of step.citations) {
        if (citation.file_path && !seen.has(citation.file_path)) {
          seen.add(citation.file_path);
          files.push(citation.file_path);
        }
      }
    }
  }

  return files;
}

/**
 * Format a citation chip label as `file_path:L10-L25`, `file_path:L10`, or `file_path`.
 */
export function formatCitationLabel(citation: CodemapCitation): string {
  const { file_path, start_line, end_line } = citation;
  if (start_line && start_line > 0) {
    if (end_line && end_line > start_line) {
      return `${file_path}:L${start_line}-L${end_line}`;
    }
    return `${file_path}:L${start_line}`;
  }
  return file_path;
}

/**
 * Request a streaming Codemap generation from the backend API.
 */
export async function streamCodemap(
  owner: string,
  repo: string,
  request: CodemapRequest,
  options: StreamCodemapOptions,
): Promise<void> {
  const { onEvent, signal } = options;

  const endpoint = `/api/v1/repos/${encodeURIComponent(owner)}/${encodeURIComponent(repo)}/codemap`;
  const url = buildApiUrl(endpoint);

  const headers: Record<string, string> = {
    "Content-Type": "application/json",
    Accept: "application/x-ndjson, application/json",
  };

  const token = getToken();
  if (token) {
    headers["Authorization"] = `Bearer ${token}`;
  }

  const payload: CodemapRequest = {
    question: request.question.trim(),
    ...(request.branch ? { branch: request.branch } : {}),
    ...(request.language ? { language: request.language } : {}),
  };

  const response = await fetch(url, {
    method: "POST",
    headers,
    body: JSON.stringify(payload),
    signal,
  });

  if (!response.ok) {
    let message = `Request failed (${response.status})`;
    try {
      const ct = response.headers.get("content-type") || "";
      if (ct.includes("application/json")) {
        const body = (await response.json()) as {
          message?: string;
          error?: string;
          detail?: string;
        };
        message = body.message || body.error || body.detail || message;
      } else {
        const text = await response.text();
        if (text.trim()) message = text.trim();
      }
    } catch {
      // Keep default status error message
    }
    throw new Error(message);
  }

  if (response.body) {
    await parseCodemapStream(response.body, onEvent, signal);
    return;
  }

  // Fallback for environments where response.body is unavailable
  const text = await response.text();
  const { events } = parseNdjsonChunk("", text, true);
  for (const event of events) {
    onEvent(event);
  }
}
