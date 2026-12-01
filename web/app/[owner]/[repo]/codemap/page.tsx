import { DocsPage, DocsBody } from "fumadocs-ui/page";
import { CodemapViewer } from "@/components/repo/codemap-viewer";

interface CodemapPageProps {
  params: Promise<{
    owner: string;
    repo: string;
  }>;
  searchParams: Promise<{
    branch?: string;
    lang?: string;
  }>;
}

export default async function CodemapPage({
  params,
  searchParams,
}: CodemapPageProps) {
  const { owner, repo } = await params;
  const resolvedSearchParams = await searchParams;
  const branch = resolvedSearchParams?.branch;
  const lang = resolvedSearchParams?.lang;

  return (
    <DocsPage toc={[]} full>
      <DocsBody>
        <CodemapViewer
          owner={owner}
          repo={repo}
          branch={branch}
          language={lang}
        />
      </DocsBody>
    </DocsPage>
  );
}
