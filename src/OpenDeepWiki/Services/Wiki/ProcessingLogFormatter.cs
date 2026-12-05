using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenDeepWiki.Entities;

namespace OpenDeepWiki.Services.Wiki;

/// <summary>
/// Formats concise, single-line, secret-safe processing log messages for wiki generation,
/// tool invocations, retries, skips, and errors.
/// </summary>
public static class ProcessingLogFormatter
{
    public const int DefaultMaxMessageLength = 240;
    public const int DefaultMaxArgumentLength = 80;

    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private static readonly Regex UrlCredentialsRegex = new(
        @"(?<scheme>[a-zA-Z][a-zA-Z0-9+\-.]*://)[^/\s@]+@",
        RegexOptions.Compiled);

    private static readonly Regex AuthSchemeRegex = new(
        @"\b(?<scheme>Bearer|Basic)\s+[A-Za-z0-9\-._~+/=]{6,}\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KnownSecretTokenRegex = new(
        @"\b(?:gh[pousr]_[A-Za-z0-9_]{16,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_\-]{16,}|sk-(?:proj-|ant-)?[A-Za-z0-9_\-]{16,}|AIza[0-9A-Za-z_\-]{20,}|AKIA[0-9A-Z]{16}|xox[baprs]-[0-9A-Za-z\-]{10,}|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,})\b",
        RegexOptions.Compiled);

    private static readonly Regex SensitiveKeyValueRegex = new(
        @"(?<key>\b(?:api[_-]?key|x-api-key|access[_-]?token|auth[_-]?token|refresh[_-]?token|id[_-]?token|bearer[_-]?token|client[_-]?secret|secret[_-]?key|private[_-]?key|auth[_-]?password|password|passwd|pwd|authorization)\b)(?<sep>\s*[:=]\s*)(?<val>""[^""]*""|'[^']*'|[^\s,;}\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenericTokenValueRegex = new(
        @"(?<key>\b(?:token|secret)\b)(?<sep>\s*[:=]\s*)(?<val>""[^""]{6,}""|'[^']{6,}'|(?!\d+\b)[A-Za-z0-9\-._~+/=]{8,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> SensitiveArgumentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "apikey", "api_key", "token", "accesstoken", "access_token", "authtoken", "auth_token",
        "refreshtoken", "refresh_token", "secret", "clientsecret", "client_secret", "secretkey",
        "secret_key", "password", "passwd", "pwd", "authpassword", "auth_password",
        "authorization", "credential", "credentials", "cookie", "privatekey", "private_key"
    };

