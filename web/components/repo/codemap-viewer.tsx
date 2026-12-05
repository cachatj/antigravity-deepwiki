"use client";

import React, { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  AlertCircle,
  CheckCircle2,
  Circle,
  Code2,
  Compass,
  FileCode2,
  Loader2,
  PanelRightClose,
  PanelRightOpen,
  Send,
  Sparkles,
  Square,
} from "lucide-react";
import {
  extractCitedFiles,
  formatCitationLabel,
  streamCodemap,
  type CodemapCitation,
  type CodemapData,
  type CodemapEvent,
  type CodemapPhase,
  type CodemapPhaseStatus,
} from "@/lib/codemap-api";
import { CodeViewer, type CodeTarget } from "./code-viewer";
import { MarkdownRenderer, MermaidBlock } from "./markdown-renderer";
import { D2Block } from "./d2-diagram";
import { useTranslations } from "@/hooks/use-translations";

interface CodemapViewerProps {
  owner: string;
  repo: string;
  branch?: string;
  language?: string;
  gitUrl?: string;
}

const PHASE_ORDER: CodemapPhase[] = ["analyzing", "initial_codemap", "diagrams"];

const INITIAL_PHASE_STATUS: Record<CodemapPhase, CodemapPhaseStatus> = {
  analyzing: "pending",
  initial_codemap: "pending",
  diagrams: "pending",
};

const EXAMPLE_PROMPTS = [
  "How does authentication work?",
  "Trace the data pipeline end-to-end",
  "How are incoming API requests routed and handled?",
  "Explain the core architecture and module boundaries",
];

function getPhaseLabel(phase: CodemapPhase, t: (key: string) => string): string {
  switch (phase) {
    case "analyzing": {
      const translated = t("common.codemap.phaseAnalyzing");
      return translated === "common.codemap.phaseAnalyzing"
        ? "Analyzing code"
        : translated;
    }
    case "initial_codemap": {
      const translated = t("common.codemap.phaseInitial");
      return translated === "common.codemap.phaseInitial"
        ? "Generating initial codemap"
        : translated;
    }
    case "diagrams": {
      const translated = t("common.codemap.phaseDiagrams");
      return translated === "common.codemap.phaseDiagrams"
        ? "Generating diagrams and guides"
        : translated;
    }
  }
}

