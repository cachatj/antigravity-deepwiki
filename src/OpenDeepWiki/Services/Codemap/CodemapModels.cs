using System.Text.Json.Serialization;

namespace OpenDeepWiki.Services.Codemap;

/// <summary>
/// Request payload for POST /api/v1/repos/{owner}/{repo}/codemap.
/// </summary>
public sealed class CodemapRequest
{
    [JsonPropertyName("question")]
    public string Question { get; set; } = string.Empty;

    [JsonPropertyName("branch")]
    public string? Branch { get; set; }

    [JsonPropertyName("language")]
    public string? Language { get; set; }
}

/// <summary>
/// Response payload for GET /api/v1/repos/{owner}/{repo}/file.
/// </summary>
public sealed class RepoFileResponse
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("encoding")]
    public string Encoding { get; set; } = "utf-8";

    [JsonPropertyName("lineCount")]
    public int LineCount { get; set; }
}

/// <summary>
/// Structured codemap payload streamed in {"type":"codemap","data":{...}} events.
/// </summary>
public sealed class CodemapData
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = string.Empty;

    [JsonPropertyName("sections")]
    public List<CodemapSection> Sections { get; set; } = [];
}

/// <summary>
/// Top-level numbered section of a codemap.
/// </summary>
public sealed class CodemapSection
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("guide")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Guide { get; set; }

    [JsonPropertyName("mermaid")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mermaid { get; set; }

    [JsonPropertyName("d2")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? D2 { get; set; }

    [JsonPropertyName("steps")]
    public List<CodemapStep> Steps { get; set; } = [];
}

/// <summary>
/// Actionable sub-step within a codemap section.
/// </summary>
public sealed class CodemapStep
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("citations")]
    public List<CodemapCitation> Citations { get; set; } = [];
}

/// <summary>
/// Grounded source code citation linking a codemap step to a real file and line range.
/// </summary>
public sealed class CodemapCitation
{
    [JsonPropertyName("file_path")]
    public string FilePath { get; set; } = string.Empty;

    [JsonPropertyName("start_line")]
    public int? StartLine { get; set; }

    [JsonPropertyName("end_line")]
    public int? EndLine { get; set; }

    [JsonPropertyName("snippet")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Snippet { get; set; }
}

/// <summary>
/// Single NDJSON event streamed from POST /api/v1/repos/{owner}/{repo}/codemap.
/// </summary>
public sealed class CodemapStreamEvent
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("phase")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Phase { get; set; }

    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; set; }

    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodemapData? Data { get; set; }

    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; set; }

    public static CodemapStreamEvent PhaseEvent(string phase, string status) => new()
    {
        Type = "phase",
        Phase = phase,
        Status = status
    };

    public static CodemapStreamEvent CodemapEvent(CodemapData data) => new()
    {
        Type = "codemap",
        Data = data
    };

    public static CodemapStreamEvent DoneEvent() => new()
    {
        Type = "done"
    };

    public static CodemapStreamEvent ErrorEvent(string message) => new()
    {
        Type = "error",
        Message = message
    };
}
