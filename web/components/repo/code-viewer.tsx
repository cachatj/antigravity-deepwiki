"use client";

import React, {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  useSyncExternalStore,
} from "react";
import { Prism as SyntaxHighlighter } from "react-syntax-highlighter";
import { oneDark, oneLight } from "react-syntax-highlighter/dist/esm/styles/prism";
import { useTheme } from "next-themes";
import {
  Check,
  Copy,
  ExternalLink,
  FileCode2,
  Loader2,
  X,
} from "lucide-react";
import { buildApiUrl } from "@/lib/api-client";
import { getToken } from "@/lib/auth-api";
import { buildFileUrl } from "@/lib/git-url";

export interface CodeTarget {
  file_path: string;
  start_line: number | null;
  end_line: number | null;
  snippet?: string;
}

export interface CodeViewerProps {
  isOpen: boolean;
  owner: string;
  repo: string;
  branch?: string;
  gitUrl?: string;
  /** Files available as open tabs */
  files: string[];
  /** Currently active file and optional line range to highlight/scroll to */
  target: CodeTarget | null;
  onSelectFile: (filePath: string) => void;
  onCloseFile?: (filePath: string) => void;
  onClose?: () => void;
  /** Render as a slide-over drawer overlay or an inline side-by-side split pane */
  mode?: "drawer" | "pane";
}

const EXT_LANG: Record<string, string> = {
  ts: "typescript",
  tsx: "tsx",
  js: "javascript",
  jsx: "jsx",
  mjs: "javascript",
  cjs: "javascript",
  py: "python",
  rb: "ruby",
  go: "go",
  rs: "rust",
  java: "java",
  kt: "kotlin",
  kts: "kotlin",
  c: "c",
  h: "c",
  cpp: "cpp",
  cc: "cpp",
  cxx: "cpp",
  hpp: "cpp",
  cs: "csharp",
  php: "php",
  swift: "swift",
  scala: "scala",
  sh: "bash",
  bash: "bash",
  zsh: "bash",
  ps1: "powershell",
  json: "json",
  jsonc: "json",
  yaml: "yaml",
  yml: "yaml",
  toml: "toml",
  md: "markdown",
  mdx: "markdown",
  sql: "sql",
  html: "markup",
  htm: "markup",
  xml: "markup",
  svg: "markup",
  csproj: "markup",
  props: "markup",
  css: "css",
  scss: "scss",
  less: "less",
  dockerfile: "docker",
  makefile: "makefile",
  graphql: "graphql",
  gql: "graphql",
  prisma: "prisma",
};

export function detectLanguage(filePath: string): string {
  const fileName = filePath.split("/").pop()?.toLowerCase() ?? "";
  if (fileName === "dockerfile") return "docker";
  if (fileName === "makefile") return "makefile";
  const ext = fileName.includes(".") ? fileName.split(".").pop() ?? "" : "";
  return EXT_LANG[ext] ?? "text";
}

function makeCacheKey(filePath: string, branch?: string): string {
  return `${branch ?? ""}::${filePath}`;
}

const emptySubscribe = () => () => {};

