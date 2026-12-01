"use client";

import React, { useEffect, useState } from "react";
import { useSearchParams, usePathname } from "next/navigation";
import Link from "next/link";
import { DocsLayout } from "fumadocs-ui/layouts/docs";
import type * as PageTree from "fumadocs-core/page-tree";
import type { RepoTreeNode, RepoBranchesResponse } from "@/types/repository";
import { BranchLanguageSelector } from "./branch-language-selector";
import { fetchRepoTree, fetchRepoBranches } from "@/lib/repository-api";
import { Network, Compass } from "lucide-react";
import { ChatAssistant, buildCatalogMenu } from "@/components/chat";
import { useTranslations } from "@/hooks/use-translations";
import { WikiExport } from "./wiki-export";

interface RepoShellProps {
  owner: string;
  repo: string;
  initialNodes: RepoTreeNode[];
  children: React.ReactNode;
  initialBranches?: RepoBranchesResponse;
  initialBranch?: string;
  initialLanguage?: string;
}

/**
 * Convert a RepoTreeNode to a fumadocs PageTree.Node
 */
function convertToPageTreeNode(
  node: RepoTreeNode,
  owner: string,
  repo: string,
  queryString: string
): PageTree.Node {
  const baseUrl = `/${owner}/${repo}/${node.slug}`;
  // Links must carry query params to preserve branch and lang state
  const url = queryString ? `${baseUrl}?${queryString}` : baseUrl;

  if (node.children && node.children.length > 0) {
    return {
      type: "folder",
      name: node.title,
      url,
      children: node.children.map((child) =>
        convertToPageTreeNode(child, owner, repo, queryString)
      ),
    } as PageTree.Folder;
  }

  return {
    type: "page",
    name: node.title,
    url,
  } as PageTree.Item;
}

/**
 * Convert RepoTreeNode[] to a fumadocs PageTree.Root
 */
function convertToPageTree(
  nodes: RepoTreeNode[],
  owner: string,
  repo: string,
  queryString: string
): PageTree.Root {
  return {
    name: `${owner}/${repo}`,
    children: nodes.map((node) => convertToPageTreeNode(node, owner, repo, queryString)),
  };
}

export function RepoShell({ 
  owner, 
  repo, 
  initialNodes, 
  children,
  initialBranches,
  initialBranch,
  initialLanguage,
}: RepoShellProps) {
  const searchParams = useSearchParams();
  const pathname = usePathname();
  const urlBranch = searchParams.get("branch");
  const urlLang = searchParams.get("lang");
  const t = useTranslations();
  
  const [nodes, setNodes] = useState<RepoTreeNode[]>(initialNodes);
  const [branches, setBranches] = useState<RepoBranchesResponse | undefined>(initialBranches);
  const [currentBranch, setCurrentBranch] = useState(initialBranch || "");
  const [currentLanguage, setCurrentLanguage] = useState(initialLanguage || "");
  const [isLoading, setIsLoading] = useState(false);

  // Extract the current document path from the pathname
  const currentDocPath = React.useMemo(() => {
    // pathname format: /owner/repo/slug or /owner/repo/path/to/doc
    const prefix = `/${owner}/${repo}/`;
    if (pathname.startsWith(prefix)) {
      return pathname.slice(prefix.length);
    }
    return "";
  }, [pathname, owner, repo]);

  // Refetch data when URL params change
  useEffect(() => {
    const branch = urlBranch || undefined;
    const lang = urlLang || undefined;
    
    // Use initial values if no params are specified
    if (!branch && !lang) {
      return;
    }

    // Skip refetching if params match the current state
    if (branch === currentBranch && lang === currentLanguage) {
      return;
    }

    const fetchData = async () => {
      setIsLoading(true);
      try {
        const [treeData, branchesData] = await Promise.all([
          fetchRepoTree(owner, repo, branch, lang),
          fetchRepoBranches(owner, repo),
        ]);
        
        if (treeData.nodes.length > 0) {
          setNodes(treeData.nodes);
          setCurrentBranch(treeData.currentBranch || "");
          setCurrentLanguage(treeData.currentLanguage || "");
        }
        if (branchesData) {
          setBranches(branchesData);
        }
      } catch (error) {
        console.error("Failed to fetch tree data:", error);
      } finally {
        setIsLoading(false);
      }
    };

    fetchData();
  }, [urlBranch, urlLang, owner, repo, currentBranch, currentLanguage]);

  // Build query string - prefer URL params, keep current URL params in links
  const queryString = searchParams.toString();

  // Build mind map and codemap links
  const mindMapUrl = queryString 
    ? `/${owner}/${repo}/mindmap?${queryString}` 
    : `/${owner}/${repo}/mindmap`;
  const codemapUrl = queryString
    ? `/${owner}/${repo}/codemap?${queryString}`
    : `/${owner}/${repo}/codemap`;
  const isMindMapActive = pathname === `/${owner}/${repo}/mindmap`;
  const isCodemapActive = pathname === `/${owner}/${repo}/codemap`;


  const tree = convertToPageTree(nodes, owner, repo, queryString);
  const title = `${owner}/${repo}`;

  // Build sidebar header selectors and action buttons
  const sidebarBanner = (
    <div className="space-y-3">
      {branches && (
        <BranchLanguageSelector
          owner={owner}
          repo={repo}
          branches={branches}
          currentBranch={currentBranch}
          currentLanguage={currentLanguage}
        />
      )}
      <div className="space-y-2">
        <Link
          href={mindMapUrl}
          className={`flex items-center gap-2 px-3 py-2 rounded-lg border transition-colors ${
            isMindMapActive
              ? "bg-blue-500/20 border-blue-500/60 text-blue-800 dark:text-blue-200"
              : "bg-blue-500/10 border-blue-500/30 text-blue-700 dark:text-blue-300 hover:bg-blue-500/20"
          }`}
        >
          <Network className="h-4 w-4" />
          <span className="font-medium text-sm">{t("mindmap.title")}</span>
        </Link>
        <Link
          href={codemapUrl}
          className={`flex items-center gap-2 px-3 py-2 rounded-lg border transition-colors ${
            isCodemapActive
              ? "bg-violet-500/20 border-violet-500/60 text-violet-800 dark:text-violet-200"
              : "bg-violet-500/10 border-violet-500/30 text-violet-700 dark:text-violet-300 hover:bg-violet-500/20"
          }`}
        >
          <Compass className="h-4 w-4" />
          <span className="font-medium text-sm">{t("sidebar.codemap")}</span>
        </Link>
        <WikiExport
          owner={owner}
          repo={repo}
          currentBranch={currentBranch}
          currentLanguage={currentLanguage}
          className="w-full justify-start py-2"
        />
      </div>
    </div>
  );

  return (
    <DocsLayout
      tree={tree}
      nav={{
        title,
      }}
      sidebar={{
        defaultOpenLevel: 1,
        collapsible: true,
        banner: sidebarBanner,
      }}
    >
      {isLoading ? (
        <div className="flex items-center justify-center py-20">
          <div className="animate-spin rounded-full h-8 w-8 border-b-2 border-primary"></div>
        </div>
      ) : (
        children
      )}
      
      {/* Document chat assistant floating button */}
      <ChatAssistant
        context={{
          owner,
          repo,
          branch: currentBranch,
          language: currentLanguage,
          currentDocPath,
          catalogMenu: buildCatalogMenu(nodes),
        }}
      />
    </DocsLayout>
  );
}
