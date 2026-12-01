/**
 * Utilities for detecting local vs remote repositories and constructing
 * safely percent-encoded Git platform file URLs.
 */

const VALID_PERCENT_ESCAPE_SPLIT = /(%[0-9A-Fa-f]{2})/g;
const VALID_PERCENT_ESCAPE_FULL = /^%[0-9A-Fa-f]{2}$/;
const WINDOWS_DRIVE_PATH = /^[A-Za-z]:[\\/]/;

/**
 * Percent-encode a single URL path segment according to RFC 3986 while
 * preserving existing valid `%XX` escapes and encoding stray `%` signs as
 * well as parentheses (`(`, `)`) and other characters that break CommonMark
 * link destinations.
 */
function encodePathSegment(segment: string): string {
  return segment
    .split(VALID_PERCENT_ESCAPE_SPLIT)
    .map((part) => {
      if (!part) return "";
      if (VALID_PERCENT_ESCAPE_FULL.test(part)) {
        return part;
      }
      return encodeURIComponent(part).replace(
        /[!'()*]/g,
        (ch) => `%${ch.charCodeAt(0).toString(16).toUpperCase()}`,
      );
    })
    .join("");
}

/**
 * Percent-encode a Git branch name or repository-relative file path for use
 * in a URL path. Preserves `/` separators and avoids double-encoding existing
 * valid `%XX` escapes.
 */
export function quoteGitRef(value: string): string {
  if (!value) return "";
  return value
    .split("/")
    .map((segment) => encodePathSegment(segment))
    .join("/");
}

/**
 * Determine whether a repository points to a local filesystem path rather
 * than a remote Git hosting platform.
 */
export function isLocalRepository(
  gitUrl?: string | null,
  owner?: string | null,
): boolean {
  if (owner && owner.trim().toLowerCase() === "local") {
    return true;
  }

  if (!gitUrl) {
    return false;
  }

  const trimmed = gitUrl.trim();
  if (!trimmed) {
    return false;
  }

  const lower = trimmed.toLowerCase();
  if (
    trimmed.startsWith("/") ||
    trimmed.startsWith("./") ||
    trimmed.startsWith("../") ||
    trimmed.startsWith("~/") ||
    lower.startsWith("file://") ||
    lower.startsWith("local://") ||
    lower === "local" ||
    WINDOWS_DRIVE_PATH.test(trimmed)
  ) {
    return true;
  }

  return false;
}

/**
 * Build a properly percent-encoded Git platform URL for a repository file.
 * Returns `null` for local repositories (which have no external web URL).
 */
export function buildFileUrl(
  gitUrl: string | null | undefined,
  branch: string,
  filePath: string,
  owner?: string | null,
): string | null {
  if (isLocalRepository(gitUrl, owner) || !gitUrl || !gitUrl.trim()) {
    return null;
  }

  let normalizedUrl = gitUrl.trim().replace(/\.git$/i, "");

  // Convert SCP-style SSH URL (git@host:org/repo) to HTTPS
  if (normalizedUrl.startsWith("git@")) {
    normalizedUrl = normalizedUrl.replace(/^git@([^:]+):(.+)$/, "https://$1/$2");
  }

  normalizedUrl = normalizedUrl.replace(/\/+$/, "");

  const cleanFilePath = filePath.replace(/\\/g, "/").replace(/^\/+/, "");
  const encodedBranch = quoteGitRef(branch.trim() || "main");
  const encodedPath = quoteGitRef(cleanFilePath);

  if (normalizedUrl.includes("github.com")) {
    return `${normalizedUrl}/blob/${encodedBranch}/${encodedPath}`;
  }
  if (normalizedUrl.includes("gitlab.com") || normalizedUrl.includes("gitlab")) {
    return `${normalizedUrl}/-/blob/${encodedBranch}/${encodedPath}`;
  }
  if (normalizedUrl.includes("gitee.com")) {
    return `${normalizedUrl}/blob/${encodedBranch}/${encodedPath}`;
  }
  if (normalizedUrl.includes("bitbucket.org")) {
    return `${normalizedUrl}/src/${encodedBranch}/${encodedPath}`;
  }

  return `${normalizedUrl}/blob/${encodedBranch}/${encodedPath}`;
}
