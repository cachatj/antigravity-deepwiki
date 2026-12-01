import { describe, expect, it } from "vitest";
import { buildFileUrl, isLocalRepository, quoteGitRef } from "../git-url";

describe("quoteGitRef", () => {
  it("encodes spaces while preserving path separators", () => {
    expect(quoteGitRef("docs/My Notes.md")).toBe("docs/My%20Notes.md");
  });

  it("encodes parentheses in Next.js route groups so Markdown links never break", () => {
    expect(quoteGitRef("web/app/(main)/page.tsx")).toBe(
      "web/app/%28main%29/page.tsx",
    );
  });

  it("encodes hash characters and query-like characters in file names", () => {
    expect(quoteGitRef("src/C# Notes/file#1?v=2.ts")).toBe(
      "src/C%23%20Notes/file%231%3Fv%3D2.ts",
    );
  });

  it("preserves slashes in branch names and encodes unsafe characters in segments", () => {
    expect(quoteGitRef("feature/user-auth (v2)/fix#42")).toBe(
      "feature/user-auth%20%28v2%29/fix%2342",
    );
  });

  it("avoids double-encoding valid %XX escapes while encoding stray percent signs", () => {
    expect(quoteGitRef("docs/My%20Notes/100%_done.md")).toBe(
      "docs/My%20Notes/100%25_done.md",
    );
    expect(quoteGitRef("web/app/%28main%29/page.tsx")).toBe(
      "web/app/%28main%29/page.tsx",
    );
  });
});

describe("isLocalRepository", () => {
  it("detects POSIX absolute and relative paths", () => {
    expect(isLocalRepository("/Users/dev/project")).toBe(true);
    expect(isLocalRepository("./local-repo")).toBe(true);
    expect(isLocalRepository("../local-repo")).toBe(true);
    expect(isLocalRepository("~/repos/demo")).toBe(true);
  });

  it("detects file:// and local:// URLs and Windows drive paths", () => {
    expect(isLocalRepository("file:///Users/dev/project")).toBe(true);
    expect(isLocalRepository("local://my-repo")).toBe(true);
    expect(isLocalRepository("C:\\Users\\dev\\project")).toBe(true);
  });

  it("detects owner === 'local' regardless of gitUrl", () => {
    expect(isLocalRepository(undefined, "local")).toBe(true);
    expect(isLocalRepository("https://github.com/local/repo", "local")).toBe(
      true,
    );
    expect(isLocalRepository(undefined, "LOCAL")).toBe(true);
  });

  it("returns false for standard remote Git URLs", () => {
    expect(isLocalRepository("https://github.com/org/repo", "org")).toBe(false);
    expect(isLocalRepository("git@github.com:org/repo.git", "org")).toBe(false);
    expect(isLocalRepository("https://gitlab.com/org/repo", "org")).toBe(false);
  });
});

describe("buildFileUrl", () => {
  it("builds percent-encoded GitHub file URLs for parentheses, spaces, #, and branch slashes", () => {
    expect(
      buildFileUrl(
        "https://github.com/acme/web.git",
        "feat/app (v2)",
        "web/app/(main)/My Notes#1.tsx",
      ),
    ).toBe(
      "https://github.com/acme/web/blob/feat/app%20%28v2%29/web/app/%28main%29/My%20Notes%231.tsx",
    );
  });

  it("converts SSH git@ URLs cleanly without corrupting the protocol colon", () => {
    expect(
      buildFileUrl("git@github.com:acme/web.git", "main", "app/(main)/page.tsx"),
    ).toBe("https://github.com/acme/web/blob/main/app/%28main%29/page.tsx");
  });

  it("supports GitLab, Bitbucket, and Gitee URL formats", () => {
    expect(
      buildFileUrl(
        "https://gitlab.com/acme/web",
        "release/1.0",
        "docs/My Notes.md",
      ),
    ).toBe("https://gitlab.com/acme/web/-/blob/release/1.0/docs/My%20Notes.md");

    expect(
      buildFileUrl(
        "https://bitbucket.org/acme/web",
        "main",
        "src/file#1.ts",
      ),
    ).toBe("https://bitbucket.org/acme/web/src/main/src/file%231.ts");

    expect(
      buildFileUrl(
        "https://gitee.com/acme/web",
        "main",
        "app/(main)/page.tsx",
      ),
    ).toBe("https://gitee.com/acme/web/blob/main/app/%28main%29/page.tsx");
  });

  it("returns null for local repositories", () => {
    expect(buildFileUrl("/Users/dev/repo", "main", "src/index.ts")).toBeNull();
    expect(
      buildFileUrl("file:///Users/dev/repo", "main", "src/index.ts"),
    ).toBeNull();
    expect(
      buildFileUrl("https://github.com/local/repo", "main", "src/index.ts", "local"),
    ).toBeNull();
    expect(buildFileUrl(undefined, "main", "src/index.ts", "local")).toBeNull();
  });

  it("strips leading slashes from filePath", () => {
    expect(
      buildFileUrl("https://github.com/acme/web/", "main", "/src/index.ts"),
    ).toBe("https://github.com/acme/web/blob/main/src/index.ts");
  });
});
