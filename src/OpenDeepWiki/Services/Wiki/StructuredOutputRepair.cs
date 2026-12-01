using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace OpenDeepWiki.Services.Wiki;

/// <summary>
/// Utilities for repairing and salvaging LLM structured outputs (JSON and XML).
/// Handles markdown code fences, &lt;think&gt; blocks, leading/trailing prose,
/// trailing commas, stray quotes before keys, unescaped control characters inside strings,
/// XML entity decoding, bare ampersands, and truncated JSON/XML payloads.
/// </summary>
public static class StructuredOutputRepair
{
    private static readonly Regex ThinkBlockRegex = new(
        @"<think>[\s\S]*?</think>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex StrayQuoteBeforeKeyRegex = new(
        @"(?<=[{,\r\n]\s*)""\s+""([A-Za-z_][A-Za-z0-9_\-]*)""\s*:",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex InvalidXmlControlCharsRegex = new(
        @"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex BareAmpersandRegex = new(
        @"&(?!(?:amp|lt|gt|quot|apos|#\d+|#x[0-9a-fA-F]+);)",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex XmlTagTokenRegex = new(
        @"<(/?)([A-Za-z_][\w:.\-]*)([^<>]*?)(/?)>",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    public static readonly JsonSerializerOptions DefaultJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>
    /// Removes reasoning &lt;think&gt;...&lt;/think&gt; blocks from model output.
    /// </summary>
    public static string StripThinkBlocks(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        try
        {
            return ThinkBlockRegex.Replace(text, string.Empty).Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return text.Trim();
        }
    }

    /// <summary>
    /// Strips leading and trailing markdown code fences (e.g. ```json ... ```, ```xml ... ```, ``` ... ```).
    /// </summary>
    public static string StripMarkdownFences(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var cleaned = StripThinkBlocks(text).Trim();
        if (cleaned.StartsWith('\uFEFF'))
        {
            cleaned = cleaned[1..].TrimStart();
        }

        // If the entire response is wrapped in a fence
        if (cleaned.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = cleaned.IndexOf('\n');
            if (firstNewline >= 0)
            {
                cleaned = cleaned[(firstNewline + 1)..];
            }
            else
            {
                // Single-line fence like ```json{"a":1}```
                var afterTicks = cleaned[3..];
                var firstStruct = afterTicks.IndexOfAny(['{', '[', '<']);
                cleaned = firstStruct >= 0 ? afterTicks[firstStruct..] : afterTicks;
            }

            cleaned = cleaned.TrimEnd();
            if (cleaned.EndsWith("```", StringComparison.Ordinal))
            {
                cleaned = cleaned[..^3].TrimEnd();
            }

            return cleaned.Trim();
        }

        // Otherwise check if there is an embedded fenced block with a known structured payload
        var fenceStart = cleaned.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart >= 0)
        {
            var lineEnd = cleaned.IndexOf('\n', fenceStart);
            if (lineEnd > fenceStart)
            {
                var fenceHeader = cleaned[(fenceStart + 3)..lineEnd].Trim().ToLowerInvariant();
                if (fenceHeader is "" or "json" or "xml" or "jsonc" or "mermaid")
                {
                    var fenceEnd = cleaned.IndexOf("```", lineEnd + 1, StringComparison.Ordinal);
                    if (fenceEnd > lineEnd)
                    {
                        return cleaned[(lineEnd + 1)..fenceEnd].Trim();
                    }

                    // Truncated fence without closing ```
                    return cleaned[(lineEnd + 1)..].Trim();
                }
            }
        }

        return cleaned;
    }

    /// <summary>
    /// Extracts the first balanced top-level JSON object (or truncated JSON object prefix)
    /// from raw LLM output, ignoring braces inside string literals.
    /// </summary>
    public static string ExtractJsonObject(string raw, out bool wasTruncated)
    {
        wasTruncated = false;
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new JsonException("Empty model response.");
        }

        var cleaned = StripMarkdownFences(raw);
        // Fix stray quote before key names BEFORE brace scanning so string quote parity stays intact
        cleaned = StrayQuoteBeforeKeyRegex.Replace(cleaned, "\"$1\":");
        var start = cleaned.IndexOf('{');
        if (start < 0)
        {
            throw new JsonException("No JSON object found in model response.");
        }

        var depth = 0;
        var inString = false;
        var escape = false;

        for (var i = start; i < cleaned.Length; i++)
        {
            var ch = cleaned[i];
            if (inString)
            {
                if (escape)
                {
                    escape = false;
                }
                else if (ch == '\\')
                {
                    escape = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return cleaned[start..(i + 1)];
                }
            }
        }

        // Reached end-of-text before closing brace -> truncated JSON object
        wasTruncated = true;
        return cleaned[start..];
    }

    /// <summary>
    /// Applies common JSON repairs for LLM glitches:
    /// - Fixes stray quote+space before keys (e.g. <c>" "id":</c> -> <c>"id":</c>)
    /// - Removes trailing commas before <c>}</c> or <c>]</c> outside string literals
    /// - Escapes literal newlines/tabs/control chars inside JSON string literals
    /// </summary>
    public static string RepairJson(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return candidate;
        }

        var repaired = candidate.Trim();
        if (repaired.StartsWith('\uFEFF'))
        {
            repaired = repaired[1..];
        }

        // Fix stray quote before key name: `" "id":` -> `"id":`
        repaired = StrayQuoteBeforeKeyRegex.Replace(repaired, "\"$1\":");

        // Escape raw control characters inside strings and remove trailing commas outside strings
        repaired = EscapeControlCharsInJsonStrings(repaired);
        repaired = RemoveTrailingCommas(repaired);

        return repaired;
    }

