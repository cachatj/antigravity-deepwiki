using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace OpenDeepWiki.Agents.Tools;

/// <summary>
/// Result of safely reading a full repository text file with encoding detection.
/// </summary>
public sealed record SafeFileReadResult(
    string Path,
    string Content,
    string Encoding,
    int LineCount);

/// <summary>
/// Unified AI Tool for repository file operations including read, search, and list.
/// All file paths are relative to the repository root - actual filesystem paths are abstracted.
/// </summary>
public class GitTool
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Le = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Be = new(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>
    /// Maximum file size (5 MB) allowed for full safe file reads.
    /// </summary>
    private const long MaxSafeFileSizeBytes = 5 * 1024 * 1024;

    /// <summary>
    /// Number of leading bytes inspected for NUL bytes to detect binary files.
    /// </summary>
    private const int BinarySniffLength = 8192;

    static GitTool()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private sealed record WorkspaceIndexEntry(string FullPath, string RelativePath, bool IsBinary);
    private sealed record CachedWorkspaceIndex(DateTime FingerprintUtc, WorkspaceIndexEntry[] Files, List<GitIgnoreRule> IgnoreRules);

    private static readonly ConcurrentDictionary<string, CachedWorkspaceIndex> WorkspaceIndexCache =
        new(PathComparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".so", ".dylib", ".bin", ".obj", ".o",
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".svg",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".zip", ".tar", ".gz", ".rar", ".7z",
        ".mp3", ".mp4", ".avi", ".mov", ".wav",
        ".ttf", ".otf", ".woff", ".woff2", ".eot",
        ".db", ".sqlite", ".mdb"
    };

    /// <summary>
    /// Invalidates the cached workspace file index (e.g., after git fetch/reset or workspace cleanup).
    /// </summary>
    public static void InvalidateWorkspaceIndex(string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return;
        }

        var normalized = Path.GetFullPath(workingDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        WorkspaceIndexCache.TryRemove(normalized, out _);
    }

    private readonly string _workingDirectory;
    private readonly string _workingDirectoryWithSeparator;
    private readonly List<GitIgnoreRule> _gitIgnoreRules;
    private readonly HashSet<string> _readFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Default maximum number of lines to read from a file.
    /// </summary>
    private const int DefaultReadLimit = 2000;

    /// <summary>
    /// Maximum characters per line before truncation.
    /// </summary>
    private const int MaxLineLength = 2000;

    /// <summary>
    /// Default context lines for grep results.
    /// </summary>
    private const int DefaultContextLines = 2;

    /// <summary>
    /// Initializes a new instance of GitTool with the specified working directory.
    /// </summary>
    /// <param name="workingDirectory">The absolute path to the repository working directory.</param>
    public GitTool(string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            throw new ArgumentException("Working directory cannot be empty.", nameof(workingDirectory));
        }

        _workingDirectory = Path.GetFullPath(workingDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(_workingDirectory))
        {
            _workingDirectory = Path.GetPathRoot(Path.GetFullPath(workingDirectory)) ?? workingDirectory;
        }

        _workingDirectoryWithSeparator = _workingDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? _workingDirectory
            : _workingDirectory + Path.DirectorySeparatorChar;

        if (!Directory.Exists(_workingDirectory))
        {
            throw new DirectoryNotFoundException($"Working directory does not exist: {_workingDirectory}");
        }

        // Reuse cached .gitignore/.deepwikiignore rules and workspace file index across pages
        _gitIgnoreRules = GetOrBuildWorkspaceIndex().IgnoreRules;
    }

    private CachedWorkspaceIndex GetOrBuildWorkspaceIndex()
    {
        var fingerprint = ComputeWorkspaceFingerprint(_workingDirectory);
        if (WorkspaceIndexCache.TryGetValue(_workingDirectory, out var cached) &&
            cached.FingerprintUtc == fingerprint)
        {
            return cached;
        }

        var ignoreRules = LoadIgnoreRules(_workingDirectory);
        var deepWikiRules = ParseIgnoreFile(Path.Combine(_workingDirectory, ".deepwikiignore"));
        var files = TryBuildIndexWithGitLsFiles(_workingDirectory, deepWikiRules)
            ?? BuildIndexByDirectoryWalk(_workingDirectory, ignoreRules);

        var built = new CachedWorkspaceIndex(fingerprint, files, ignoreRules);
        WorkspaceIndexCache[_workingDirectory] = built;
        return built;
    }

    private static DateTime ComputeWorkspaceFingerprint(string workingDirectory)
    {
        var latest = Directory.GetLastWriteTimeUtc(workingDirectory);
        var probePaths = new[]
        {
            Path.Combine(workingDirectory, ".git", "index"),
            Path.Combine(workingDirectory, ".git", "HEAD"),
            Path.Combine(workingDirectory, ".gitignore"),
            Path.Combine(workingDirectory, ".deepwikiignore")
        };

        foreach (var probe in probePaths)
        {
            if (File.Exists(probe))
            {
                var t = File.GetLastWriteTimeUtc(probe);
                if (t > latest) latest = t;
            }
        }

        return latest;
    }

    private WorkspaceIndexEntry[]? TryBuildIndexWithGitLsFiles(string workingDirectory, List<GitIgnoreRule> deepWikiRules)
    {
        if (!Directory.Exists(Path.Combine(workingDirectory, ".git")))
        {
            return null;
        }

        try
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("ls-files");
            psi.ArgumentList.Add("-z");
            psi.ArgumentList.Add("--cached");
            psi.ArgumentList.Add("--others");
            psi.ArgumentList.Add("--exclude-standard");

            using var process = Process.Start(psi);
            if (process == null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(10_000) || process.ExitCode != 0)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            var entries = new List<WorkspaceIndexEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawPath in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var relativePath = rawPath.Replace('\\', '/');
                if (IsHiddenRelativePath(relativePath) || IsIgnored(deepWikiRules, relativePath))
                {
                    continue;
                }

                if (!seen.Add(relativePath))
                {
                    continue;
                }

                var fullPath = Path.Combine(workingDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(fullPath))
                {
                    continue;
                }

                entries.Add(new WorkspaceIndexEntry(fullPath, relativePath, IsBinaryFile(relativePath)));
            }

            entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));
            return entries.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private WorkspaceIndexEntry[] BuildIndexByDirectoryWalk(string workingDirectory, List<GitIgnoreRule> ignoreRules)
    {
        var entries = new List<WorkspaceIndexEntry>();
        var directoriesToProcess = new Queue<string>();
        directoriesToProcess.Enqueue(workingDirectory);

        while (directoriesToProcess.Count > 0)
        {
            var currentDir = directoriesToProcess.Dequeue();

            string[] subDirs = Array.Empty<string>();
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            catch { /* Skip inaccessible dirs */ }

            foreach (var dir in subDirs)
            {
                var relativeDir = GetRelativePath(dir);
                if (!IsIgnored(ignoreRules, relativeDir) && !IsHiddenRelativePath(relativeDir))
                {
                    directoriesToProcess.Enqueue(dir);
                }
            }

            string[] currentFiles = Array.Empty<string>();
            try
            {
                currentFiles = Directory.GetFiles(currentDir);
            }
            catch { /* Skip inaccessible files */ }

            foreach (var file in currentFiles)
            {
                var relativePath = GetRelativePath(file);
                if (!IsIgnored(ignoreRules, relativePath) && !IsHiddenRelativePath(relativePath))
                {
                    entries.Add(new WorkspaceIndexEntry(file, relativePath, IsBinaryFile(relativePath)));
                }
            }
        }

        entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));
        return entries.ToArray();
    }

    private static bool IsHiddenRelativePath(string relativePath)
    {
        var parts = relativePath.Split('/', '\\');
        return parts.Any(p => p.StartsWith('.') && p != ".");
    }

    /// <summary>
    /// Gets the list of files that have been read by this tool instance.
    /// </summary>
    /// <returns>A list of relative file paths that were read.</returns>
    public List<string> GetReadFiles()
    {
        return _readFiles.OrderBy(f => f).ToList();
    }

    /// <summary>
    /// Clears the list of tracked read files.
    /// </summary>
    public void ClearReadFiles()
    {
        _readFiles.Clear();
    }

    /// <summary>
    /// Enumerates files matching one or more glob patterns.
    /// Supports *, **, ?, {a,b} brace alternation, and comma/semicolon-separated patterns.
    /// Automatically filters out files matching .gitignore rules.
    /// </summary>
    /// <param name="glob">Glob pattern or comma-separated glob patterns (e.g., "*.cs", "**/*.json", "**/*.sql,**/*.py")</param>
    /// <returns>Enumerable of matching file paths (full paths)</returns>
    private IEnumerable<WorkspaceIndexEntry> EnumerateIndexedFilesWithGlob(string? glob)
    {
        var patterns = ParseGlobPatterns(glob);
        var globRegexes = patterns.Count == 0
            ? null
            : patterns.Select(GlobToRegex).ToArray();

        var indexedFiles = GetOrBuildWorkspaceIndex().Files;
        foreach (var entry in indexedFiles)
        {
            if (globRegexes == null || globRegexes.Any(r => r.IsMatch(entry.RelativePath)))
            {
                yield return entry;
            }
        }
    }

    /// <summary>
    /// Splits a glob argument into individual normalized patterns.
    /// Handles comma/semicolon-separated patterns (respecting {a,b} brace groups),
    /// JSON-encoded string arrays (e.g. '["**/*.sql", "**/*.py"]'), and stray surrounding quotes.
    /// </summary>
    internal static List<string> ParseGlobPatterns(string? glob)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(glob))
        {
            return result;
        }

        var trimmed = glob.Trim();

        // Handle JSON-encoded array string if a model serialized an array into a string
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            try
            {
                var deserialized = JsonSerializer.Deserialize<string[]>(trimmed);
                if (deserialized != null)
                {
                    foreach (var item in deserialized)
                    {
                        AddCleanedGlobPattern(item, result);
                    }
                    return result;
                }
            }
            catch (JsonException)
            {
                // Not a valid JSON array — fall through to standard pattern splitting
            }
        }

        // Split on top-level commas or semicolons (ignoring commas inside {...} brace groups)
        var current = new StringBuilder();
        var braceDepth = 0;
        foreach (var c in trimmed)
        {
            if (c == '{')
            {
                braceDepth++;
                current.Append(c);
            }
            else if (c == '}')
            {
                if (braceDepth > 0) braceDepth--;
                current.Append(c);
            }
            else if ((c == ',' || c == ';') && braceDepth == 0)
            {
                AddCleanedGlobPattern(current.ToString(), result);
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        AddCleanedGlobPattern(current.ToString(), result);
        return result;
    }

    private static void AddCleanedGlobPattern(string? raw, List<string> target)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var cleaned = raw.Trim();
        // Strip matching surrounding single or double quotes (e.g. "'**/*.sql*'" -> "**/*.sql*")
        while (cleaned.Length >= 2 &&
               ((cleaned[0] == '\'' && cleaned[^1] == '\'') ||
                (cleaned[0] == '"' && cleaned[^1] == '"')))
        {
            cleaned = cleaned[1..^1].Trim();
        }

        if (!string.IsNullOrEmpty(cleaned))
        {
            target.Add(cleaned);
        }
    }

    /// <summary>
    /// Converts a glob pattern to a regex pattern.
    /// Supports: * (any chars except /), ** (any chars including /), ? (single char), {a,b} alternation.
    /// </summary>
    internal static Regex GlobToRegex(string glob)
    {
        var pattern = new StringBuilder("^");
        AppendGlobFragmentToRegex(glob, pattern);
        pattern.Append('$');
        // Avoid RegexOptions.Compiled on one-shot per-call globs
        return new Regex(pattern.ToString(), RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
    }

    private static void AppendGlobFragmentToRegex(string glob, StringBuilder pattern)
    {
        for (int i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            switch (c)
            {
                case '*':
                    if (i + 1 < glob.Length && glob[i + 1] == '*')
                    {
                        // ** matches any path including /
                        pattern.Append(".*");
                        i++; // Skip next *
                        // Skip trailing / after **
                        if (i + 1 < glob.Length && (glob[i + 1] == '/' || glob[i + 1] == '\\'))
                        {
                            i++;
                        }
                    }
                    else
                    {
                        // * matches any chars except /
                        pattern.Append("[^/\\\\]*");
                    }

                    break;
                case '?':
                    pattern.Append("[^/\\\\]");
                    break;
                case '{':
                    var closeIndex = FindMatchingBrace(glob, i);
                    if (closeIndex > i + 1)
                    {
                        var inner = glob.Substring(i + 1, closeIndex - i - 1);
                        var alternatives = SplitBraceAlternatives(inner);
                        pattern.Append("(?:");
                        for (int a = 0; a < alternatives.Count; a++)
                        {
                            if (a > 0) pattern.Append('|');
                            AppendGlobFragmentToRegex(alternatives[a], pattern);
                        }
                        pattern.Append(')');
                        i = closeIndex;
                    }
                    else
                    {
                        pattern.Append("\\{");
                    }
                    break;
                case '.':
                case '(':
                case ')':
                case '[':
                case ']':
                case '}':
                case '+':
                case '^':
                case '$':
                case '|':
                    pattern.Append('\\').Append(c);
                    break;
                case '\\':
                case '/':
                    pattern.Append("[/\\\\]");
                    break;
                default:
                    pattern.Append(c);
                    break;
            }
        }
    }

    private static int FindMatchingBrace(string s, int openIndex)
    {
        var depth = 0;
        for (int i = openIndex; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static List<string> SplitBraceAlternatives(string inner)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        foreach (var c in inner)
        {
            if (c == '{')
            {
                depth++;
                current.Append(c);
            }
            else if (c == '}')
            {
                if (depth > 0) depth--;
                current.Append(c);
            }
            else if (c == ',' && depth == 0)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }
        result.Add(current.ToString());
        return result;
    }

    /// <summary>
    /// Reads the content of a file at the specified relative path.
    /// </summary>
    /// <param name="relativePath">The path relative to the repository root.</param>
    /// <param name="offset">Line number to start reading from (1-based).</param>
    /// <param name="limit">Maximum number of lines to read.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The file content as a string with line numbers.</returns>
    [Description(@"Reads a file from the repository.

Usage:
- The path parameter must be relative to the repository root (e.g., 'src/main.cs', 'README.md')
- By default reads up to 2000 lines starting from the beginning
- You can optionally specify offset and limit for large files
- Lines longer than 2000 characters will be truncated
- Results include line numbers in 'N: content' format
- Binary files (images, executables, etc.) are not supported
- Jupyter notebooks (.ipynb) are rendered as numbered cells with source code and summarized outputs instead of raw JSON
- Hidden files/directories (starting with .) are accessible but filtered in search results")]
    public async Task<string> ReadAsync(
        [Description("Relative path to the file from repository root, e.g., 'src/main.cs' or 'docs/README.md'")]
        string relativePath,
        [Description("Line number to start reading from (1-based). Use for large files. Default: 1")]
        int offset = 1,
        [Description("Maximum number of lines to read. Use for large files. Default: 2000")]
        int limit = DefaultReadLimit,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return "ERROR: Relative path cannot be empty. Please provide a valid file path relative to the repository root.";
        }

        try
        {
            if (!TryResolveSafePath(relativePath, out var normalizedPath, out var fullPath, out var pathError))
            {
                return $"ERROR: {pathError}";
            }

            if (!File.Exists(fullPath))
            {
                return $"ERROR: File not found at path '{relativePath}'. Please verify the file path is correct and the file exists in the repository.";
            }

            if (IsBinaryFile(fullPath))
            {
                return $"ERROR: Binary file '{relativePath}' is not supported for text reading.";
            }

            var lines = await ReadFileLinesAsync(fullPath, normalizedPath, cancellationToken);
            var startIndex = Math.Max(0, offset - 1);
            var endIndex = Math.Min(lines.Length, startIndex + limit);

            // Record the files that were read
            _readFiles.Add(normalizedPath);

            var result = new StringBuilder();
            for (int i = startIndex; i < endIndex; i++)
            {
                var line = lines[i];
                if (line.Length > MaxLineLength)
                {
                    line = line[..MaxLineLength] + "... [truncated]";
                }

                result.AppendLine($"{i + 1}: {line}");
            }

            if (endIndex < lines.Length)
            {
                result.AppendLine($"[{lines.Length - endIndex} more lines not shown. Use offset/limit to read more.]");
            }

            return result.ToString();
        }
        catch (UnauthorizedAccessException)
        {
            return $"ERROR: Permission denied when trying to read '{relativePath}'. The file may have restricted access permissions.";
        }
        catch (IOException ex)
        {
            return $"ERROR: Failed to read file '{relativePath}'. IO error: {ex.Message}";
        }
        catch (Exception ex)
        {
            return $"ERROR: Unexpected error reading file '{relativePath}': {ex.Message}";
        }
    }

    /// <summary>
    /// Safely reads the complete text content of a repository file for viewers (e.g. CodeViewer).
    /// Blocks path traversal, symlinks escaping the repository root, binary files, and oversized files,
    /// and decodes non-UTF-8 files using UTF-8 -> GB18030 -> Windows-1252 -> Latin-1 fallback.
    /// </summary>
    /// <param name="relativePath">Path relative to the repository root.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The file content, normalized path, detected encoding, and line count.</returns>
    public async Task<SafeFileReadResult> ReadFullFileSafeAsync(
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveSafePath(relativePath, out var normalizedPath, out var fullPath, out var pathError))
        {
            throw new ArgumentException(pathError, nameof(relativePath));
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"File not found: '{normalizedPath}'.", normalizedPath);
        }

        if (IsBinaryFile(fullPath))
        {
            throw new NotSupportedException($"Binary file '{normalizedPath}' cannot be displayed as text.");
        }

        var fileInfo = new FileInfo(fullPath);
        if (fileInfo.Length > MaxSafeFileSizeBytes)
        {
            throw new NotSupportedException(
                $"File '{normalizedPath}' exceeds the maximum allowed size of {MaxSafeFileSizeBytes / (1024 * 1024)} MB.");
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
        if (ContainsBinaryBytes(bytes))
        {
            throw new NotSupportedException($"Binary file '{normalizedPath}' cannot be displayed as text.");
        }

        var (content, encodingName) = DecodeBytesWithFallback(bytes);
        var lineCount = CountLines(content);

        return new SafeFileReadResult(normalizedPath, content, encodingName, lineCount);
    }

    /// <summary>
    /// Reads a text file from disk using strict UTF-8 first, then GB18030/GBK,
    /// Windows-1252, and Latin-1 fallbacks so non-UTF-8 files never fail or throw.
    /// </summary>
    public static (string Content, string EncodingName) ReadTextWithFallback(string fullPath)
    {
        var bytes = File.ReadAllBytes(fullPath);
        return DecodeBytesWithFallback(bytes);
    }

    /// <summary>
    /// Asynchronously reads a text file from disk using strict UTF-8 first, then GB18030/GBK,
    /// Windows-1252, and Latin-1 fallbacks.
    /// </summary>
    public static async Task<(string Content, string EncodingName)> ReadTextWithFallbackAsync(
        string fullPath,
        CancellationToken cancellationToken = default)
    {
        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
        return DecodeBytesWithFallback(bytes);
    }

    /// <summary>
    /// Decodes raw bytes as text using strict UTF-8 first (with BOM support),
    /// then GB18030/GBK, then Windows-1252, and finally Latin-1 (lossless byte fallback).
    /// </summary>
    public static (string Content, string EncodingName) DecodeBytesWithFallback(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return (string.Empty, "utf-8");
        }

        // Check for UTF-8 BOM (EF BB BF)
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            try
            {
                return (StrictUtf8.GetString(bytes, 3, bytes.Length - 3), "utf-8");
            }
            catch (DecoderFallbackException)
            {
                // Fall through to fallback decoders
            }
        }

        // Check for UTF-16 LE BOM (FF FE)
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            try
            {
                return (StrictUtf16Le.GetString(bytes, 2, bytes.Length - 2), "utf-16le");
            }
            catch (DecoderFallbackException)
            {
                // Fall through to fallback decoders
            }
        }

        // Check for UTF-16 BE BOM (FE FF)
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            try
            {
                return (StrictUtf16Be.GetString(bytes, 2, bytes.Length - 2), "utf-16be");
            }
            catch (DecoderFallbackException)
            {
                // Fall through to fallback decoders
            }
        }

        // 1. Strict UTF-8
        try
        {
            return (StrictUtf8.GetString(bytes), "utf-8");
        }
        catch (DecoderFallbackException)
        {
            // Continue to legacy code pages
        }

        // 2. Strict GB18030 (superset of GBK / GB2312)
        if (TryDecodeStrict(bytes, "GB18030", out var gb18030Text))
        {
            return (gb18030Text, "gb18030");
        }

        if (TryDecodeStrict(bytes, "GBK", out var gbkText))
        {
            return (gbkText, "gbk");
        }

        // 3. Strict Windows-1252
        if (TryDecodeStrict(bytes, 1252, out var win1252Text))
        {
            return (win1252Text, "windows-1252");
        }

        // 4. Guaranteed lossless Latin-1 (ISO-8859-1) fallback — never throws
        return (Encoding.Latin1.GetString(bytes), "iso-8859-1");
    }

    private static bool TryDecodeStrict(byte[] bytes, string encodingName, out string result)
    {
        try
        {
            var encoding = Encoding.GetEncoding(
                encodingName,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
            result = encoding.GetString(bytes);
            return true;
        }
        catch (Exception ex) when (ex is DecoderFallbackException or ArgumentException or NotSupportedException)
        {
            result = string.Empty;
            return false;
        }
    }

    private static bool TryDecodeStrict(byte[] bytes, int codePage, out string result)
    {
        try
        {
            var encoding = Encoding.GetEncoding(
                codePage,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
            result = encoding.GetString(bytes);
            return true;
        }
        catch (Exception ex) when (ex is DecoderFallbackException or ArgumentException or NotSupportedException)
        {
            result = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// Validates a user- or model-provided relative path and resolves it strictly inside the repository root.
    /// Rejects empty paths, NUL bytes, rooted paths, '..' traversal segments, and symlinks escaping the root.
    /// </summary>
    private bool TryResolveSafePath(
        string relativePath,
        out string normalizedForwardSlashPath,
        out string fullPath,
        out string error)
    {
        normalizedForwardSlashPath = string.Empty;
        fullPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = "Relative path cannot be empty.";
            return false;
        }

        var trimmed = relativePath.Trim();
        if (trimmed.Contains('\0'))
        {
            error = "Access denied. Invalid null byte in path.";
            return false;
        }

        if (trimmed.StartsWith('/') || trimmed.StartsWith('\\') || Path.IsPathRooted(trimmed))
        {
            error = $"Access denied. Path '{relativePath}' must be relative to the repository root.";
            return false;
        }

        // Reject Windows drive-letter prefixes (e.g. "C:foo") even on non-Windows hosts
        if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            error = $"Access denied. Path '{relativePath}' must be relative to the repository root.";
            return false;
        }

        var rawSegments = trimmed.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var cleanSegments = new List<string>(rawSegments.Length);
        foreach (var segment in rawSegments)
        {
            if (segment == "..")
            {
                error = $"Access denied. Path traversal ('..') is not allowed in '{relativePath}'.";
                return false;
            }

            if (segment == ".")
            {
                continue;
            }

            cleanSegments.Add(segment);
        }

        if (cleanSegments.Count == 0)
        {
            error = "Relative path cannot point to the repository root directory itself.";
            return false;
        }

        var relativeNative = Path.Combine(cleanSegments.ToArray());
        var resolved = Path.GetFullPath(Path.Combine(_workingDirectory, relativeNative));

        if (!resolved.StartsWith(_workingDirectoryWithSeparator, PathComparison))
        {
            error = $"Access denied. The path '{relativePath}' is outside the repository boundaries.";
            return false;
        }

        // Guard against symlinks pointing outside the repository root
        if (File.Exists(resolved))
        {
            var fileInfo = new FileInfo(resolved);
            var linkTarget = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
            if (linkTarget != null)
            {
                var targetFullPath = Path.GetFullPath(linkTarget.FullName);
                if (!targetFullPath.StartsWith(_workingDirectoryWithSeparator, PathComparison))
                {
                    error = $"Access denied. Symlink '{relativePath}' resolves outside the repository boundaries.";
                    return false;
                }
            }
        }

        // Also check parent directory symlinks inside the workspace
        var parentDir = Path.GetDirectoryName(resolved);
        while (!string.IsNullOrEmpty(parentDir) &&
               parentDir.Length > _workingDirectory.Length &&
               parentDir.StartsWith(_workingDirectoryWithSeparator, PathComparison))
        {
            if (Directory.Exists(parentDir))
            {
                var dirInfo = new DirectoryInfo(parentDir);
                var linkTarget = dirInfo.ResolveLinkTarget(returnFinalTarget: true);
                if (linkTarget != null)
                {
                    var targetFullPath = Path.GetFullPath(linkTarget.FullName);
                    if (!targetFullPath.Equals(_workingDirectory, PathComparison) &&
                        !targetFullPath.StartsWith(_workingDirectoryWithSeparator, PathComparison))
                    {
                        error = $"Access denied. Directory symlink in '{relativePath}' resolves outside the repository boundaries.";
                        return false;
                    }
                }
            }
            parentDir = Path.GetDirectoryName(parentDir);
        }

        normalizedForwardSlashPath = string.Join('/', cleanSegments);
        fullPath = resolved;
        return true;
    }

    /// <summary>
    /// Detects binary content by inspecting leading bytes for NUL bytes (excluding UTF-16 BOM files).
    /// </summary>
    private static bool ContainsBinaryBytes(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return false;
        }

        // UTF-16 BOM files legitimately contain NUL bytes
        if (bytes.Length >= 2 &&
            ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
        {
            return false;
        }

        var checkLen = Math.Min(bytes.Length, BinarySniffLength);
        for (int i = 0; i < checkLen; i++)
        {
            if (bytes[i] == 0)
            {
                return true;
            }
        }

        return false;
    }

    private static string[] SplitLines(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return Array.Empty<string>();
        }

        var lines = new List<string>();
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            lines.Add(line);
        }

        return lines.ToArray();
    }

    private static int CountLines(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return 0;
        }

        var count = 0;
        using var reader = new StringReader(content);
        while (reader.ReadLine() != null)
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// Searches for patterns in repository files.
    /// </summary>
    /// <param name="pattern">The search pattern (supports regex).</param>
    /// <param name="glob">Optional glob pattern to filter files.</param>
    /// <param name="caseSensitive">Whether the search is case sensitive.</param>
    /// <param name="contextLines">Number of context lines before and after each match.</param>
    /// <param name="maxResults">Maximum number of results to return.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [Description(@"A powerful search tool for finding patterns in repository files.

