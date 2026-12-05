namespace OpenDeepWiki.Services.Diagrams;

/// <summary>
/// Result of rendering a D2 diagram to SVG.
/// </summary>
public sealed record D2RenderResult(
    bool Success,
    string? Svg,
    string? Hash,
    string? ErrorMessage,
    bool FromCache = false);

/// <summary>
/// Result of validating and pre-rendering all ```d2 blocks in Markdown content.
/// </summary>
public sealed record D2ValidationResult(
    bool IsValid,
    int BlockCount,
    IReadOnlyList<string> Errors,
    bool BinaryAvailable = true);

/// <summary>
/// Compiles declarative D2 diagram definitions into self-contained SVGs with disk caching.
/// </summary>
public interface ID2RenderService
{
    /// <summary>
    /// Whether the d2 CLI binary is available in the current environment.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Renders a D2 diagram source string to a self-contained SVG.
    /// </summary>
    Task<D2RenderResult> RenderSvgAsync(
        string d2Source,
        bool darkMode = false,
        string layout = "elk",
        bool sketch = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Extracts ```d2 fenced blocks from Markdown, validates syntax, and pre-renders light &amp; dark SVGs into cache.
    /// </summary>
    Task<D2ValidationResult> ValidateAndPreRenderMarkdownAsync(
        string markdown,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Extracts all ```d2 fenced code blocks from Markdown content.
    /// </summary>
    IReadOnlyList<string> ExtractD2Blocks(string markdown);
}