    /// <summary>
    /// Salvages a truncated JSON object or array by closing any unclosed string literal,
    /// trimming dangling incomplete keys/colons/commas at the tail, and closing all open
    /// arrays and objects in reverse nesting order.
    /// </summary>
    public static string SalvageTruncatedJson(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return candidate;
        }

        var working = RepairJson(candidate).TrimEnd();
        if (working.Length == 0)
        {
            return working;
        }

        // Track nesting stack and whether we ended inside a string or escape sequence
        var stack = new Stack<char>();
        var inString = false;
        var escape = false;

        for (var i = 0; i < working.Length; i++)
        {
            var ch = working[i];
            if (inString)
            {
                if (escape)
                {
                    escape = false;
                }
                else if (ch == '\\')
                {
                    escape = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (ch)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    stack.Push('}');
                    break;
                case '[':
                    stack.Push(']');
                    break;
                case '}':
                    if (stack.Count > 0 && stack.Peek() == '}')
                    {
                        stack.Pop();
                    }
                    break;
                case ']':
                    if (stack.Count > 0 && stack.Peek() == ']')
                    {
                        stack.Pop();
                    }
                    break;
            }
        }

        var sb = new StringBuilder(working);

        if (inString)
        {
            // Remove trailing dangling backslash before closing the string
            if (escape && sb.Length > 0)
            {
                sb.Length--;
            }
            sb.Append('"');
        }

        var text = sb.ToString().TrimEnd();

        // Iteratively trim dangling incomplete tails inside an object/array:
        // - trailing comma `,`
        // - trailing `"key":` with no value
        // - trailing bare key `"key"` inside an object (without `: value`)
        // - trailing truncated primitive like `nul`, `tru`, `fals`, `-`
        text = TrimIncompleteJsonTail(text, stack);

        // Recompute open delimiters after trimming
        stack.Clear();
        inString = false;
        escape = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escape) escape = false;
                else if (ch == '\\') escape = true;
                else if (ch == '"') inString = false;
                continue;
            }

            if (ch == '"') inString = true;
            else if (ch == '{') stack.Push('}');
            else if (ch == '[') stack.Push(']');
            else if (ch == '}' && stack.Count > 0 && stack.Peek() == '}') stack.Pop();
            else if (ch == ']' && stack.Count > 0 && stack.Peek() == ']') stack.Pop();
        }

        var finalBuilder = new StringBuilder(text);
        while (stack.Count > 0)
        {
            finalBuilder.Append(stack.Pop());
        }

        return RemoveTrailingCommas(finalBuilder.ToString());
    }

    /// <summary>
    /// Extracts, repairs, and deserializes a JSON object of type <typeparamref name="T"/> from raw LLM output.
    /// Throws <see cref="JsonException"/> if the payload cannot be parsed even after repair and truncation salvage.
    /// </summary>
    public static T ExtractAndParseJson<T>(string raw, JsonSerializerOptions? options = null)
    {
        if (TryExtractAndParseJson<T>(raw, out var result, out var error, options) && result is not null)
        {
            return result;
        }

        throw new JsonException(error ?? $"Failed to deserialize JSON into {typeof(T).Name}.");
    }

    /// <summary>
    /// Best-effort extraction, repair, truncation salvage, and deserialization of a JSON object from raw LLM output.
    /// </summary>
    public static bool TryExtractAndParseJson<T>(
        string raw,
        out T? result,
        out string? error,
        JsonSerializerOptions? options = null)
    {
        result = default;
        error = null;
        var serializerOptions = options ?? DefaultJsonOptions;

        string candidate;
        bool wasTruncated;
        try
        {
            candidate = ExtractJsonObject(raw, out wasTruncated);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        // Attempt 1: direct parse
        if (!wasTruncated)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<T>(candidate, serializerOptions);
                if (parsed is not null)
                {
                    result = parsed;
                    return true;
                }
            }
            catch (JsonException)
            {
                // Proceed to repair pass
            }
        }

        // Attempt 2: repaired JSON
        var repaired = RepairJson(candidate);
        if (!wasTruncated)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<T>(repaired, serializerOptions);
                if (parsed is not null)
                {
                    result = parsed;
                    return true;
                }
            }
            catch (JsonException ex)
            {
                error = ex.Message;
            }
        }

        // Attempt 3: salvage truncated JSON
        var salvaged = SalvageTruncatedJson(candidate);
        try
        {
            var parsed = JsonSerializer.Deserialize<T>(salvaged, serializerOptions);
            if (parsed is not null)
            {
                result = parsed;
                return true;
            }
        }
        catch (JsonException ex)
        {
            error = ex.Message;
        }

        error ??= "Deserialization returned null.";
        return false;
    }

    /// <summary>
    /// Decodes XML/HTML entities (e.g. <c>&amp;amp;</c> -> <c>&amp;</c>, <c>&amp;lt;</c> -> <c>&lt;</c>, <c>&amp;#39;</c> -> <c>'</c>).
    /// </summary>
    public static string DecodeXmlEntities(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        return WebUtility.HtmlDecode(raw.Trim());
    }

    /// <summary>
    /// Repairs LLM XML output by stripping markdown fences and invalid control characters,
    /// escaping bare ampersands, isolating <c>&lt;rootTag&gt;...&lt;/rootTag&gt;</c>,
    /// and salvaging truncated XML by closing open tags.
    /// </summary>
    public static string RepairXml(string raw, string rootTag)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new XmlException("Empty XML response.");
        }

        if (string.IsNullOrWhiteSpace(rootTag))
        {
            throw new ArgumentException("Root tag cannot be empty.", nameof(rootTag));
        }

        var cleaned = StripMarkdownFences(raw);
        cleaned = InvalidXmlControlCharsRegex.Replace(cleaned, string.Empty);

        var openPattern = $@"<{Regex.Escape(rootTag)}\b[^>]*>";
        var closeToken = $"</{rootTag}>";

        var openMatch = Regex.Match(cleaned, openPattern, RegexOptions.IgnoreCase);
        if (!openMatch.Success)
        {
            throw new XmlException($"No <{rootTag}> root element found in XML response.");
        }

        var startIndex = openMatch.Index;
        var closeIndex = cleaned.IndexOf(closeToken, startIndex, StringComparison.OrdinalIgnoreCase);

        string xmlSlice;
        if (closeIndex >= 0)
        {
            xmlSlice = cleaned[startIndex..(closeIndex + closeToken.Length)];
        }
        else
        {
            // Truncated response: salvage from opening root tag onward
            xmlSlice = cleaned[startIndex..];
            xmlSlice = CloseTruncatedXml(xmlSlice, rootTag);
        }

        // Escape bare '&' not part of valid XML entities
        xmlSlice = BareAmpersandRegex.Replace(xmlSlice, "&amp;");
        return xmlSlice;
    }

    /// <summary>
    /// Attempts to repair and parse a potentially malformed or truncated XML document rooted at <paramref name="rootTag"/>.
    /// </summary>
    public static bool TrySalvageXml(string raw, string rootTag, out XDocument? document)
    {
        document = null;
        string repaired;
        try
        {
            repaired = RepairXml(raw, rootTag);
        }
        catch
        {
            return false;
        }

        try
        {
            document = XDocument.Parse(repaired, LoadOptions.None);
            return true;
        }
        catch (XmlException)
        {
            // If truncated mid-element, trim back to the last complete closing tag and re-close open ancestors
            var lastClose = repaired.LastIndexOf("</", StringComparison.Ordinal);
            while (lastClose > 0)
            {
                var closeEnd = repaired.IndexOf('>', lastClose);
                if (closeEnd < 0)
                {
                    break;
                }

                var candidate = repaired[..(closeEnd + 1)];
                candidate = CloseTruncatedXml(candidate, rootTag);
                candidate = BareAmpersandRegex.Replace(candidate, "&amp;");

                try
                {
                    document = XDocument.Parse(candidate, LoadOptions.None);
                    return true;
                }
                catch (XmlException)
                {
                    lastClose = repaired.LastIndexOf("</", lastClose - 1, StringComparison.Ordinal);
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Regex fallback for extracting decoded inner text of all complete <c>&lt;tagName&gt;...&lt;/tagName&gt;</c> elements.
    /// Useful when strict XML parsing fails on severely malformed output.
    /// </summary>
    public static List<string> ExtractXmlElementTexts(string xml, string tagName)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(xml) || string.IsNullOrWhiteSpace(tagName))
        {
            return results;
        }

        var pattern = $@"<{Regex.Escape(tagName)}\b[^>]*>([\s\S]*?)</{Regex.Escape(tagName)}>";
        foreach (Match match in Regex.Matches(xml, pattern, RegexOptions.IgnoreCase))
        {
            var decoded = DecodeXmlEntities(match.Groups[1].Value);
            if (!string.IsNullOrEmpty(decoded))
            {
                results.Add(decoded);
            }
        }

        return results;
    }

    private static string CloseTruncatedXml(string xmlFragment, string rootTag)
    {
        var trimmed = xmlFragment.TrimEnd();

        // Drop an incomplete trailing tag like `<page id="3` or `</tit`
        var lastLt = trimmed.LastIndexOf('<');
        var lastGt = trimmed.LastIndexOf('>');
        if (lastLt > lastGt)
        {
            trimmed = trimmed[..lastLt].TrimEnd();
        }

        var openTags = new Stack<string>();
        foreach (Match match in XmlTagTokenRegex.Matches(trimmed))
        {
            var isClosing = match.Groups[1].Value == "/";
            var tagName = match.Groups[2].Value;
            var isSelfClosing = match.Groups[4].Value == "/";

            if (isSelfClosing)
            {
                continue;
            }

            if (!isClosing)
            {
                openTags.Push(tagName);
            }
            else if (openTags.Count > 0 && string.Equals(openTags.Peek(), tagName, StringComparison.OrdinalIgnoreCase))
            {
                openTags.Pop();
            }
        }

        var sb = new StringBuilder(trimmed);
        if (openTags.Count == 0 && !trimmed.EndsWith($"</{rootTag}>", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append('\n').Append("</").Append(rootTag).Append('>');
        }
        else
        {
            while (openTags.Count > 0)
            {
                sb.Append("</").Append(openTags.Pop()).Append('>');
            }
        }

        return sb.ToString();
    }

    private static string EscapeControlCharsInJsonStrings(string input)
    {
        var sb = new StringBuilder(input.Length + 16);
        var inString = false;
        var escape = false;

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (inString)
            {
                if (escape)
                {
                    escape = false;
                    sb.Append(ch);
                }
                else if (ch == '\\')
                {
                    escape = true;
                    sb.Append(ch);
                }
                else if (ch == '"')
                {
                    inString = false;
                    sb.Append(ch);
                }
                else if (ch == '\n')
                {
                    sb.Append("\\n");
                }
                else if (ch == '\r')
                {
                    sb.Append("\\r");
                }
                else if (ch == '\t')
                {
                    sb.Append("\\t");
                }
                else if (ch < 0x20)
                {
                    sb.Append($"\\u{(int)ch:x4}");
                }
                else
                {
                    sb.Append(ch);
                }
            }
            else
            {
                if (ch == '"')
                {
                    inString = true;
                }

                if (ch >= 0x20 || ch is '\n' or '\r' or '\t')
                {
                    sb.Append(ch);
                }
            }
        }

        return sb.ToString();
    }

    private static string RemoveTrailingCommas(string input)
    {
        var sb = new StringBuilder(input.Length);
        var inString = false;
        var escape = false;

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (inString)
            {
                sb.Append(ch);
                if (escape)
                {
                    escape = false;
                }
                else if (ch == '\\')
                {
                    escape = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inString = true;
                sb.Append(ch);
                continue;
            }

            if (ch == ',')
            {
                // Look ahead past whitespace to see if next non-whitespace char is '}' or ']'
                var j = i + 1;
                while (j < input.Length && char.IsWhiteSpace(input[j]))
                {
                    j++;
                }

                if (j < input.Length && (input[j] == '}' || input[j] == ']'))
                {
                    continue; // Skip trailing comma
                }
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string TrimIncompleteJsonTail(string text, Stack<char> openStack)
    {
        var current = text.TrimEnd();

        // Loop to peel off incomplete key/value pairs at the end of a truncated JSON payload
        for (var guard = 0; guard < 8 && current.Length > 0; guard++)
        {
            var before = current;
            current = current.TrimEnd();

            // Strip trailing comma
            if (current.EndsWith(','))
            {
                current = current[..^1].TrimEnd();
                continue;
            }

            // Strip dangling colon + its preceding key: `, "foo":` or `{ "foo":`
            if (current.EndsWith(':'))
            {
                var withoutColon = current[..^1].TrimEnd();
                var stripped = StripTrailingJsonString(withoutColon);
                if (stripped is not null)
                {
                    current = stripped.TrimEnd();
                    if (current.EndsWith(','))
                    {
                        current = current[..^1].TrimEnd();
                    }
                    continue;
                }
            }

            // Check for truncated keyword / number token at the end (e.g. `"k": tru` or `"k": -`)
            var partialTokenMatch = Regex.Match(current, @"(?<=[:,\[])\s*(?:t(?:r(?:u)?)?|f(?:a(?:l(?:s)?)?)?|n(?:u(?:l)?)?|-)$");
            if (partialTokenMatch.Success)
            {
                current = current[..partialTokenMatch.Index].TrimEnd();
                continue;
            }

            // If we're directly inside an object (`}` on top) and end with a bare string key `"foo"` after `{` or `,`
            if (openStack.Count > 0 && openStack.Peek() == '}' && current.EndsWith('"'))
            {
                var stripped = StripTrailingJsonString(current);
                if (stripped is not null)
                {
                    var trimmedPrefix = stripped.TrimEnd();
                    if (trimmedPrefix.EndsWith(',') || trimmedPrefix.EndsWith('{'))
                    {
                        current = trimmedPrefix.EndsWith(',')
                            ? trimmedPrefix[..^1].TrimEnd()
                            : trimmedPrefix;
                        continue;
                    }
                }
            }

            if (current == before)
            {
                break;
            }
        }

        return current;
    }

    private static string? StripTrailingJsonString(string text)
    {
        if (text.Length < 2 || text[^1] != '"')
        {
            return null;
        }

        // Walk backward to find the matching unescaped opening quote
        for (var i = text.Length - 2; i >= 0; i--)
        {
            if (text[i] == '"')
            {
                // Count preceding backslashes
                var backslashes = 0;
                for (var k = i - 1; k >= 0 && text[k] == '\\'; k--)
                {
                    backslashes++;
                }

                if (backslashes % 2 == 0)
                {
                    return text[..i];
                }
            }
        }

        return null;
    }
}