export function CodeViewer({
  isOpen,
  owner,
  repo,
  branch,
  gitUrl,
  files,
  target,
  onSelectFile,
  onCloseFile,
  onClose,
  mode = "pane",
}: CodeViewerProps) {
  const { resolvedTheme } = useTheme();
  const mounted = useSyncExternalStore(
    emptySubscribe,
    () => true,
    () => false,
  );
  const [contentCache, setContentCache] = useState<Record<string, string>>({});
  const [errorCache, setErrorCache] = useState<Record<string, string>>({});
  const [copied, setCopied] = useState(false);
  const scrollRef = useRef<HTMLDivElement>(null);

  const isDark = mounted ? resolvedTheme === "dark" : true;
  const activeFile = target?.file_path ?? files[0] ?? null;
  const cacheKey = activeFile ? makeCacheKey(activeFile, branch) : null;
  const content = cacheKey ? contentCache[cacheKey] : undefined;
  const error = cacheKey ? errorCache[cacheKey] : undefined;
  const isLoading = Boolean(
    isOpen && cacheKey && content === undefined && error === undefined,
  );

  // Close drawer on Escape key
  useEffect(() => {
    if (!isOpen || mode !== "drawer" || !onClose) return;
    const handleKeyDown = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        onClose();
      }
    };
    document.addEventListener("keydown", handleKeyDown);
    return () => document.removeEventListener("keydown", handleKeyDown);
  }, [isOpen, mode, onClose]);

  // Fetch active file contents via backend file API (with in-state caching)
  useEffect(() => {
    if (!isOpen || !activeFile || !cacheKey) return;
    if (contentCache[cacheKey] !== undefined) {
      return;
    }

    let cancelled = false;
    const controller = new AbortController();

    const params = new URLSearchParams({ path: activeFile });
    if (branch) {
      params.set("branch", branch);
    }

    const endpoint = `/api/v1/repos/${encodeURIComponent(owner)}/${encodeURIComponent(repo)}/file?${params.toString()}`;
    const url = buildApiUrl(endpoint);

    const headers: HeadersInit = {};
    const token = getToken();
    if (token) {
      headers["Authorization"] = `Bearer ${token}`;
    }

    fetch(url, { headers, signal: controller.signal, cache: "no-store" })
      .then(async (res) => {
        if (!res.ok) {
          let detail = res.statusText || `HTTP ${res.status}`;
          try {
            const ct = res.headers.get("content-type") || "";
            if (ct.includes("application/json")) {
              const errBody = (await res.json()) as {
                message?: string;
                error?: string;
                detail?: string;
              };
              detail = errBody.message || errBody.error || errBody.detail || detail;
            } else {
              const text = await res.text();
              if (text) detail = text;
            }
          } catch {
            // Keep default status detail
          }
          throw new Error(`(${res.status}) ${detail}`);
        }
        const ct = res.headers.get("content-type") || "";
        if (ct.includes("application/json")) {
          const data = (await res.json()) as { content?: string };
          return typeof data.content === "string" ? data.content : "";
        }
        return await res.text();
      })
      .then((fileContent) => {
        if (!cancelled) {
          setContentCache((prev) => ({ ...prev, [cacheKey]: fileContent }));
          setErrorCache((prev) => {
            if (!(cacheKey in prev)) return prev;
            const next = { ...prev };
            delete next[cacheKey];
            return next;
          });
        }
      })
      .catch((err: unknown) => {
        if (!cancelled && !(err instanceof DOMException && err.name === "AbortError")) {
          const message =
            err instanceof Error ? err.message : "Failed to load file";
          setErrorCache((prev) => ({ ...prev, [cacheKey]: message }));
        }
      });

    return () => {
      cancelled = true;
      controller.abort();
    };
  }, [isOpen, activeFile, cacheKey, owner, repo, branch, contentCache]);

  // Smoothly scroll highlighted range into view once content is rendered
  useEffect(() => {
    if (!isOpen || !scrollRef.current || !target?.start_line || content === undefined) {
      return;
    }
    const anchor = scrollRef.current.querySelector<HTMLElement>(
      '[data-highlight-anchor="true"]',
    );
    if (anchor) {
      anchor.scrollIntoView({ block: "center", behavior: "smooth" });
    }
  }, [isOpen, target, content, activeFile]);

  const handleCopy = useCallback(async () => {
    if (content === undefined) return;
    try {
      await navigator.clipboard.writeText(content);
      setCopied(true);
      setTimeout(() => setCopied(false), 2000);
    } catch {
      // Clipboard API unavailable
    }
  }, [content]);

  const externalUrl = useMemo(() => {
    if (!activeFile) return null;
    return buildFileUrl(gitUrl, branch || "main", activeFile, owner);
  }, [gitUrl, branch, activeFile, owner]);

  if (!isOpen) return null;

  const start = target?.start_line ?? 0;
  const end = target?.end_line ?? start;
  const highlightBg = isDark
    ? "rgba(250, 204, 21, 0.16)"
    : "rgba(250, 204, 21, 0.28)";

  const viewerBody = (
    <div
      className={
        mode === "drawer"
          ? "flex h-full w-full flex-col bg-background text-foreground shadow-2xl border-l border-border"
          : "flex h-full w-full flex-col bg-background text-foreground border-l border-border"
      }
      role={mode === "drawer" ? "dialog" : "region"}
      aria-label="Code Viewer"
    >
      {/* Top tab bar */}
      <div className="flex items-center justify-between gap-2 border-b border-border bg-muted/40 px-2 py-1.5">
        <div className="flex min-w-0 flex-1 items-center gap-1 overflow-x-auto">
          {files.length === 0 ? (
            <div className="flex items-center gap-1.5 px-2 py-1 text-xs text-muted-foreground">
              <FileCode2 className="h-3.5 w-3.5" />
              <span>No files open</span>
            </div>
          ) : (
            files.map((file) => {
              const isActive = file === activeFile;
              const fileName = file.split("/").pop() || file;
              return (
                <div
                  key={file}
                  className={`group flex shrink-0 items-center gap-1 rounded-md px-2 py-1 text-xs transition-colors ${
                    isActive
                      ? "bg-background text-foreground shadow-sm border border-border font-medium"
                      : "text-muted-foreground hover:bg-muted hover:text-foreground"
                  }`}
                >
                  <button
                    type="button"
                    onClick={() => onSelectFile(file)}
                    className="flex items-center gap-1.5 whitespace-nowrap"
                    title={file}
                  >
                    <FileCode2 className="h-3.5 w-3.5 shrink-0 opacity-70" />
                    <span className="max-w-[160px] truncate">{fileName}</span>
                  </button>
                  {onCloseFile && (
                    <button
                      type="button"
                      onClick={(e) => {
                        e.stopPropagation();
                        onCloseFile(file);
                      }}
                      className="rounded p-0.5 text-muted-foreground opacity-60 hover:bg-muted-foreground/20 hover:text-foreground hover:opacity-100"
                      title={`Close ${fileName}`}
                      aria-label={`Close ${fileName}`}
                    >
                      <X className="h-3 w-3" />
                    </button>
                  )}
                </div>
              );
            })
          )}
        </div>

        <div className="flex shrink-0 items-center gap-1">
          {content !== undefined && (
            <button
              type="button"
              onClick={handleCopy}
              className="rounded-md p-1.5 text-muted-foreground transition-colors hover:bg-muted hover:text-foreground"
              title="Copy file content"
              aria-label="Copy file content"
            >
              {copied ? (
                <Check className="h-4 w-4 text-green-500" />
              ) : (
                <Copy className="h-4 w-4" />
              )}
            </button>
          )}
          {externalUrl && (
            <a
              href={externalUrl}
              target="_blank"
              rel="noopener noreferrer"
              className="rounded-md p-1.5 text-muted-foreground transition-colors hover:bg-muted hover:text-foreground"
              title="Open on Git host"
              aria-label="Open on Git host"
            >
              <ExternalLink className="h-4 w-4" />
            </a>
          )}
          {onClose && (
            <button
              type="button"
              onClick={onClose}
              className="rounded-md p-1.5 text-muted-foreground transition-colors hover:bg-muted hover:text-foreground"
              title="Close viewer"
              aria-label="Close viewer"
            >
              <X className="h-4 w-4" />
            </button>
          )}
        </div>
      </div>

      {/* File path breadcrumb */}
      {activeFile && (
        <div className="flex items-center justify-between gap-2 border-b border-border/60 bg-muted/20 px-3 py-1.5 font-mono text-xs text-muted-foreground">
          <span className="truncate" title={activeFile}>
            {activeFile}
            {start > 0 ? `:L${start}${end !== start ? `-L${end}` : ""}` : ""}
          </span>
          {branch && (
            <span className="shrink-0 rounded bg-muted px-1.5 py-0.5 text-[11px]">
              {branch}
            </span>
          )}
        </div>
      )}

      {/* Code viewport */}
      <div ref={scrollRef} className="flex-1 overflow-auto text-xs">
        {isLoading && (
          <div className="flex items-center gap-2 p-6 text-sm text-muted-foreground">
            <Loader2 className="h-4 w-4 animate-spin" />
            <span>Loading {activeFile}...</span>
          </div>
        )}

        {!isLoading && error && (
          <div className="p-6 text-sm text-destructive">
            Failed to load file: {error}
          </div>
        )}

        {!isLoading && !error && content !== undefined && activeFile && (
          <SyntaxHighlighter
            language={detectLanguage(activeFile)}
            style={isDark ? oneDark : oneLight}
            showLineNumbers
            wrapLines
            lineNumberStyle={{
              minWidth: "3em",
              paddingRight: "1em",
              userSelect: "none",
              opacity: 0.55,
            }}
            lineProps={(lineNumber: number) => {
              const isHighlighted =
                start > 0 && lineNumber >= start && lineNumber <= end;
              return {
                style: {
                  display: "block",
                  ...(isHighlighted
                    ? {
                        backgroundColor: highlightBg,
                        borderLeft: "3px solid rgb(234, 179, 8)",
                        paddingLeft: "0.5rem",
                      }
                    : { paddingLeft: "calc(0.5rem + 3px)" }),
                },
                ...(lineNumber === start
                  ? { "data-highlight-anchor": "true" }
                  : {}),
              } as React.HTMLProps<HTMLElement>;
            }}
            customStyle={{
              margin: 0,
              padding: "0.75rem 0",
              background: "transparent",
              fontSize: "0.8rem",
              lineHeight: 1.6,
            }}
          >
            {content}
          </SyntaxHighlighter>
        )}

        {!isLoading && !error && !activeFile && (
          <div className="flex h-full items-center justify-center p-6 text-sm text-muted-foreground">
            Select a file or citation to inspect source code.
          </div>
        )}
      </div>
    </div>
  );

  if (mode === "drawer") {
    return (
      <div className="fixed inset-0 z-50 flex justify-end">
        {/* Backdrop */}
        <div
          className="fixed inset-0 bg-black/50 backdrop-blur-[1px]"
          onClick={onClose}
          aria-hidden="true"
        />
        {/* Slide-over panel */}
        <div className="relative z-10 h-full w-full max-w-3xl">
          {viewerBody}
        </div>
      </div>
    );
  }

  return viewerBody;
}
