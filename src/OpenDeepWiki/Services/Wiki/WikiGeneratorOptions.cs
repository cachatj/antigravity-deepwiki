using OpenDeepWiki.Agents;

namespace OpenDeepWiki.Services.Wiki;

/// <summary>
/// Configuration options for the Wiki Generator.
/// Supports separate model configurations for catalog and content generation.
/// </summary>
public class WikiGeneratorOptions
{
    /// <summary>
    /// Configuration section name in appsettings.json.
    /// </summary>
    public const string SectionName = "WikiGenerator";

    /// <summary>
    /// The AI model to use for catalog structure generation.
    /// Default: gpt-4o-mini (faster and cheaper for structural tasks).
    /// </summary>
    public string CatalogModel { get; set; } = "gemini-3.8-flash";

    /// <summary>
    /// The AI model to use for document content generation.
    /// Default: gpt-4o (better quality for content generation).
    /// </summary>
    public string ContentModel { get; set; } = "gemini-3.8-flash";

    /// <summary>
    /// Optional custom endpoint for catalog generation.
    /// If not set, falls back to the default AI endpoint.
    /// </summary>
    public string? CatalogEndpoint { get; set; }

    /// <summary>
    /// Optional custom endpoint for content generation.
    /// If not set, falls back to the default AI endpoint.
    /// </summary>
    public string? ContentEndpoint { get; set; }

    /// <summary>
    /// Optional API key for catalog generation.
    /// If not set, falls back to the default AI API key.
    /// </summary>
    public string? CatalogApiKey { get; set; }

    /// <summary>
    /// Optional API key for content generation.
    /// If not set, falls back to the default AI API key.
    /// </summary>
    public string? ContentApiKey { get; set; }

    /// <summary>
    /// The directory containing prompt template files.
    /// Default: prompts
    /// </summary>
    public string PromptsDirectory { get; set; } = "prompts";

    /// <summary>
    /// Maximum transient-error retry attempts per AI agent call.
    /// Default: 3
    /// </summary>
    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>
    /// Delay between retry attempts in milliseconds.
    /// Default: 1000
    /// </summary>
    public int RetryDelayMs { get; set; } = 1000;

    /// <summary>
    /// Maximum per-page retry attempts when a page fails due to transient errors
    /// (rate limits, 5xx, timeouts, or malformed structured output).
    /// Default: 1. Can be configured via WIKI_PAGE_RETRIES environment variable.
    /// </summary>
    public int PageRetries { get; set; } = GetNonNegativeIntFromEnv("WIKI_PAGE_RETRIES", 1);

    /// <summary>
    /// Base delay in milliseconds for exponential backoff between per-page retry attempts.
    /// Default: 1500. Can be configured via WIKI_PAGE_RETRY_BASE_DELAY_MS environment variable.
    /// </summary>
    public int PageRetryBaseDelayMs { get; set; } = GetIntFromEnv("WIKI_PAGE_RETRY_BASE_DELAY_MS", 1500);

    /// <summary>
    /// Maximum number of parallel document generation tasks.
    /// Default: 3. Can be configured via WIKI_PARALLEL_COUNT environment variable.
    /// </summary>
    public int ParallelCount { get; set; } = GetParallelCountFromEnv();

    /// <summary>
    /// Maximum model/tool round-trips per agent run.
    /// With catalog source preloading and batch ReadFiles, pages typically need 3–8 turns.
    /// Override with WIKI_MAX_TOOL_ROUND_TRIPS.
    /// </summary>
    public int MaxToolRoundTrips { get; set; } = GetIntFromEnv("WIKI_MAX_TOOL_ROUND_TRIPS", 25);

    /// <summary>
    /// Maximum output tokens for AI generation.
    /// Default: 32000
    /// </summary>
    public int MaxOutputTokens { get; set; } = 32000;

    /// <summary>
    /// Timeout in minutes for document generation tasks.
    /// Default: 30 minutes
    /// </summary>
    public int DocumentGenerationTimeoutMinutes { get; set; } = 60;

    /// <summary>
    /// Maximum length for README content before truncation.
    /// Default: 4000 characters
    /// </summary>
    public int ReadmeMaxLength { get; set; } = 4000;

    /// <summary>
    /// Maximum depth for directory tree traversal.
    /// Default: 2 levels
    /// </summary>
    public int DirectoryTreeMaxDepth { get; set; } = 2;

    /// <summary>
    /// Comma-separated list of language codes for multi-language wiki generation.
    /// Example: "en". Can be configured via WIKI_LANGUAGES environment variable.
    /// The primary language selected by user will be generated first, then translated to other languages.
    /// </summary>
    public string? Languages { get; set; } = "en";

    /// <summary>
    /// The request type for catalog generation (e.g., OpenAI, Azure, Claude).
    /// If not set, uses the default request type.
    /// </summary>
    public AiRequestType? CatalogRequestType { get; set; } = AiRequestType.Gemini;

    /// <summary>
    /// The request type for content generation (e.g., OpenAI, Azure, Claude).
    /// If not set, uses the default request type.
    /// </summary>
    public AiRequestType? ContentRequestType { get; set; } = AiRequestType.Gemini;

    /// <summary>
    /// Gets the parallel count from environment variable or returns default value.
    /// </summary>
    private static int GetIntFromEnv(string name, int defaultValue)
    {
        var envValue = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrEmpty(envValue) && int.TryParse(envValue, out var value) && value > 0
            ? value
            : defaultValue;
    }

    private static int GetNonNegativeIntFromEnv(string name, int defaultValue)
    {
        var envValue = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrEmpty(envValue) && int.TryParse(envValue, out var value) && value >= 0
            ? value
            : defaultValue;
    }

    private static int GetParallelCountFromEnv()
    {
        var envValue = Environment.GetEnvironmentVariable("WIKI_PARALLEL_COUNT");
        if (!string.IsNullOrEmpty(envValue) && int.TryParse(envValue, out var count) && count > 0)
        {
            return count;
        }

        return 8; // Default value for hosted providers (LM Studio is auto-capped to 1)
    }

    /// <summary>
    /// Gets the AiRequestOptions for catalog generation.
    /// </summary>
    /// <returns>AiRequestOptions configured for catalog generation.</returns>
    public Agents.AiRequestOptions GetCatalogRequestOptions()
    {
        return new Agents.AiRequestOptions
        {
            Endpoint = CatalogEndpoint,
            ApiKey = CatalogApiKey,
            RequestType = CatalogRequestType
        };
    }

    /// <summary>
    /// Gets the AiRequestOptions for content generation.
    /// </summary>
    /// <returns>AiRequestOptions configured for content generation.</returns>
    public Agents.AiRequestOptions GetContentRequestOptions()
    {
        return new Agents.AiRequestOptions
        {
            Endpoint = ContentEndpoint,
            ApiKey = ContentApiKey,
            RequestType = ContentRequestType
        };
    }
}