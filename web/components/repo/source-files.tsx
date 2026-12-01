"use client";

import { FileCode2, ExternalLink } from "lucide-react";
import { useParams, useSearchParams } from "next/navigation";
import { useCallback, useMemo, useState } from "react";
import { buildFileUrl, isLocalRepository } from "@/lib/git-url";
import { CodeViewer, type CodeTarget } from "./code-viewer";

interface SourceFilesProps {
  files: string[];
  gitUrl?: string;
  branch?: string;
}

export function SourceFiles({ files, gitUrl, branch }: SourceFilesProps) {
  const params = useParams();
  const searchParams = useSearchParams();

  // Get repository info from URL params
  const owner = (params.owner as string) || "";
  const repo = (params.repo as string) || "";
  const currentBranch = searchParams.get("branch") || branch || "main";

  const isLocal = isLocalRepository(gitUrl, owner);
  const resolvedGitUrl = isLocal
    ? undefined
    : gitUrl || (owner && repo ? `https://github.com/${owner}/${repo}` : undefined);

  const [isViewerOpen, setIsViewerOpen] = useState(false);
  const [openFiles, setOpenFiles] = useState<string[]>([]);
  const [activeTarget, setActiveTarget] = useState<CodeTarget | null>(null);

  const handleOpenFile = useCallback((filePath: string) => {
    setOpenFiles((prev) => (prev.includes(filePath) ? prev : [...prev, filePath]));
    setActiveTarget({
      file_path: filePath,
      start_line: null,
      end_line: null,
    });
    setIsViewerOpen(true);
  }, []);

  const handleSelectFile = useCallback((filePath: string) => {
    setActiveTarget({
      file_path: filePath,
      start_line: null,
      end_line: null,
    });
  }, []);

  const handleCloseFile = useCallback(
    (filePath: string) => {
      setOpenFiles((prev) => {
        const next = prev.filter((f) => f !== filePath);
        if (activeTarget?.file_path === filePath) {
          const fallback = next[next.length - 1] ?? null;
          setActiveTarget(
            fallback
              ? { file_path: fallback, start_line: null, end_line: null }
              : null,
          );
          if (!fallback) {
            setIsViewerOpen(false);
          }
        }
        return next;
      });
    },
    [activeTarget],
  );

  // Group files by directory
  const groupedFiles = useMemo(() => {
    const groups: Record<string, string[]> = {};

    files.forEach((file) => {
      const parts = file.split("/");
      const dir = parts.length > 1 ? parts.slice(0, -1).join("/") : "(root)";

      if (!groups[dir]) {
        groups[dir] = [];
      }
      groups[dir].push(file);
    });

    // Sort by directory name
    return Object.entries(groups).sort(([a], [b]) => a.localeCompare(b));
  }, [files]);

  if (!files || files.length === 0) {
    return null;
  }

  return (
    <>
      <div className="mt-12 pt-8 border-t border-fd-border">
        <div className="flex items-center gap-2 mb-4">
          <FileCode2 className="h-5 w-5 text-fd-muted-foreground" />
          <h3 className="text-lg font-semibold text-fd-foreground">
            Sources
          </h3>
          <span className="text-sm text-fd-muted-foreground">
            ({files.length} files)
          </span>
        </div>

        <div className="space-y-4">
          {groupedFiles.map(([dir, dirFiles]) => (
            <div key={dir} className="space-y-1">
              {groupedFiles.length > 1 && (
                <div className="text-xs font-medium text-fd-muted-foreground uppercase tracking-wide">
                  {dir}
                </div>
              )}
              <div className="flex flex-wrap gap-2">
                {dirFiles.map((file) => {
                  const fileName = file.split("/").pop() || file;
                  const externalUrl = buildFileUrl(
                    resolvedGitUrl,
                    currentBranch,
                    file,
                    owner,
                  );

                  return (
                    <div
                      key={file}
                      className="inline-flex items-center rounded-md bg-fd-secondary text-sm text-fd-foreground transition-colors group overflow-hidden"
                    >
                      <button
                        type="button"
                        onClick={() => handleOpenFile(file)}
                        className="inline-flex items-center gap-1.5 px-2.5 py-1 hover:bg-fd-accent transition-colors text-left"
                        title={`View ${file} in CodeViewer`}
                      >
                        <FileCode2 className="h-3.5 w-3.5 text-fd-muted-foreground shrink-0" />
                        <span className="max-w-[200px] truncate">{fileName}</span>
                      </button>
                      {externalUrl && (
                        <a
                          href={externalUrl}
                          target="_blank"
                          rel="noopener noreferrer"
                          className="inline-flex items-center px-1.5 py-1 border-l border-fd-border/50 text-fd-muted-foreground hover:bg-fd-accent hover:text-fd-foreground transition-colors"
                          title={`Open ${file} on Git host`}
                          aria-label={`Open ${file} on Git host`}
                        >
                          <ExternalLink className="h-3 w-3" />
                        </a>
                      )}
                    </div>
                  );
                })}
              </div>
            </div>
          ))}
        </div>
      </div>

      <CodeViewer
        mode="drawer"
        isOpen={isViewerOpen}
        onClose={() => setIsViewerOpen(false)}
        owner={owner}
        repo={repo}
        branch={currentBranch}
        gitUrl={resolvedGitUrl}
        files={openFiles}
        target={activeTarget}
        onSelectFile={handleSelectFile}
        onCloseFile={handleCloseFile}
      />
    </>
  );
}