export function CodemapViewer({
  owner,
  repo,
  branch,
  language,
  gitUrl,
}: CodemapViewerProps) {
  const t = useTranslations();

  const [question, setQuestion] = useState("");
  const [activeQuestion, setActiveQuestion] = useState<string | null>(null);
  const [isStreaming, setIsStreaming] = useState(false);
  const [phaseStatus, setPhaseStatus] =
    useState<Record<CodemapPhase, CodemapPhaseStatus>>(INITIAL_PHASE_STATUS);
  const [codemap, setCodemap] = useState<CodemapData | null>(null);
  const [error, setError] = useState<string | null>(null);

  // Side-by-side CodeViewer state
  const [isCodeViewerOpen, setIsCodeViewerOpen] = useState(false);
  const [openFiles, setOpenFiles] = useState<string[]>([]);
  const [codeTarget, setCodeTarget] = useState<CodeTarget | null>(null);

  const abortControllerRef = useRef<AbortController | null>(null);

  useEffect(() => {
    return () => {
      abortControllerRef.current?.abort();
    };
  }, []);

  const citedFiles = useMemo(() => extractCitedFiles(codemap), [codemap]);

  // Keep CodeViewer file tabs synchronized with cited files from the latest codemap
  useEffect(() => {
    if (citedFiles.length === 0) return;
    setOpenFiles((prev) => {
      const merged = [...prev];
      for (const file of citedFiles) {
        if (!merged.includes(file)) {
          merged.push(file);
        }
      }
      return merged;
    });
  }, [citedFiles]);

  const handleStop = useCallback(() => {
    abortControllerRef.current?.abort();
    abortControllerRef.current = null;
    setIsStreaming(false);
  }, []);

  const handleGenerate = useCallback(
    async (promptText: string) => {
      const trimmed = promptText.trim();
      if (!trimmed) return;

      // Cancel any in-flight request
      abortControllerRef.current?.abort();
      const controller = new AbortController();
      abortControllerRef.current = controller;

      setQuestion(trimmed);
      setActiveQuestion(trimmed);
      setIsStreaming(true);
      setError(null);
      setCodemap(null);
      setOpenFiles([]);
      setCodeTarget(null);
      setPhaseStatus({
        analyzing: "active",
        initial_codemap: "pending",
        diagrams: "pending",
      });

      const handleEvent = (event: CodemapEvent) => {
        if (event.type === "phase") {
          setPhaseStatus((prev) => {
            const next = { ...prev };
            const phaseIdx = PHASE_ORDER.indexOf(event.phase);
            // Automatically mark earlier phases done when a later phase starts
            if (event.status === "active" && phaseIdx > 0) {
              for (let i = 0; i < phaseIdx; i++) {
                next[PHASE_ORDER[i]] = "done";
              }
            }
            next[event.phase] = event.status;
            return next;
          });
        } else if (event.type === "codemap") {
          setCodemap(event.data);
        } else if (event.type === "error") {
          setError(event.message);
        } else if (event.type === "done") {
          setPhaseStatus((prev) => {
            const next = { ...prev };
            for (const p of PHASE_ORDER) {
              if (next[p] === "active") {
                next[p] = "done";
              }
            }
            return next;
          });
          setIsStreaming(false);
        }
      };

      try {
        await streamCodemap(
          owner,
          repo,
          { question: trimmed, branch, language },
          { onEvent: handleEvent, signal: controller.signal },
        );
      } catch (err: unknown) {
        if (err instanceof DOMException && err.name === "AbortError") {
          return;
        }
        setError(
          err instanceof Error ? err.message : "Failed to generate codemap",
        );
      } finally {
        if (abortControllerRef.current === controller) {
          abortControllerRef.current = null;
          setIsStreaming(false);
        }
      }
    },
    [owner, repo, branch, language],
  );

  const handleSubmit = useCallback(
    (e: React.FormEvent) => {
      e.preventDefault();
      void handleGenerate(question);
    },
    [handleGenerate, question],
  );

  const handleCitationClick = useCallback((citation: CodemapCitation) => {
    setOpenFiles((prev) =>
      prev.includes(citation.file_path) ? prev : [...prev, citation.file_path],
    );
    setCodeTarget({
      file_path: citation.file_path,
      start_line: citation.start_line,
      end_line: citation.end_line,
      snippet: citation.snippet,
    });
    setIsCodeViewerOpen(true);
  }, []);

  const handleSelectFile = useCallback((filePath: string) => {
    setCodeTarget({
      file_path: filePath,
      start_line: null,
      end_line: null,
    });
  }, []);

  const handleCloseFile = useCallback(
    (filePath: string) => {
      setOpenFiles((prev) => {
        const next = prev.filter((f) => f !== filePath);
        if (codeTarget?.file_path === filePath) {
          const fallback = next[next.length - 1] ?? null;
          setCodeTarget(
            fallback
              ? { file_path: fallback, start_line: null, end_line: null }
              : null,
          );
          if (!fallback) {
            setIsCodeViewerOpen(false);
          }
        }
        return next;
      });
    },
    [codeTarget],
  );

  const showProgress =
    isStreaming ||
    Object.values(phaseStatus).some((status) => status !== "pending");

  return (
    <div className="flex flex-col gap-6">
      {/* Header */}
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div>
          <div className="flex items-center gap-2.5 mb-1.5">
            <Compass className="h-6 w-6 text-violet-500" />
            <h1 className="text-2xl font-bold tracking-tight">
              {t("common.codemap.title")}
            </h1>
          </div>
          <p className="text-sm text-muted-foreground">
            {t("common.codemap.description", { owner, repo })}
          </p>
        </div>

        {openFiles.length > 0 && (
          <button
            type="button"
            onClick={() => setIsCodeViewerOpen((prev) => !prev)}
            className="inline-flex items-center gap-2 rounded-lg border border-border bg-background px-3 py-1.5 text-xs font-medium text-foreground shadow-sm transition-colors hover:bg-muted"
          >
            {isCodeViewerOpen ? (
              <>
                <PanelRightClose className="h-4 w-4" />
                <span>Hide Code Viewer</span>
              </>
            ) : (
              <>
                <PanelRightOpen className="h-4 w-4" />
                <span>Show Code Viewer ({openFiles.length})</span>
              </>
            )}
          </button>
        )}
      </div>

      {/* Question Input Bar */}
      <form onSubmit={handleSubmit} className="space-y-3">
        <div className="flex flex-col gap-2 sm:flex-row">
          <div className="relative flex-1">
            <input
              type="text"
              value={question}
              onChange={(e) => setQuestion(e.target.value)}
              placeholder={t("common.codemap.placeholder")}
              className="w-full rounded-lg border border-border bg-background px-4 py-2.5 text-sm text-foreground placeholder:text-muted-foreground focus:border-violet-500 focus:outline-none focus:ring-2 focus:ring-violet-500/20"
              disabled={isStreaming}
              aria-label="Ask a question about this repository"
            />
          </div>
          {isStreaming ? (
            <button
              type="button"
              onClick={handleStop}
              className="inline-flex shrink-0 items-center justify-center gap-2 rounded-lg bg-destructive px-4 py-2.5 text-sm font-medium text-destructive-foreground transition-colors hover:bg-destructive/90"
            >
              <Square className="h-4 w-4 fill-current" />
              <span>{t("common.codemap.stop")}</span>
            </button>
          ) : (
            <button
              type="submit"
              disabled={!question.trim()}
              className="inline-flex shrink-0 items-center justify-center gap-2 rounded-lg bg-violet-600 px-4 py-2.5 text-sm font-medium text-white transition-colors hover:bg-violet-700 disabled:cursor-not-allowed disabled:opacity-50"
            >
              <Send className="h-4 w-4" />
              <span>{t("common.codemap.generate")}</span>
            </button>
          )}
        </div>

        {/* Example prompt chips */}
        <div className="flex flex-wrap items-center gap-2">
          <span className="inline-flex items-center gap-1 text-xs text-muted-foreground">
            <Sparkles className="h-3.5 w-3.5 text-violet-500" />
            <span>{t("common.codemap.examplesLabel")}</span>
          </span>
          {EXAMPLE_PROMPTS.map((example) => (
            <button
              key={example}
              type="button"
              disabled={isStreaming}
              onClick={() => void handleGenerate(example)}
              className="rounded-full border border-border bg-muted/40 px-3 py-1 text-xs text-muted-foreground transition-colors hover:border-violet-500/40 hover:bg-violet-500/10 hover:text-foreground disabled:cursor-not-allowed disabled:opacity-50"
            >
              {example}
            </button>
          ))}
        </div>
      </form>

      {/* 3-phase Live Progress Indicator */}
      {showProgress && (
        <div
          className="rounded-xl border border-border bg-muted/30 p-4"
          role="status"
          aria-live="polite"
        >
          {activeQuestion && (
            <div className="mb-3 flex items-center justify-between gap-2 text-xs text-muted-foreground">
              <span className="truncate">
                Mapping: <strong className="text-foreground">{activeQuestion}</strong>
              </span>
              {isStreaming && (
                <span className="inline-flex shrink-0 items-center gap-1.5 text-violet-600 dark:text-violet-400">
                  <Loader2 className="h-3.5 w-3.5 animate-spin" />
                  <span>Generating...</span>
                </span>
              )}
            </div>
          )}

          <ol className="grid grid-cols-1 gap-3 sm:grid-cols-3">
            {PHASE_ORDER.map((phase, idx) => {
              const status = phaseStatus[phase];
              const label = getPhaseLabel(phase, t);
              return (
                <li
                  key={phase}
                  className={`flex items-center gap-2.5 rounded-lg border px-3 py-2.5 text-xs transition-colors ${
                    status === "active"
                      ? "border-violet-500/50 bg-violet-500/10 text-foreground font-medium"
                      : status === "done"
                        ? "border-emerald-500/30 bg-emerald-500/5 text-foreground"
                        : "border-border/60 bg-background/50 text-muted-foreground"
                  }`}
                >
                  {status === "active" ? (
                    <Loader2 className="h-4 w-4 shrink-0 animate-spin text-violet-500" />
                  ) : status === "done" ? (
                    <CheckCircle2 className="h-4 w-4 shrink-0 text-emerald-500" />
                  ) : (
                    <Circle className="h-4 w-4 shrink-0 opacity-40" />
                  )}
                  <span className="truncate">
                    {idx + 1}. {label}
                  </span>
                </li>
              );
            })}
          </ol>
        </div>
      )}

      {/* Error banner */}
      {error && (
        <div
          className="flex items-start gap-2.5 rounded-xl border border-destructive/40 bg-destructive/10 p-4 text-sm text-destructive"
          role="alert"
        >
          <AlertCircle className="mt-0.5 h-4 w-4 shrink-0" />
          <div className="space-y-1">
            <p className="font-medium">Codemap error</p>
            <p className="text-xs opacity-90">{error}</p>
          </div>
        </div>
      )}

      {/* Empty initial state */}
      {!codemap && !isStreaming && !error && (
        <div className="flex flex-col items-center justify-center rounded-xl border border-dashed border-border bg-muted/20 px-6 py-16 text-center">
          <Compass className="mb-3 h-10 w-10 text-violet-500/70" />
          <h2 className="mb-1.5 text-base font-semibold">
            {t("common.codemap.emptyTitle")}
          </h2>
          <p className="max-w-md text-sm text-muted-foreground">
            {t("common.codemap.emptyDescription")}
          </p>
        </div>
      )}

      {/* Main Codemap + Side-by-Side CodeViewer Split */}
      {codemap && (
        <div
          className={
            isCodeViewerOpen
              ? "grid grid-cols-1 gap-6 xl:grid-cols-12 items-start"
              : "space-y-6"
          }
        >
          {/* Left column: Codemap guide, diagrams, steps & citations */}
          <div
            className={
              isCodeViewerOpen ? "xl:col-span-7 space-y-6 min-w-0" : "space-y-6"
            }
          >
            {/* Title & Summary card */}
            <div className="rounded-xl border border-border bg-card p-5 shadow-sm">
              <h2 className="text-xl font-bold text-foreground mb-2">
                {codemap.title}
              </h2>
              {codemap.summary && (
                <div className="text-sm text-muted-foreground leading-relaxed">
                  <MarkdownRenderer content={codemap.summary} />
                </div>
              )}
            </div>

            {/* Sections */}
            <div className="space-y-5">
              {codemap.sections.map((section) => (
                <section
                  key={section.id}
                  className="rounded-xl border border-border bg-card p-5 shadow-sm space-y-4"
                >
                  <div className="flex items-center gap-2.5 border-b border-border/60 pb-3">
                    <span className="inline-flex h-6 min-w-6 items-center justify-center rounded-md bg-violet-500/15 px-2 font-mono text-xs font-semibold text-violet-700 dark:text-violet-300">
                      {section.id}
                    </span>
                    <h3 className="text-base font-semibold text-foreground">
                      {section.title}
                    </h3>
                  </div>

                  {/* Prose guide */}
                  {section.guide && (
                    <div className="text-sm">
                      <MarkdownRenderer content={section.guide} />
                    </div>
                  )}

                  {/* Section diagram (D2 primary, Mermaid fallback) */}
                  {section.d2 ? (
                    <div className="my-2">
                      <D2Block code={section.d2} />
                    </div>
                  ) : (
                    section.mermaid && (
                      <div className="my-2">
                        <MermaidBlock code={section.mermaid} />
                      </div>
                    )
                  )}

                  {/* Steps */}
                  {section.steps.length > 0 && (
                    <div className="space-y-3">
                      {section.steps.map((step) => (
                        <div
                          key={step.id}
                          className="rounded-lg border border-border/70 bg-muted/20 p-3.5 space-y-2.5"
                        >
                          <div className="flex flex-wrap items-start justify-between gap-2">
                            <div className="flex items-start gap-2 min-w-0">
                              <span className="mt-0.5 inline-flex shrink-0 rounded bg-muted px-1.5 py-0.5 font-mono text-[11px] font-semibold text-violet-600 dark:text-violet-400">
                                {step.id}
                              </span>
                              <h4 className="text-sm font-medium text-foreground">
                                {step.title}
                              </h4>
                            </div>
                          </div>

                          {step.description && (
                            <p className="text-xs text-muted-foreground leading-relaxed whitespace-pre-wrap">
                              {step.description}
                            </p>
                          )}

                          {/* Clickable citation chips */}
                          {step.citations.length > 0 && (
                            <div className="space-y-2 pt-1">
                              <div className="flex flex-wrap gap-1.5">
                                {step.citations.map((citation, cIdx) => {
                                  const label = formatCitationLabel(citation);
                                  const isSelected =
                                    isCodeViewerOpen &&
                                    codeTarget?.file_path === citation.file_path &&
                                    codeTarget?.start_line === citation.start_line;

                                  return (
                                    <button
                                      key={`${citation.file_path}-${citation.start_line ?? "all"}-${cIdx}`}
                                      type="button"
                                      onClick={() => handleCitationClick(citation)}
                                      className={`inline-flex items-center gap-1.5 rounded-md border px-2 py-1 font-mono text-[11px] transition-colors ${
                                        isSelected
                                          ? "border-violet-500 bg-violet-500/20 text-violet-700 dark:text-violet-200 font-medium"
                                          : "border-violet-500/30 bg-violet-500/10 text-violet-700 dark:text-violet-300 hover:bg-violet-500/20"
                                      }`}
                                      title={`Inspect ${label} in CodeViewer`}
                                    >
                                      <FileCode2 className="h-3 w-3 shrink-0" />
                                      <span className="max-w-[280px] truncate">
                                        {label}
                                      </span>
                                    </button>
                                  );
                                })}
                              </div>

                              {/* Optional code snippets */}
                              {step.citations.map((citation, cIdx) =>
                                citation.snippet ? (
                                  <button
                                    key={`snippet-${citation.file_path}-${cIdx}`}
                                    type="button"
                                    onClick={() => handleCitationClick(citation)}
                                    className="block w-full rounded-md border border-border/60 bg-background/80 p-2.5 text-left transition-colors hover:border-violet-500/40"
                                    title={`Open ${citation.file_path} in CodeViewer`}
                                  >
                                    <div className="mb-1 flex items-center gap-1.5 text-[11px] text-muted-foreground font-mono">
                                      <Code2 className="h-3 w-3" />
                                      <span className="truncate">
                                        {formatCitationLabel(citation)}
                                      </span>
                                    </div>
                                    <pre className="overflow-x-auto font-mono text-[11px] leading-relaxed text-foreground/90">
                                      <code>{citation.snippet}</code>
                                    </pre>
                                  </button>
                                ) : null,
                              )}
                            </div>
                          )}
                        </div>
                      ))}
                    </div>
                  )}
                </section>
              ))}
            </div>
          </div>

          {/* Right column: Side-by-side CodeViewer split pane */}
          {isCodeViewerOpen && (
            <div className="xl:col-span-5 xl:sticky xl:top-20 h-[72vh] rounded-xl border border-border overflow-hidden shadow-sm">
              <CodeViewer
                mode="pane"
                isOpen={isCodeViewerOpen}
                onClose={() => setIsCodeViewerOpen(false)}
                owner={owner}
                repo={repo}
                branch={branch}
                gitUrl={gitUrl}
                files={openFiles}
                target={codeTarget}
                onSelectFile={handleSelectFile}
                onCloseFile={handleCloseFile}
              />
            </div>
          )}
        </div>
      )}
    </div>
  );
}
