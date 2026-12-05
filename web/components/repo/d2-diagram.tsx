"use client";

import React, { useCallback, useEffect, useRef, useState } from "react";
import { Check, Copy, Download, Maximize2, RotateCcw, X, ZoomIn, ZoomOut } from "lucide-react";
import { useTheme } from "next-themes";
import { buildApiUrl } from "@/lib/api-client";

interface D2BlockProps {
  code: string;
  layout?: "elk" | "dagre" | "tala";
}

const svgMemoryCache = new Map<string, string>();

function D2FullscreenModal({
  svg,
  isOpen,
  onClose,
  onDownload,
}: {
  svg: string;
  isOpen: boolean;
  onClose: () => void;
  onDownload: () => void;
}) {
  const [scale, setScale] = useState(1);
  const [position, setPosition] = useState({ x: 0, y: 0 });
  const [isDragging, setIsDragging] = useState(false);
  const [dragStart, setDragStart] = useState({ x: 0, y: 0 });
  const containerRef = useRef<HTMLDivElement>(null);

  const resetView = useCallback(() => {
    setScale(1);
    setPosition({ x: 0, y: 0 });
  }, []);

  const handleZoomIn = useCallback(() => {
    setScale((s) => Math.min(s + 0.25, 4));
  }, []);

  const handleZoomOut = useCallback(() => {
    setScale((s) => Math.max(s - 0.25, 0.25));
  }, []);

  const handleWheel = useCallback((e: React.WheelEvent) => {
    e.preventDefault();
    const delta = e.deltaY > 0 ? -0.1 : 0.1;
    setScale((s) => Math.min(Math.max(s + delta, 0.25), 4));
  }, []);

  const handleMouseDown = useCallback(
    (e: React.MouseEvent) => {
      if (e.button !== 0) return;
      setIsDragging(true);
      setDragStart({ x: e.clientX - position.x, y: e.clientY - position.y });
    },
    [position],
  );

  const handleMouseMove = useCallback(
    (e: React.MouseEvent) => {
      if (!isDragging) return;
      setPosition({
        x: e.clientX - dragStart.x,
        y: e.clientY - dragStart.y,
      });
    },
    [isDragging, dragStart],
  );

  const handleMouseUp = useCallback(() => {
    setIsDragging(false);
  }, []);

  const handleClose = useCallback(() => {
    resetView();
    onClose();
  }, [onClose, resetView]);

  useEffect(() => {
    const handleKeyDown = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        handleClose();
      }
    };

    if (isOpen) {
      document.addEventListener("keydown", handleKeyDown);
      document.body.style.overflow = "hidden";
    }

    return () => {
      document.removeEventListener("keydown", handleKeyDown);
      document.body.style.overflow = "";
    };
  }, [isOpen, handleClose]);

  if (!isOpen) return null;

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/80 backdrop-blur-sm"
      onClick={handleClose}
    >
      <div
        className="absolute left-1/2 top-4 z-50 flex -translate-x-1/2 items-center gap-2 rounded-full bg-background/90 px-4 py-2 shadow-lg"
        onClick={(e) => e.stopPropagation()}
      >
        <button
          onClick={handleZoomOut}
          className="rounded-md p-1.5 transition-colors hover:bg-muted"
          title="Zoom out"
        >
          <ZoomOut className="h-5 w-5" />
        </button>
        <span className="min-w-[4rem] text-center text-sm font-medium">
          {Math.round(scale * 100)}%
        </span>
        <button
          onClick={handleZoomIn}
          className="rounded-md p-1.5 transition-colors hover:bg-muted"
          title="Zoom in"
        >
          <ZoomIn className="h-5 w-5" />
        </button>
        <div className="mx-1 h-5 w-px bg-border" />
        <button
          onClick={resetView}
          className="rounded-md p-1.5 transition-colors hover:bg-muted"
          title="Reset view"
        >
          <RotateCcw className="h-5 w-5" />
        </button>
        <button
          onClick={onDownload}
          className="rounded-md p-1.5 transition-colors hover:bg-muted"
          title="Download SVG"
        >
          <Download className="h-5 w-5" />
        </button>
      </div>

      <button
        onClick={handleClose}
        className="absolute right-4 top-4 z-50 rounded-full bg-background/90 p-2 text-foreground shadow-lg transition-colors hover:bg-muted"
        title="Close (ESC)"
      >
        <X className="h-6 w-6" />
      </button>

      <div
        ref={containerRef}
        className="h-full w-full overflow-hidden"
        onClick={(e) => e.stopPropagation()}
        onWheel={handleWheel}
        onMouseDown={handleMouseDown}
        onMouseMove={handleMouseMove}
        onMouseUp={handleMouseUp}
        onMouseLeave={handleMouseUp}
        style={{ cursor: isDragging ? "grabbing" : "grab" }}
      >
        <div
          className="flex h-full w-full items-center justify-center"
          style={{
            transform: `translate(${position.x}px, ${position.y}px) scale(${scale})`,
            transformOrigin: "center center",
            transition: isDragging ? "none" : "transform 0.1s ease-out",
          }}
        >
          <div
            className="rounded-lg bg-background p-6 shadow-2xl"
            dangerouslySetInnerHTML={{ __html: svg }}
          />
        </div>
      </div>
    </div>
  );
}

