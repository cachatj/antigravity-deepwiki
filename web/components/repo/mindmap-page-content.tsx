"use client";

import { useEffect, useState, useCallback } from "react";
import { Network, Loader2, AlertCircle, RefreshCw } from "lucide-react";
import { DocsPage, DocsBody } from "fumadocs-ui/page";
import { MindMapViewer } from "@/components/repo/mind-map-viewer";
import { useTranslations } from "@/hooks/use-translations";
import { fetchMindMap, regenerateMindMap } from "@/lib/repository-api";

interface MindMapData {
  content?: string | null;
  statusName?: string;
  branch?: string;
  language?: string;
}

interface MindMapPageContentProps {
  owner: string;
  repo: string;
  branch?: string;
  lang?: string;
  mindMap: MindMapData | null;
}

const POLL_INTERVAL_MS = 5000;

export function MindMapPageContent({
  owner,
  repo,
  branch,
  lang,
  mindMap: initialMindMap,
}: MindMapPageContentProps) {
  const t = useTranslations();
  const [mindMap, setMindMap] = useState<MindMapData | null>(initialMindMap);
  const [isRegenerating, setIsRegenerating] = useState(false);

  // Sync if server props change (e.g. branch or language switch)
  useEffect(() => {
    setMindMap(initialMindMap);
  }, [initialMindMap]);

  const isGenerating =
    mindMap?.statusName === "Pending" || mindMap?.statusName === "Processing";

  // Poll backend while Pending or Processing so the view updates automatically
  useEffect(() => {
    if (!isGenerating) return;

    let cancelled = false;
    const poll = async () => {
      try {
        const updated = await fetchMindMap(owner, repo, branch, lang);
        if (!cancelled) {
          setMindMap(updated);
        }
      } catch {
        // Ignore transient polling errors
      }
    };

    const timer = setInterval(poll, POLL_INTERVAL_MS);
    return () => {
      cancelled = true;
      clearInterval(timer);
    };
  }, [isGenerating, owner, repo, branch, lang]);

  const handleRegenerate = useCallback(async () => {
    if (isRegenerating) return;
    setIsRegenerating(true);
    try {
      const updated = await regenerateMindMap(
        owner,
        repo,
        branch ?? mindMap?.branch,
        lang ?? mindMap?.language
      );
      setMindMap(updated);
    } catch {
      // Keep current state if regeneration request fails
    } finally {
      setIsRegenerating(false);
    }
  }, [isRegenerating, owner, repo, branch, lang, mindMap?.branch, mindMap?.language]);

  // Mind map does not exist
  if (!mindMap) {
    return (
      <DocsPage toc={[]}>
        <DocsBody>
          <div className="flex flex-col items-center justify-center py-20 text-center">
            <AlertCircle className="h-12 w-12 text-fd-muted-foreground mb-4" />
            <h2 className="text-xl font-semibold mb-2">{t("mindmap.error")}</h2>
            <p className="text-fd-muted-foreground">
              {t("mindmap.errorDescription")}
            </p>
          </div>
        </DocsBody>
      </DocsPage>
    );
  }

  // Mind map is being generated
  if (isGenerating) {
    return (
      <DocsPage toc={[]}>
        <DocsBody>
          <div className="flex flex-col items-center justify-center py-20 text-center">
            <Loader2 className="h-12 w-12 text-blue-500 animate-spin mb-4" />
            <h2 className="text-xl font-semibold mb-2">{t("mindmap.loading")}</h2>
            <p className="text-fd-muted-foreground">
              {t("mindmap.loadingDescription")}
            </p>
          </div>
        </DocsBody>
      </DocsPage>
    );
  }

  // Mind map generation failed
  if (mindMap.statusName === "Failed") {
    return (
      <DocsPage toc={[]}>
        <DocsBody>
          <div className="flex flex-col items-center justify-center py-20 text-center">
            <AlertCircle className="h-12 w-12 text-red-500 mb-4" />
            <h2 className="text-xl font-semibold mb-2">{t("mindmap.failed")}</h2>
            <p className="text-fd-muted-foreground mb-6">
              {t("mindmap.failedDescription")}
            </p>
            <button
              type="button"
              onClick={handleRegenerate}
              disabled={isRegenerating}
              className="inline-flex items-center gap-2 px-4 py-2 rounded-md text-sm font-medium bg-fd-primary text-fd-primary-foreground hover:opacity-90 disabled:opacity-50 transition-opacity"
            >
              <RefreshCw className={`h-4 w-4 ${isRegenerating ? "animate-spin" : ""}`} />
              {isRegenerating ? t("mindmap.regenerating") : t("mindmap.regenerate")}
            </button>
          </div>
        </DocsBody>
      </DocsPage>
    );
  }

  // Mind map content is empty
  if (!mindMap.content) {
    return (
      <DocsPage toc={[]}>
        <DocsBody>
          <div className="flex flex-col items-center justify-center py-20 text-center">
            <Network className="h-12 w-12 text-fd-muted-foreground mb-4" />
            <h2 className="text-xl font-semibold mb-2">{t("mindmap.empty")}</h2>
            <p className="text-fd-muted-foreground mb-6">
              {t("mindmap.emptyDescription")}
            </p>
            <button
              type="button"
              onClick={handleRegenerate}
              disabled={isRegenerating}
              className="inline-flex items-center gap-2 px-4 py-2 rounded-md text-sm font-medium bg-fd-primary text-fd-primary-foreground hover:opacity-90 disabled:opacity-50 transition-opacity"
            >
              <RefreshCw className={`h-4 w-4 ${isRegenerating ? "animate-spin" : ""}`} />
              {isRegenerating ? t("mindmap.regenerating") : t("mindmap.regenerate")}
            </button>
          </div>
        </DocsBody>
      </DocsPage>
    );
  }

  return (
    <DocsPage toc={[]}>
      <DocsBody>
        <div className="mb-6 flex items-start justify-between gap-4 flex-wrap">
          <div>
            <div className="flex items-center gap-3 mb-3">
              <Network className="h-7 w-7 text-blue-500" />
              <h1 className="text-2xl font-bold">{t("mindmap.title")}</h1>
            </div>
            <p className="text-fd-muted-foreground text-sm">
              {t("mindmap.description", { owner, repo })}
            </p>
          </div>
          <button
            type="button"
            onClick={handleRegenerate}
            disabled={isRegenerating}
            className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-md text-sm border hover:bg-fd-muted disabled:opacity-50 transition-colors"
          >
            <RefreshCw className={`h-4 w-4 ${isRegenerating ? "animate-spin" : ""}`} />
            {isRegenerating ? t("mindmap.regenerating") : t("mindmap.regenerate")}
          </button>
        </div>

        <div className="-mx-4 md:-mx-6 lg:-mx-8">
          <MindMapViewer
            content={mindMap.content}
            owner={owner}
            repo={repo}
            branch={mindMap.branch}
          />
        </div>
      </DocsBody>
    </DocsPage>
  );
}