Usage:
- Supports full regex syntax (e.g., 'log.*Error', 'function\s+\w+', 'class\s+\w+')
- Filter files with glob parameter (e.g., '*.cs', '*.ts', '**/*.json')
- Use caseSensitive=false for case-insensitive search (default)
- Context lines show surrounding code for better understanding
- Binary files and hidden directories (starting with .) are automatically skipped
- Results are capped at maxResults to prevent overwhelming output

Pattern Examples:
- Find class definitions: 'class\s+\w+'
- Find TODO comments: 'TODO|FIXME|HACK'
- Find function calls: 'functionName\s*\('
- Find imports: '^using|^import'")]
    public async Task<GrepResult[]> GrepAsync(
        [Description("The regex pattern to search for in file contents. Supports full regex syntax.")]
        string pattern,
        [Description("Glob pattern string to filter files (e.g., \"*.cs\", \"**/*.{sql,py}\", or comma-separated \"**/*.sql,**/*.py\"). Must be a string, not an array. Default: all files")]
        string? glob = null,
        [Description("Whether the search is case sensitive. Default: false")]
        bool caseSensitive = false,
        [Description("Number of context lines to show before and after each match. Default: 2")]
        int contextLines = DefaultContextLines,
        [Description("Maximum number of results to return. Default: 50")]
        int maxResults = 50,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return new[]
            {
                new GrepResult
                {
                    FilePath = "ERROR",
                    LineNumber = 0,
                    LineContent = "Search pattern cannot be empty. Please provide a valid regex pattern to search for.",
                    Context = "Example patterns: 'class\\s+\\w+' for class definitions, 'TODO|FIXME' for comments, '^using|^import' for imports"
                }
            };
        }

        try
        {
            // Avoid RegexOptions.Compiled on one-shot model-supplied search patterns
            var regexOptions = caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;

            Regex regex;
            try
            {
                regex = new Regex(pattern, regexOptions, TimeSpan.FromSeconds(5));
            }
            catch (ArgumentException) when (pattern.Contains(@"\\", StringComparison.Ordinal))
            {
                // Models frequently copy double-escaped regexes from prompt examples (e.g. DAG\\( or \\{%).
                var unescapedPattern = pattern.Replace(@"\\", @"\", StringComparison.Ordinal);
                regex = new Regex(unescapedPattern, regexOptions, TimeSpan.FromSeconds(5));
            }
            var results = new ConcurrentBag<GrepResult>();
            var resultCount = 0;

        await Task.Run(() =>
        {
            try
            {
                var files = EnumerateIndexedFilesWithGlob(glob)
                    .Where(entry => !entry.IsBinary)
                    .Select(entry => entry.FullPath);

                Parallel.ForEach(files, new ParallelOptions
                    {
                        CancellationToken = cancellationToken,
                        MaxDegreeOfParallelism = Environment.ProcessorCount
                    },
                    (file, state) =>
                    {
                        if (Volatile.Read(ref resultCount) >= maxResults)
                        {
                            state.Stop();
                            return;
                        }

                        try
                        {
                            SearchInFile(file, regex, contextLines, maxResults, results, ref resultCount);
                        }
                        catch
                        {
                            // Skip files that cannot be read
                        }
                    });
            }
            catch (OperationCanceledException)
            {
                // Cancelled
            }
            catch
            {
                // Return empty results if directory enumeration fails
            }
        }, cancellationToken);

        return [.. results.OrderBy(r => r.FilePath).ThenBy(r => r.LineNumber).Take(maxResults)];
        }
        catch (ArgumentException ex)
        {
            return new[]
            {
                new GrepResult
                {
                    FilePath = "ERROR",
                    LineNumber = 0,
                    LineContent = $"Invalid regex pattern: {ex.Message}",
                    Context = "Please check your regex syntax. Common issues: unescaped special characters, unmatched brackets, invalid escape sequences."
                }
            };
        }
        catch (Exception ex)
        {
            return new[]
            {
                new GrepResult
                {
                    FilePath = "ERROR",
                    LineNumber = 0,
                    LineContent = $"Search failed: {ex.Message}",
                    Context = "An unexpected error occurred during the search operation."
                }
            };
        }
    }

    /// <summary>
    /// Searches for pattern matches in a single file.
    /// </summary>
    private void SearchInFile(string file, Regex regex, int contextLines, int maxResults,
        ConcurrentBag<GrepResult> results, ref int resultCount)
    {
        var relativePath = GetRelativePath(file);
        using var reader = OpenTextForSearch(file, relativePath);
        var lineBuffer = new Queue<string>(contextLines + 1);
        var lineNumber = 0;
        string? line;

        while ((line = reader.ReadLine()) != null && Volatile.Read(ref resultCount) < maxResults)
        {
            lineNumber++;

            if (regex.IsMatch(line))
            {
                var contextBuilder = new StringBuilder();

                // Add buffered context lines before
                var bufferLineNum = lineNumber - lineBuffer.Count;
                foreach (var bufLine in lineBuffer)
                {
                    contextBuilder.AppendLine($"  {bufferLineNum}: {TruncateLine(bufLine)}");
                    bufferLineNum++;
                }

                // Add matching line
                contextBuilder.AppendLine($"> {lineNumber}: {TruncateLine(line)}");

                // Read context lines after
                for (int j = 0; j < contextLines && Volatile.Read(ref resultCount) < maxResults; j++)
                {
                    var nextLine = reader.ReadLine();
                    if (nextLine == null) break;
                    lineNumber++;
                    contextBuilder.AppendLine($"  {lineNumber}: {TruncateLine(nextLine)}");

                    // Check if next line also matches
                    if (regex.IsMatch(nextLine))
                    {
                        lineBuffer.Clear();
                        lineBuffer.Enqueue(nextLine);
                    }
                }

                results.Add(new GrepResult
                {
                    FilePath = relativePath,
                    LineNumber = lineNumber - contextLines,
                    LineContent = line.Trim(),
                    Context = contextBuilder.ToString().TrimEnd()
                });

                Interlocked.Increment(ref resultCount);
                lineBuffer.Clear();
            }
            else
            {
                // Maintain rolling buffer for context
                if (lineBuffer.Count >= contextLines)
                {
                    lineBuffer.Dequeue();
                }

                lineBuffer.Enqueue(line);
            }
        }
    }

    /// <summary>
    /// Reads a file as lines. Jupyter notebooks are rendered into readable cells; anything else is read verbatim
    /// using UTF-8 -> GB18030 -> Windows-1252 -> Latin-1 fallback decoding.
    /// Falls back to raw content if a notebook cannot be parsed.
    /// </summary>
    private static async Task<string[]> ReadFileLinesAsync(string fullPath, string displayName, CancellationToken cancellationToken)
    {
        var (text, _) = await ReadTextWithFallbackAsync(fullPath, cancellationToken);
        if (NotebookRenderer.IsNotebook(fullPath))
        {
            try
            {
                return NotebookRenderer.Render(text, displayName);
            }
            catch (System.Text.Json.JsonException)
            {
                // Not valid notebook JSON; fall through to raw read
            }
        }

        return SplitLines(text);
    }

    /// <summary>
    /// Opens a file for line-based searching. Notebooks are searched in their rendered form so
    /// matches land on readable cell source rather than escaped JSON fragments.
    /// Uses encoding fallback so non-UTF-8 files are searchable without garbling or throwing.
    /// </summary>
    private static TextReader OpenTextForSearch(string fullPath, string displayName)
    {
        var (text, _) = ReadTextWithFallback(fullPath);
        if (NotebookRenderer.IsNotebook(fullPath))
        {
            try
            {
                var rendered = NotebookRenderer.Render(text, displayName);
                return new StringReader(string.Join('\n', rendered));
            }
            catch (System.Text.Json.JsonException)
            {
                // Fall back to raw content
            }
        }

        return new StringReader(text);
    }

    /// <summary>
    /// Truncates a line if it exceeds the maximum length.
    /// </summary>
    private static string TruncateLine(string line)
    {
        return line.Length > MaxLineLength ? line[..MaxLineLength] + "..." : line;
    }

    /// <summary>
    /// Lists files in the repository matching the specified pattern.
    /// </summary>
    /// <param name="glob">Optional glob pattern filter.</param>
    /// <param name="maxResults">Maximum number of files to return.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Array of relative file paths.</returns>
    [Description(@"Lists files in the repository matching the specified pattern.

Usage:
- Returns relative file paths from repository root
- Supports full glob syntax: *, **, ?
- Hidden files/directories (starting with .) are excluded by default
- Results are sorted alphabetically
- Use maxResults to limit output for large repositories

Glob Examples:
- List all C# files: glob='*.cs'
- List all files recursively: glob='**/*'
- List TypeScript in src: glob='src/**/*.ts'
- List JSON configs: glob='**/*.json'
- Single char wildcard: glob='file?.txt'")]
    public async Task<string[]> ListFilesAsync(
        [Description("Glob pattern string (e.g., \"*.cs\", \"src/**/*.ts\", \"**/*.{sql,py}\", or comma-separated \"**/*.sql,**/*.py\"). Must be a string, not an array. Default: all files")]
        string? glob = null,
        [Description("Maximum number of files to return. Default: 50. Use higher values (100-200) for comprehensive discovery.")]
        int maxResults = 50,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            return EnumerateIndexedFilesWithGlob(glob)
                .Select(entry => entry.RelativePath)
                .Take(maxResults)
                .ToArray();
        }, cancellationToken);
    }

    /// <summary>
    /// Normalizes a path by replacing backslashes with forward slashes and removing leading slashes.
    /// </summary>
    private static string NormalizePath(string path)
    {
        // Replace backslashes with forward slashes
        var normalized = path.Replace('\\', '/');

        // Remove leading slashes
        normalized = normalized.TrimStart('/');

        // Remove any ".." components to prevent directory traversal
        var parts = normalized.Split('/').Where(p => p != ".." && p != ".").ToArray();

        return string.Join(Path.DirectorySeparatorChar.ToString(), parts);
    }

    /// <summary>
    /// Gets the relative path from the working directory.
    /// </summary>
    private string GetRelativePath(string fullPath)
    {
        var relativePath = Path.GetRelativePath(_workingDirectory, fullPath);
        // Always use forward slashes for consistency
        return relativePath.Replace('\\', '/');
    }

    /// <summary>
    /// Checks if a file is likely binary based on extension.
    /// </summary>
    private static bool IsBinaryFile(string filePath)
    {
        var extension = Path.GetExtension(filePath);
        return BinaryExtensions.Contains(extension);
    }

    /// <summary>
    /// Checks if a path contains hidden directories (starting with .).
    /// </summary>
    private bool IsHiddenPath(string fullPath)
    {
        var relativePath = GetRelativePath(fullPath);
        var parts = relativePath.Split('/', '\\');

        // Check if any directory component starts with . (except current directory)
        return parts.Any(p => p.StartsWith('.') && p != ".");
    }

    /// <summary>
    /// Checks if a relative path should be ignored based on .gitignore rules.
    /// </summary>
    /// <param name="relativePath">The relative path to check.</param>
    /// <returns>True if the path should be ignored, false otherwise.</returns>
    private bool IsIgnoredByGitIgnore(string relativePath) => IsIgnored(_gitIgnoreRules, relativePath);

    /// <summary>
    /// Checks a relative path against a list of gitignore-style rules (later rules override earlier ones).
    /// </summary>
    public static bool IsIgnored(IReadOnlyList<GitIgnoreRule> rules, string relativePath)
    {
        if (rules.Count == 0)
        {
            return false;
        }

        // Normalize path separators
        var normalizedPath = relativePath.Replace('\\', '/');

        // Check each rule in order (later rules can override earlier ones)
        var isIgnored = false;
        foreach (var rule in rules)
        {
            if (rule.Pattern.IsMatch(normalizedPath))
            {
                isIgnored = !rule.IsNegation;
            }
        }

        return isIgnored;
    }

    /// <summary>
    /// Loads .gitignore and .deepwikiignore rules from a repository root.
    /// </summary>
    public static List<GitIgnoreRule> LoadIgnoreRules(string repositoryRoot)
    {
        var rules = ParseIgnoreFile(Path.Combine(repositoryRoot, ".gitignore"));
        rules.AddRange(ParseIgnoreFile(Path.Combine(repositoryRoot, ".deepwikiignore")));
        return rules;
    }

    /// <summary>
    /// Parses a gitignore-syntax file and returns a list of ignore rules.
    /// </summary>
    /// <param name="gitignorePath">Full path to the ignore file.</param>
    /// <returns>List of parsed ignore rules (empty if the file is missing).</returns>
    private static List<GitIgnoreRule> ParseIgnoreFile(string gitignorePath)
    {
        var rules = new List<GitIgnoreRule>();

        if (!File.Exists(gitignorePath))
        {
            return rules;
        }

        try
        {
            var (content, _) = ReadTextWithFallback(gitignorePath);
            var lines = SplitLines(content);
            foreach (var line in lines)
            {
                var trimmedLine = line.Trim();

                // Skip empty lines and comments
                if (string.IsNullOrEmpty(trimmedLine) || trimmedLine.StartsWith('#'))
                {
                    continue;
                }

                var rule = ParseGitIgnorePattern(trimmedLine);
                if (rule != null)
                {
                    rules.Add(rule);
                }
            }
        }
        catch
        {
            // If we can't read the file, return empty rules
        }

        return rules;
    }

    /// <summary>
    /// Parses a single gitignore pattern into a rule.
    /// </summary>
    /// <param name="pattern">The gitignore pattern string.</param>
    /// <returns>A GitIgnoreRule or null if the pattern is invalid.</returns>
    private static GitIgnoreRule? ParseGitIgnorePattern(string pattern)
    {
        var rule = new GitIgnoreRule
        {
            OriginalPattern = pattern,
            IsNegation = false,
            DirectoryOnly = false
        };

        var workingPattern = pattern;

        // Check for negation
        if (workingPattern.StartsWith('!'))
        {
            rule.IsNegation = true;
            workingPattern = workingPattern[1..];
        }

        // Check for directory-only pattern
        if (workingPattern.EndsWith('/'))
        {
            rule.DirectoryOnly = true;
            workingPattern = workingPattern.TrimEnd('/');
        }

        // Remove leading slash (anchors to root)
        var anchoredToRoot = workingPattern.StartsWith('/');
        if (anchoredToRoot)
        {
            workingPattern = workingPattern[1..];
        }

        // Convert gitignore pattern to regex
        var regexPattern = GitIgnorePatternToRegex(workingPattern, anchoredToRoot);

        try
        {
            rule.Pattern = new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
            return rule;
        }
        catch
        {
            // Invalid regex pattern
            return null;
        }
    }

    /// <summary>
    /// Converts a gitignore pattern to a regex pattern.
    /// </summary>
    private static string GitIgnorePatternToRegex(string pattern, bool anchoredToRoot)
    {
        var sb = new StringBuilder();

        // If pattern contains /, it's relative to root; otherwise match anywhere
        var containsSlash = pattern.Contains('/');

        if (anchoredToRoot || containsSlash)
        {
            sb.Append('^');
        }
        else
        {
            sb.Append("(^|/)");
        }

        for (int i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            switch (c)
            {
                case '*':
                    if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                    {
                        // ** matches everything including /
                        if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                        {
                            // **/ matches zero or more directories
                            sb.Append("(.*/)?");
                            i += 2;
                        }
                        else
                        {
                            sb.Append(".*");
                            i++;
                        }
                    }
                    else
                    {
                        // * matches everything except /
                        sb.Append("[^/]*");
                    }
                    break;
                case '?':
                    sb.Append("[^/]");
                    break;
                case '.':
                case '(':
                case ')':
                case '[':
                case ']':
                case '{':
                case '}':
                case '+':
                case '^':
                case '$':
                case '|':
                case '\\':
                    sb.Append('\\').Append(c);
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        sb.Append("(/.*)?$");
        return sb.ToString();
    }

    /// <summary>
    /// Reads multiple files from the repository in a single batch call.
    /// Significantly reduces tool-calling round-trips compared to reading files one at a time.
    /// </summary>
    [Description(@"Reads multiple files from the repository in a single call.

Usage:
- Pass an array of repository-relative file paths (e.g., ['dags/etl.py', 'sql/01_load.sql', 'config/run.config'])
- Prefer ReadFiles over repeated ReadFile calls when inspecting several related files
- Each file is returned with a '=== FILE: <path> ===' header and line numbers
- Binary or missing files are noted inline without failing the rest of the batch")]
    public async Task<string> ReadFilesAsync(
        [Description("Array of repository-relative file paths to read")]
        string[] relativePaths,
        [Description("Maximum number of lines to read per file. Default: 500")]
        int maxLinesPerFile = 500,
        CancellationToken cancellationToken = default)
    {
        if (relativePaths == null || relativePaths.Length == 0)
        {
            return "ERROR: relativePaths cannot be empty. Provide one or more repository-relative file paths.";
        }

        const int maxBatchChars = 160_000;
        var effectiveLimit = maxLinesPerFile > 0 ? maxLinesPerFile : 500;
        var sb = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawPath in relativePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            var trimmedPath = rawPath.Trim();
            if (!seen.Add(trimmedPath))
            {
                continue;
            }

            if (sb.Length >= maxBatchChars)
            {
                sb.AppendLine($"=== SKIPPED (batch size limit reached): {trimmedPath} ===");
                continue;
            }

            var content = await ReadAsync(trimmedPath, 1, effectiveLimit, cancellationToken);
            var remaining = maxBatchChars - sb.Length;
            sb.AppendLine($"=== FILE: {trimmedPath} ===");
            if (content.Length > remaining)
            {
                sb.AppendLine(content[..Math.Max(0, remaining)]);
                sb.AppendLine("... (truncated due to batch size limit)");
            }
            else
            {
                sb.AppendLine(content);
            }
            sb.AppendLine();
        }

        return sb.Length == 0
            ? "ERROR: No valid file paths were provided."
            : sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Preloads a set of catalog-declared source files up to a character budget (~60k tokens = 240,000 chars)
    /// so they can be injected directly into the page generation prompt.
    /// All successfully preloaded files are tracked in <see cref="GetReadFiles"/>.
    /// </summary>
    public async Task<(string Content, int PreloadedCount)> PreloadFilesAsync(
        IEnumerable<string> relativePaths,
        int maxTotalChars = 240_000,
        int maxLinesPerFile = 800,
        CancellationToken cancellationToken = default)
    {
        var sb = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loadedCount = 0;

        foreach (var rawPath in relativePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            var trimmedPath = rawPath.Trim();
            if (!seen.Add(trimmedPath))
            {
                continue;
            }

            if (sb.Length >= maxTotalChars)
            {
                break;
            }

            var content = await ReadAsync(trimmedPath, 1, maxLinesPerFile, cancellationToken);
            if (content.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var remaining = maxTotalChars - sb.Length;
            if (remaining < 200)
            {
                break;
            }

            sb.AppendLine($"### `{trimmedPath}`");
            sb.AppendLine("```");
            if (content.Length > remaining - 64)
            {
                sb.AppendLine(content[..Math.Max(0, remaining - 64)]);
                sb.AppendLine("... (truncated to fit preload token budget; use ReadFile with offset/limit for more)");
            }
            else
            {
                sb.AppendLine(content);
            }
            sb.AppendLine("```");
            sb.AppendLine();
            loadedCount++;
        }

        return (sb.ToString().TrimEnd(), loadedCount);
    }

    public List<AITool> GetTools()
    {
        return new List<AITool>
        {
            AIFunctionFactory.Create(ReadAsync, new AIFunctionFactoryOptions
            {
                Name = "ReadFile"
            }),
            AIFunctionFactory.Create(ReadFilesAsync, new AIFunctionFactoryOptions
            {
                Name = "ReadFiles"
            }),
            AIFunctionFactory.Create(ListFilesAsync, new AIFunctionFactoryOptions
            {
                Name = "ListFiles"
            }),
            AIFunctionFactory.Create(GrepAsync, new AIFunctionFactoryOptions
            {
                Name = "Grep"
            })
        };
    }
}