export function D2Block({ code, layout = "elk" }: D2BlockProps) {
  const { resolvedTheme } = useTheme();
  const isDark = resolvedTheme === "dark";
  const cacheKey = `${layout}|${isDark ? 1 : 0}|${code}`;

  const cachedSvg = svgMemoryCache.get(cacheKey);
  const [fetched, setFetched] = useState<{ key: string; svg: string; error: string | null } | null>(
    null,
  );
  const [isFullscreen, setIsFullscreen] = useState(false);
  const [copied, setCopied] = useState(false);

  const svg = cachedSvg ?? (fetched?.key === cacheKey ? fetched.svg : "");
  const error = cachedSvg ? null : fetched?.key === cacheKey ? fetched.error : null;
  const loading = !cachedSvg && fetched?.key !== cacheKey;

  useEffect(() => {
    if (cachedSvg) {
      return;
    }

    const controller = new AbortController();

    fetch(buildApiUrl("/api/v1/diagrams/d2/render"), {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ code, dark: isDark, layout, sketch: true }),
      signal: controller.signal,
    })
      .then(async (res) => {
        const data = (await res.json().catch(() => ({}))) as { svg?: string; error?: string };
        if (!res.ok || !data.svg) {
          throw new Error(data.error || `Failed to render D2 diagram (${res.status})`);
        }
        svgMemoryCache.set(cacheKey, data.svg);
        setFetched({ key: cacheKey, svg: data.svg, error: null });
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setFetched({
          key: cacheKey,
          svg: "",
          error: err instanceof Error ? err.message : "Failed to render D2 diagram",
        });
      });

    return () => controller.abort();
  }, [cachedSvg, cacheKey, code, isDark, layout]);

  const handleDownloadSvg = useCallback(() => {
    if (!svg) return;
    const blob = new Blob([svg], { type: "image/svg+xml" });
    const url = URL.createObjectURL(blob);
    const link = document.createElement("a");
    link.download = "diagram.svg";
    link.href = url;
    link.click();
    URL.revokeObjectURL(url);
  }, [svg]);

  const handleCopySource = useCallback(
    async (e: React.MouseEvent) => {
      e.stopPropagation();
      await navigator.clipboard.writeText(code);
      setCopied(true);
      setTimeout(() => setCopied(false), 2000);
    },
    [code],
  );

  if (error) {
    return (
      <div className="my-4 rounded-lg border border-border bg-muted/40 p-4 not-prose">
        <div className="mb-2 flex items-center justify-between text-xs text-muted-foreground">
          <span>D2 source ({error})</span>
          <button
            onClick={handleCopySource}
            className="inline-flex items-center gap-1 rounded px-2 py-1 hover:bg-muted"
            title="Copy D2 source"
          >
            {copied ? <Check className="h-3.5 w-3.5 text-green-500" /> : <Copy className="h-3.5 w-3.5" />}
            <span>{copied ? "Copied" : "Copy"}</span>
          </button>
        </div>
        <pre className="overflow-x-auto text-xs font-mono leading-relaxed">{code}</pre>
      </div>
    );
  }

  if (loading || !svg) {
    return (
      <div className="my-4 flex items-center justify-center rounded-lg border border-border bg-muted/50 p-8 not-prose">
        <div className="text-sm text-muted-foreground">Rendering D2 diagram...</div>
      </div>
    );
  }

  return (
    <>
      <div
        className="group relative my-4 flex cursor-pointer justify-center overflow-auto rounded-lg border border-border bg-background p-4 not-prose transition-shadow hover:shadow-md"
        onClick={() => setIsFullscreen(true)}
        title="Click to enlarge"
      >
        <div
          className="pointer-events-none max-w-full [&_svg]:h-auto [&_svg]:max-w-full"
          dangerouslySetInnerHTML={{ __html: svg }}
        />
        <div className="absolute right-2 top-2 flex items-center gap-1 rounded-md bg-background/85 p-1 opacity-0 shadow-sm transition-opacity group-hover:opacity-100">
          <button
            onClick={handleCopySource}
            className="rounded p-1 hover:bg-muted"
            title="Copy D2 source"
          >
            {copied ? (
              <Check className="h-4 w-4 text-green-500" />
            ) : (
              <Copy className="h-4 w-4 text-muted-foreground" />
            )}
          </button>
          <button
            onClick={(e) => {
              e.stopPropagation();
              handleDownloadSvg();
            }}
            className="rounded p-1 hover:bg-muted"
            title="Download SVG"
          >
            <Download className="h-4 w-4 text-muted-foreground" />
          </button>
          <span className="rounded p-1">
            <Maximize2 className="h-4 w-4 text-muted-foreground" />
          </span>
        </div>
      </div>

      <D2FullscreenModal
        svg={svg}
        isOpen={isFullscreen}
        onClose={() => setIsFullscreen(false)}
        onDownload={handleDownloadSvg}
      />
    </>
  );
}