    private static readonly HashSet<string> ContentArgumentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "content", "markdown", "body", "catalogjson", "catalog_json", "nodejson", "node_json",
        "oldcontent", "old_content", "newcontent", "new_content", "code", "text", "html",
        "sourcecontent", "source_content"
    };

    private static readonly JsonSerializerOptions CatalogJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Formats a document label combining title and path/slug, e.g. "Architecture Overview [architecture-overview]".
    /// </summary>
    public static string FormatDocLabel(string? title, string? path)
    {
        var cleanTitle = SanitizeSingleLine(title, 100);
        var cleanPath = SanitizeSingleLine(path, 120);

        if (!string.IsNullOrEmpty(cleanTitle) && !string.IsNullOrEmpty(cleanPath))
        {
            if (string.Equals(cleanTitle, cleanPath, StringComparison.OrdinalIgnoreCase))
            {
                return $"[{cleanPath}]";
            }

            return $"{cleanTitle} [{cleanPath}]";
        }

        if (!string.IsNullOrEmpty(cleanPath))
        {
            return $"[{cleanPath}]";
        }

        return cleanTitle;
    }

    /// <summary>
    /// Formats a concrete, single-line log message for an AI tool invocation.
    /// Includes target paths, search patterns, or content sizes while omitting secrets and raw bodies.
    /// </summary>
    public static string FormatToolCall(
        string toolName,
        IDictionary<string, object?>? arguments,
        string? contextLabel = null,
        string? documentPath = null)
    {
        var safeToolName = string.IsNullOrWhiteSpace(toolName) ? "UnknownTool" : SanitizeSingleLine(toolName, 64);
        var prefix = FormatContextPrefix(contextLabel);
        var normalizedTool = safeToolName.Trim();

        string detail = normalizedTool.ToLowerInvariant() switch
        {
            "readfile" => FormatReadFileDetail(arguments),
            "readfiles" => FormatReadFilesDetail(arguments),
            "listfiles" => FormatListFilesDetail(arguments),
            "grep" => FormatGrepDetail(arguments),
            "writedoc" => FormatWriteDocDetail(arguments, documentPath),
            "editdoc" => FormatEditDocDetail(arguments, documentPath),
            "readdoc" or "readdocument" => FormatReadDocDetail(arguments, documentPath),
            "docexists" => FormatDocExistsDetail(arguments, documentPath),
            "readcatalog" => "reading current wiki catalog",
            "writecatalog" => FormatWriteCatalogDetail(arguments),
            "editcatalog" => FormatEditCatalogDetail(arguments),
            "writemindmapasync" or "writemindmap" => FormatWriteMindMapDetail(arguments),
            _ => FormatGenericArguments(arguments)
        };

        var message = string.IsNullOrEmpty(detail)
            ? $"{prefix}{safeToolName}"
            : $"{prefix}{safeToolName}: {detail}";

        return Truncate(message, DefaultMaxMessageLength);
    }

    /// <summary>
    /// Formats a concise [Error] log message when a tool returns an error or throws an exception.
    /// </summary>
    public static string FormatToolError(
        string toolName,
        IDictionary<string, object?>? arguments,
        string errorDetail,
        string? contextLabel = null,
        string? documentPath = null)
    {
        var safeToolName = string.IsNullOrWhiteSpace(toolName) ? "UnknownTool" : SanitizeSingleLine(toolName, 64);
        var prefix = FormatContextPrefix(contextLabel);
        var target = ExtractPrimaryTarget(safeToolName, arguments, documentPath);
        var sanitizedError = SanitizeSingleLine(errorDetail, 160);

        var message = string.IsNullOrEmpty(target)
            ? $"[Error] {prefix}{safeToolName} failed: {sanitizedError}"
            : $"[Error] {prefix}{safeToolName} failed ({target}): {sanitizedError}";

        return Truncate(message, DefaultMaxMessageLength);
    }

    /// <summary>
    /// Detects whether a serialized tool result indicates an error (e.g. "ERROR: ..." or GrepResult ERROR array)
    /// and extracts a clean single-line summary.
    /// </summary>
    public static bool TryExtractToolError(string toolName, string? resultStr, out string errorDetail)
    {
        errorDetail = string.Empty;
        if (string.IsNullOrWhiteSpace(resultStr))
        {
            return false;
        }

        var trimmed = resultStr.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            try
            {
                var unwrapped = JsonSerializer.Deserialize<string>(trimmed);
                if (!string.IsNullOrWhiteSpace(unwrapped))
                {
                    trimmed = unwrapped.Trim();
                }
            }
            catch (JsonException)
            {
                // Keep original trimmed string
            }
        }

        if (trimmed.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
        {
            errorDetail = SanitizeSingleLine(trimmed["ERROR:".Length..], 180);
            return true;
        }

        if (trimmed.StartsWith("Error:", StringComparison.OrdinalIgnoreCase))
        {
            errorDetail = SanitizeSingleLine(trimmed["Error:".Length..], 180);
            return true;
        }

        // GitTool.GrepAsync returns JSON array with FilePath = "ERROR" on invalid regex or search error
        if (trimmed.StartsWith('[') &&
            trimmed.Contains("\"ERROR\"", StringComparison.Ordinal) &&
            string.Equals(toolName, "Grep", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    var first = doc.RootElement[0];
                    if (first.ValueKind == JsonValueKind.Object &&
                        TryGetJsonStringProperty(first, "FilePath", out var fp) &&
                        string.Equals(fp, "ERROR", StringComparison.OrdinalIgnoreCase))
                    {
                        TryGetJsonStringProperty(first, "LineContent", out var lineContent);
                        errorDetail = SanitizeSingleLine(
                            string.IsNullOrWhiteSpace(lineContent) ? "Grep search failed" : lineContent,
                            180);
                        return true;
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore non-JSON results
            }
        }

        // JSON object { "error": true, "message": "..." } used by DocReadTool / ChatDocReaderTool
        if (trimmed.StartsWith('{') && trimmed.Contains("\"error\"", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("error", out var errProp) &&
                    errProp.ValueKind == JsonValueKind.True)
                {
                    TryGetJsonStringProperty(doc.RootElement, "message", out var msg);
                    errorDetail = SanitizeSingleLine(
                        string.IsNullOrWhiteSpace(msg) ? "Tool returned error" : msg,
                        180);
                    return true;
                }
            }
            catch (JsonException)
            {
                // Ignore
            }
        }

        return false;
    }

    /// <summary>
    /// Formats a sanitized, single-line exception summary including type name and HTTP status code when available.
    /// </summary>
    public static string FormatExceptionSummary(Exception ex, int maxLength = 200)
    {
        var root = UnwrapException(ex);
        var typeName = root.GetType().Name;
        var message = SanitizeSingleLine(root.Message, maxLength);

        string summary;
        if (root is HttpRequestException httpEx && httpEx.StatusCode.HasValue)
        {
            var code = (int)httpEx.StatusCode.Value;
            summary = $"{typeName} (HTTP {code} {httpEx.StatusCode.Value}): {message}";
        }
        else if (string.IsNullOrEmpty(message))
        {
            summary = typeName;
        }
        else
        {
            summary = $"{typeName}: {message}";
        }

        return Truncate(summary, maxLength);
    }

    /// <summary>
    /// Normalizes text to a single line, redacts credentials/tokens/secrets, and truncates safely.
    /// </summary>
    public static string SanitizeSingleLine(string? text, int maxLength = DefaultMaxMessageLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var singleLine = WhitespaceRegex.Replace(text.Trim(), " ");
        var redacted = RedactSecrets(singleLine);
        return Truncate(redacted, maxLength);
    }

    /// <summary>
    /// Redacts embedded credentials from a Git or HTTP URL while keeping local directory paths intact.
    /// </summary>
    public static string RedactUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        var trimmed = url.Trim();
        var redacted = UrlCredentialsRegex.Replace(trimmed, "${scheme}***@");
        return SanitizeSingleLine(redacted, 160);
    }

    /// <summary>
    /// Redacts common credential, API key, bearer token, and URL secret patterns from a string.
    /// </summary>
    public static string RedactSecrets(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = UrlCredentialsRegex.Replace(text, "${scheme}***@");
        result = AuthSchemeRegex.Replace(result, "${scheme} [REDACTED]");
        result = KnownSecretTokenRegex.Replace(result, "[REDACTED]");
        result = SensitiveKeyValueRegex.Replace(result, "${key}${sep}[REDACTED]");
        result = GenericTokenValueRegex.Replace(result, "${key}${sep}[REDACTED]");
        return result;
    }

    /// <summary>
    /// Returns a 7-character short commit SHA or "none" when missing.
    /// </summary>
    public static string ShortCommit(string? commitId)
    {
        if (string.IsNullOrWhiteSpace(commitId))
        {
            return "none";
        }

        var trimmed = commitId.Trim();
        return trimmed.Length <= 7 ? trimmed : trimmed[..7];
    }

    /// <summary>
    /// Formats a duration into a compact human-readable string (e.g. "420ms", "14.2s", "2m 15s").
    /// </summary>
    public static string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed.TotalMilliseconds < 1000)
        {
            return $"{Math.Max(0, (long)elapsed.TotalMilliseconds)}ms";
        }

        if (elapsed.TotalSeconds < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{elapsed.TotalSeconds:0.0}s");
        }

        var minutes = (int)elapsed.TotalMinutes;
        var seconds = elapsed.Seconds;
        return $"{minutes}m {seconds}s";
    }

    /// <summary>
    /// Formats a character count into a readable size string (e.g. "480 chars", "12.4 KB").
    /// </summary>
    public static string FormatContentSize(int charCount)
    {
        if (charCount < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{charCount} chars");
        }

        var kb = charCount / 1024.0;
        return string.Create(CultureInfo.InvariantCulture, $"{kb:0.1} KB ({charCount} chars)");
    }

    /// <summary>
    /// Formats a preview of changed file paths for incremental update logs.
    /// </summary>
    public static string FormatChangedFilesPreview(IReadOnlyList<string> files, int maxFiles = 5)
    {
        if (files == null || files.Count == 0)
        {
            return "none";
        }

        var preview = files
            .Take(Math.Max(1, maxFiles))
            .Select(f => SanitizeSingleLine(f, 60));

        var joined = string.Join(", ", preview);
        if (files.Count > maxFiles)
        {
            joined += $" (+{files.Count - maxFiles} more)";
        }

        return Truncate(joined, 180);
    }

    /// <summary>
    /// Counts total nodes and leaf document pages in a catalog JSON payload.
    /// </summary>
    public static (int LeafPages, int TotalNodes) CountCatalogStats(string? catalogJson)
    {
        if (string.IsNullOrWhiteSpace(catalogJson))
        {
            return (0, 0);
        }

        if (!StructuredOutputRepair.TryExtractAndParseJson<CatalogRoot>(
                catalogJson, out var root, out _, CatalogJsonOptions) ||
            root?.Items == null)
        {
            return (0, 0);
        }

        int leaves = 0;
        int total = 0;
        CountCatalogNodesRecursive(root.Items, ref leaves, ref total);
        return (leaves, total);
    }

    /// <summary>
    /// Counts heading lines (# / ## / ###) in mind map content.
    /// </summary>
    public static int CountMindMapNodes(string? mindMapContent)
    {
        if (string.IsNullOrWhiteSpace(mindMapContent))
        {
            return 0;
        }

        var count = 0;
        using var reader = new StringReader(mindMapContent);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.TrimStart().StartsWith('#'))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Determines whether a GitUrl refers to a local directory path rather than a remote URL.
    /// </summary>
    public static bool IsLocalSource(string? gitUrl)
    {
        if (string.IsNullOrWhiteSpace(gitUrl))
        {
            return false;
        }

        var path = gitUrl.Trim();
        if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Path.IsPathRooted(path);
    }

    private static string FormatContextPrefix(string? contextLabel)
    {
        var clean = SanitizeSingleLine(contextLabel, 80);
        return string.IsNullOrEmpty(clean) ? string.Empty : $"[{clean}] ";
    }

    private static string FormatReadFileDetail(IDictionary<string, object?>? arguments)
    {
        var path = GetStringArg(arguments, "relativePath", "relative_path", "path", "filePath", "file_path");
        var offset = GetIntArg(arguments, "offset", "startLine", "start_line");
        var limit = GetIntArg(arguments, "limit", "maxLines", "max_lines");

        var displayPath = string.IsNullOrEmpty(path) ? "<unspecified path>" : SanitizeSingleLine(path, 120);

        if (offset.HasValue && offset.Value > 1)
        {
            var effectiveLimit = limit is > 0 ? limit.Value : 2000;
            var endLine = offset.Value + effectiveLimit - 1;
            return $"{displayPath} (lines {offset.Value}-{endLine})";
        }

        if (limit.HasValue && limit.Value > 0 && limit.Value != 2000)
        {
            return $"{displayPath} (lines 1-{limit.Value})";
        }

        return displayPath;
    }

    private static string FormatReadFilesDetail(IDictionary<string, object?>? arguments)
    {
        var paths = GetStringArg(arguments, "relativePaths", "paths", "files");
        if (string.IsNullOrEmpty(paths))
        {
            return "batch files";
        }

        return SanitizeSingleLine(paths, DefaultMaxArgumentLength);
    }

    private static string FormatListFilesDetail(IDictionary<string, object?>? arguments)
    {
        var glob = GetStringArg(arguments, "glob", "pattern", "path", "directory");
        var maxResults = GetIntArg(arguments, "maxResults", "max_results", "limit");

        var target = string.IsNullOrEmpty(glob)
            ? "all files"
            : $"glob=\"{SanitizeSingleLine(glob, DefaultMaxArgumentLength)}\"";

        return maxResults.HasValue && maxResults.Value > 0
            ? $"{target} (max {maxResults.Value})"
            : target;
    }

    private static string FormatGrepDetail(IDictionary<string, object?>? arguments)
    {
        var pattern = GetStringArg(arguments, "pattern", "query", "regex");
        var glob = GetStringArg(arguments, "glob", "filePattern", "path");
        var caseSensitive = GetBoolArg(arguments, "caseSensitive", "case_sensitive");

        var sb = new StringBuilder();
        sb.Append(string.IsNullOrEmpty(pattern)
            ? "<empty pattern>"
            : $"\"{SanitizeSingleLine(pattern, DefaultMaxArgumentLength)}\"");

        if (!string.IsNullOrEmpty(glob))
        {
            sb.Append($" in \"{SanitizeSingleLine(glob, 60)}\"");
        }

        if (caseSensitive == true)
        {
            sb.Append(" (case-sensitive)");
        }

        return sb.ToString();
    }

    private static string FormatWriteDocDetail(IDictionary<string, object?>? arguments, string? documentPath)
    {
        var target = GetStringArg(arguments, "path", "documentPath", "slug") ?? documentPath;
        var content = GetStringArg(arguments, "content", "markdown", "body");
        var targetLabel = string.IsNullOrEmpty(target) ? "current document" : SanitizeSingleLine(target, 100);

        if (content == null)
        {
            return targetLabel;
        }

        var lines = CountLines(content);
        return $"{targetLabel} ({FormatContentSize(content.Length)}, {lines} lines)";
    }

    private static string FormatEditDocDetail(IDictionary<string, object?>? arguments, string? documentPath)
    {
        var target = GetStringArg(arguments, "path", "documentPath", "slug") ?? documentPath;
        var oldContent = GetStringArg(arguments, "oldContent", "old_content");
        var newContent = GetStringArg(arguments, "newContent", "new_content");
        var targetLabel = string.IsNullOrEmpty(target) ? "current document" : SanitizeSingleLine(target, 100);

        if (oldContent != null || newContent != null)
        {
            return $"{targetLabel} (replacing {oldContent?.Length ?? 0} chars with {newContent?.Length ?? 0} chars)";
        }

        return targetLabel;
    }

    private static string FormatReadDocDetail(IDictionary<string, object?>? arguments, string? documentPath)
    {
        var owner = GetStringArg(arguments, "owner");
        var repo = GetStringArg(arguments, "repo");
        var path = GetStringArg(arguments, "path", "documentPath", "slug") ?? documentPath;
        var startLine = GetIntArg(arguments, "startLine", "start_line", "offset");
        var endLine = GetIntArg(arguments, "endLine", "end_line");

        var target = string.IsNullOrEmpty(path) ? "current document" : SanitizeSingleLine(path, 100);
        if (!string.IsNullOrEmpty(owner) && !string.IsNullOrEmpty(repo))
        {
            target = $"{SanitizeSingleLine(owner, 40)}/{SanitizeSingleLine(repo, 40)}:{target}";
        }

        if (startLine.HasValue && endLine.HasValue)
        {
            return $"{target} (lines {startLine.Value}-{endLine.Value})";
        }

        if (startLine.HasValue && startLine.Value > 1)
        {
            return $"{target} (from line {startLine.Value})";
        }

        return target;
    }

    private static string FormatDocExistsDetail(IDictionary<string, object?>? arguments, string? documentPath)
    {
        var target = GetStringArg(arguments, "path", "documentPath", "slug") ?? documentPath;
        return string.IsNullOrEmpty(target)
            ? "checking current document"
            : $"checking {SanitizeSingleLine(target, 100)}";
    }

    private static string FormatWriteCatalogDetail(IDictionary<string, object?>? arguments)
    {
        var catalogJson = GetStringArg(arguments, "catalogJson", "catalog_json", "catalog");
        if (string.IsNullOrEmpty(catalogJson))
        {
            return "saving catalog structure";
        }

        var (leaves, nodes) = CountCatalogStats(catalogJson);
        if (nodes > 0)
        {
            return $"saving catalog ({leaves} pages, {nodes} nodes, {FormatContentSize(catalogJson.Length)})";
        }

        return $"saving catalog ({FormatContentSize(catalogJson.Length)})";
    }

    private static string FormatEditCatalogDetail(IDictionary<string, object?>? arguments)
    {
        var path = GetStringArg(arguments, "path", "nodePath");
        var nodeJson = GetStringArg(arguments, "nodeJson", "node_json");
        var target = string.IsNullOrEmpty(path) ? "<unspecified node>" : SanitizeSingleLine(path, 100);

        return nodeJson != null
            ? $"updating node \"{target}\" ({nodeJson.Length} chars)"
            : $"updating node \"{target}\"";
    }

    private static string FormatWriteMindMapDetail(IDictionary<string, object?>? arguments)
    {
        var content = GetStringArg(arguments, "content", "mindMap", "mind_map");
        if (string.IsNullOrEmpty(content))
        {
            return "saving architecture mind map";
        }

        var nodeCount = CountMindMapNodes(content);
        return nodeCount > 0
            ? $"saving architecture mind map ({nodeCount} nodes, {FormatContentSize(content.Length)})"
            : $"saving architecture mind map ({FormatContentSize(content.Length)})";
    }

    private static string FormatGenericArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments == null || arguments.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        foreach (var kv in arguments)
        {
            if (string.IsNullOrWhiteSpace(kv.Key))
            {
                continue;
            }

            var key = SanitizeSingleLine(kv.Key, 40);
            if (IsSensitiveArgumentKey(key))
            {
                parts.Add($"{key}=[REDACTED]");
                continue;
            }

            var rawValue = ConvertToRawString(kv.Value);
            if (rawValue == null)
            {
                continue;
            }

            if (ContentArgumentNames.Contains(key))
            {
                parts.Add($"{key}=<{rawValue.Length} chars>");
                continue;
            }

            var cleanVal = SanitizeSingleLine(rawValue, DefaultMaxArgumentLength);
            parts.Add($"{key}=\"{cleanVal}\"");

            if (parts.Count >= 4)
            {
                break;
            }
        }

        return string.Join(", ", parts);
    }

    private static string ExtractPrimaryTarget(
        string toolName,
        IDictionary<string, object?>? arguments,
        string? documentPath)
    {
        return toolName.ToLowerInvariant() switch
        {
            "readfile" => SanitizeSingleLine(GetStringArg(arguments, "relativePath", "relative_path", "path"), 100),
            "listfiles" => SanitizeSingleLine(GetStringArg(arguments, "glob", "pattern") ?? "all files", 80),
            "grep" => SanitizeSingleLine(GetStringArg(arguments, "pattern", "query"), 80),
            "writedoc" or "editdoc" or "readdoc" or "readdocument" or "docexists" =>
                SanitizeSingleLine(GetStringArg(arguments, "path", "documentPath", "slug") ?? documentPath, 100),
            "editcatalog" => SanitizeSingleLine(GetStringArg(arguments, "path", "nodePath"), 100),
            _ => string.Empty
        };
    }

    private static bool IsSensitiveArgumentKey(string key)
    {
        if (SensitiveArgumentNames.Contains(key))
        {
            return true;
        }

        var lower = key.ToLowerInvariant();
        return lower.Contains("password") ||
               lower.Contains("secret") ||
               lower.Contains("apikey") ||
               lower.Contains("api_key") ||
               lower.Contains("token") ||
               lower.Contains("credential") ||
               lower.Contains("authorization");
    }

    private static string? GetStringArg(IDictionary<string, object?>? arguments, params string[] keys)
    {
        if (arguments == null || arguments.Count == 0)
        {
            return null;
        }

        foreach (var key in keys)
        {
            foreach (var kv in arguments)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    return ConvertToRawString(kv.Value);
                }
            }
        }

        return null;
    }

    private static int? GetIntArg(IDictionary<string, object?>? arguments, params string[] keys)
    {
        if (arguments == null || arguments.Count == 0)
        {
            return null;
        }

        foreach (var key in keys)
        {
            foreach (var kv in arguments)
            {
                if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) || kv.Value == null)
                {
                    continue;
                }

                switch (kv.Value)
                {
                    case int i:
                        return i;
                    case long l when l is >= int.MinValue and <= int.MaxValue:
                        return (int)l;
                    case JsonElement je when je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out var parsedInt):
                        return parsedInt;
                    case JsonElement je when je.ValueKind == JsonValueKind.String && int.TryParse(je.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStrInt):
                        return parsedStrInt;
                    case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedFromStr):
                        return parsedFromStr;
                }
            }
        }

        return null;
    }

    private static bool? GetBoolArg(IDictionary<string, object?>? arguments, params string[] keys)
    {
        if (arguments == null || arguments.Count == 0)
        {
            return null;
        }

        foreach (var key in keys)
        {
            foreach (var kv in arguments)
            {
                if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) || kv.Value == null)
                {
                    continue;
                }

                switch (kv.Value)
                {
                    case bool b:
                        return b;
                    case JsonElement je when je.ValueKind == JsonValueKind.True:
                        return true;
                    case JsonElement je when je.ValueKind == JsonValueKind.False:
                        return false;
                    case JsonElement je when je.ValueKind == JsonValueKind.String && bool.TryParse(je.GetString(), out var parsedBool):
                        return parsedBool;
                    case string s when bool.TryParse(s, out var parsedFromStr):
                        return parsedFromStr;
                }
            }
        }

        return null;
    }

    private static string? ConvertToRawString(object? value)
    {
        if (value == null)
        {
            return null;
        }

        return value switch
        {
            string s => s,
            JsonElement je => je.ValueKind switch
            {
                JsonValueKind.String => je.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => je.GetRawText()
            },
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
    }

    private static bool TryGetJsonStringProperty(JsonElement obj, string propertyName, out string? value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                value = prop.Value.GetString();
                return true;
            }
        }

        value = null;
        return false;
    }

    private static Exception UnwrapException(Exception ex)
    {
        var current = ex;
        while (current != null)
        {
            if (current is AggregateException agg && agg.InnerExceptions.Count == 1)
            {
                current = agg.InnerExceptions[0];
                continue;
            }

            if (current is InvalidOperationException &&
                current.InnerException != null &&
                (current.Message.StartsWith("AI agent execution failed", StringComparison.OrdinalIgnoreCase) ||
                 current.Message.StartsWith("TranslateContentAsync failed", StringComparison.OrdinalIgnoreCase) ||
                 current.Message.StartsWith("TranslateMindMapAsync failed", StringComparison.OrdinalIgnoreCase) ||
                 current.Message.StartsWith("Failed to prepare workspace", StringComparison.OrdinalIgnoreCase)))
            {
                current = current.InnerException;
                continue;
            }

            break;
        }

        return current ?? ex;
    }

    private static int CountLines(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return 0;
        }

        var count = 1;
        foreach (var c in content)
        {
            if (c == '\n')
            {
                count++;
            }
        }

        return count;
    }

    private static void CountCatalogNodesRecursive(List<CatalogItem> items, ref int leaves, ref int total)
    {
        foreach (var item in items)
        {
            total++;
            if (item.Children.Count > 0)
            {
                CountCatalogNodesRecursive(item.Children, ref leaves, ref total);
            }
            else
            {
                leaves++;
            }
        }
    }

    private static string Truncate(string text, int maxLength)
    {
        if (maxLength <= 0 || text.Length <= maxLength)
        {
            return text;
        }

        if (maxLength <= 3)
        {
            return text[..maxLength];
        }

        return text[..(maxLength - 3)] + "...";
    }
}
