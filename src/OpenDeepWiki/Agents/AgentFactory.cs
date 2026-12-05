using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAI;
using OpenAI.Chat;
using System;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net.Http;

#pragma warning disable OPENAI001

namespace OpenDeepWiki.Agents
{
    public enum AiRequestType
    {
        OpenAI,
        AzureOpenAI,
        OpenAIResponses,
        Anthropic,
        Gemini,
        LMStudio
    }

    public class AiRequestOptions
    {
        public string? Endpoint { get; set; }
        public string? ApiKey { get; set; }
        public AiRequestType? RequestType { get; set; }
    }

    /// <summary>
    /// Options for creating an AI agent.
    /// </summary>
    public class AgentCreationOptions
    {
        /// <summary>
        /// The system instructions for the agent.
        /// </summary>
        public string? Instructions { get; set; }

        /// <summary>
        /// The tools available to the agent.
        /// </summary>
        public IEnumerable<AIFunction>? Tools { get; set; }

        /// <summary>
        /// The name of the agent.
        /// </summary>
        public string? Name { get; set; }
    }

    public class AgentFactory(
        IOptions<AiRequestOptions> options,
        ILoggerFactory? loggerFactory = null,
        IHttpClientFactory? httpClientFactory = null)
    {
        public const string AiHttpClientName = "OpenDeepWiki.AiProvider";
        public const string DefaultOpenAiEndpoint = "https://api.openai.com/v1";
        public const string DefaultOpenAiModel = "gpt-4o";
        public const string DefaultAnthropicEndpoint = "https://api.anthropic.com/v1";
        public const string DefaultAnthropicModel = "claude-sonnet-4-20250514";
        public const string DefaultLmStudioEndpoint = "http://127.0.0.1:1234/v1";
        public const string DefaultLmStudioModel = "google/gemma-4-e4b";
        public const string DefaultLmStudioApiKey = "lm-studio";
        public const string DefaultGeminiEndpoint = "https://generativelanguage.googleapis.com/v1beta";
        public const string DefaultGeminiModel = "gemini-4-neon";

        private static readonly ConcurrentDictionary<AiRequestType, HttpClient> SharedProviderClients = new();
        private static readonly ConcurrentDictionary<string, Google.GenAI.Client> SharedGeminiClients =
            new(StringComparer.Ordinal);

        private readonly AiRequestOptions? _options = options?.Value;
        private readonly ILoggerFactory? _loggerFactory = loggerFactory;
        private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;

        /// <summary>
        /// Obtains a pooled HttpClient for the specified provider (via IHttpClientFactory when available,
        /// or a long-lived per-provider SocketsHttpHandler pool otherwise) so TLS sessions and connections are reused.
        /// </summary>
        private static HttpClient GetOrCreateHttpClient(
            AiRequestType requestType,
            ILoggerFactory? loggerFactory = null,
            IHttpClientFactory? httpClientFactory = null)
        {
            if (httpClientFactory != null)
            {
                return httpClientFactory.CreateClient(AiHttpClientName);
            }

            return SharedProviderClients.GetOrAdd(requestType, _ =>
            {
                var socketsHandler = new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                    PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
                };
                var handler = new LoggingHttpHandler(
                    socketsHandler,
                    loggerFactory?.CreateLogger<LoggingHttpHandler>());
                // The per-request limit is enforced by OpenAIClientOptions.NetworkTimeout (see ResolveNetworkTimeout);
                // HttpClient.Timeout would otherwise cap whole streamed responses, so leave it unbounded.
                return new HttpClient(handler)
                {
                    Timeout = System.Threading.Timeout.InfiniteTimeSpan
                };
            });
        }

        private static Google.GenAI.Client GetOrCreateGeminiClient(string apiKey)
        {
            return SharedGeminiClients.GetOrAdd(apiKey, key => new Google.GenAI.Client(apiKey: key));
        }

        /// <summary>
        /// Per-request network timeout for OpenAI-compatible clients. The SDK default is 100s, which is
        /// far too short for local models (LM Studio queues concurrent requests and prompt processing of
        /// large contexts can take minutes before the first token). For streaming responses this bounds
        /// time-to-first-byte and each subsequent read.
        /// Override with AI_NETWORK_TIMEOUT_SECONDS (all providers) or LMSTUDIO_NETWORK_TIMEOUT_SECONDS.
        /// </summary>
        public static TimeSpan ResolveNetworkTimeout(AiRequestType requestType)
        {
            static int? Read(string name) =>
                int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : null;

            var seconds = requestType == AiRequestType.LMStudio
                ? Read("LMSTUDIO_NETWORK_TIMEOUT_SECONDS") ?? Read("AI_NETWORK_TIMEOUT_SECONDS") ?? 900
                : Read("AI_NETWORK_TIMEOUT_SECONDS") ?? 300;

            return TimeSpan.FromSeconds(seconds);
        }

        /// <summary>
        /// Normalizes an LM Studio endpoint URL, defaulting to http://127.0.0.1:1234/v1
        /// and ensuring the /v1 path suffix is present.
        /// </summary>
        public static string NormalizeLmStudioEndpoint(string? endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return DefaultLmStudioEndpoint;
            }

            var trimmed = endpoint.Trim().TrimEnd('/');
            if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            return $"{trimmed}/v1";
        }

        /// <summary>
        /// Resolves the model identifier for a given provider, applying provider defaults when empty.
        /// </summary>
        public static string ResolveModel(string? model, AiRequestType requestType)
        {
            if (!string.IsNullOrWhiteSpace(model))
            {
                return model.Trim();
            }

            return requestType switch
            {
                AiRequestType.LMStudio => DefaultLmStudioModel,
                AiRequestType.Gemini => DefaultGeminiModel,
                AiRequestType.Anthropic => DefaultAnthropicModel,
                AiRequestType.OpenAI or AiRequestType.OpenAIResponses => DefaultOpenAiModel,
                _ => model ?? string.Empty
            };
        }

        public static IChatClient CreateChatClientInternal(
            string model,
            AiRequestOptions options,
            ILoggerFactory? loggerFactory = null,
            IHttpClientFactory? httpClientFactory = null)
        {
            var option = ResolveOptions(options, true);
            var requestType = option.RequestType ?? AiRequestType.OpenAI;

            if (requestType == AiRequestType.Gemini)
            {
                var modelToUse = ResolveModel(model, AiRequestType.Gemini);
                var geminiClient = GetOrCreateGeminiClient(option.ApiKey ?? string.Empty);
                return new GeminiChatClient(geminiClient, modelToUse, loggerFactory?.CreateLogger<GeminiChatClient>());
            }

            var httpClient = GetOrCreateHttpClient(requestType, loggerFactory, httpClientFactory);

            if (requestType == AiRequestType.LMStudio)
            {
                var modelToUse = ResolveModel(model, AiRequestType.LMStudio);
                var endpoint = NormalizeLmStudioEndpoint(option.Endpoint);
                var apiKey = string.IsNullOrWhiteSpace(option.ApiKey)
                    ? DefaultLmStudioApiKey
                    : option.ApiKey;

                var lmStudioOptions = new OpenAIClientOptions
                {
                    Endpoint = new Uri(endpoint),
                    NetworkTimeout = ResolveNetworkTimeout(AiRequestType.LMStudio),
                    // Disable hidden SDK-level retries (default: 3) so a 15m timeout doesn't stall for 60m;
                    // LoggingHttpHandler and WikiGenerator already manage retries with backoff and logging.
                    RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
                    Transport = new HttpClientPipelineTransport(httpClient)
                };

                var lmStudioClient = new OpenAIClient(
                    new ApiKeyCredential(apiKey),
                    lmStudioOptions);

                return lmStudioClient.GetChatClient(modelToUse).AsIChatClient();
            }

            if (requestType == AiRequestType.OpenAI ||
                requestType == AiRequestType.Anthropic ||
                requestType == AiRequestType.AzureOpenAI)
            {
                // All OpenAI-compatible providers (including Anthropic via compat endpoint)
                var clientOptions = new OpenAIClientOptions
                {
                    Endpoint = new Uri(option.Endpoint ?? DefaultOpenAiEndpoint),
                    NetworkTimeout = ResolveNetworkTimeout(requestType),
                    RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
                    Transport = new HttpClientPipelineTransport(httpClient)
                };

                var openAiClient = new OpenAIClient(
                    new ApiKeyCredential(option.ApiKey ?? string.Empty),
                    clientOptions);

                return openAiClient.GetChatClient(model).AsIChatClient();
            }

            // Fallback: use OpenAI-compatible endpoint
            var fallbackOptions = new OpenAIClientOptions
            {
                Endpoint = new Uri(option.Endpoint ?? DefaultOpenAiEndpoint),
                NetworkTimeout = ResolveNetworkTimeout(requestType),
                RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
                Transport = new HttpClientPipelineTransport(httpClient)
            };

            var fallbackClient = new OpenAIClient(
                new ApiKeyCredential(option.ApiKey ?? string.Empty),
                fallbackOptions);

            return fallbackClient.GetChatClient(model).AsIChatClient();
        }

        public static AiRequestOptions ResolveOptions(
            AiRequestOptions? options,
            bool allowEnvironmentFallback)
        {
            var explicitRequestType = options?.RequestType;
            var resolved = new AiRequestOptions
            {
                ApiKey = options?.ApiKey,
                Endpoint = options?.Endpoint,
                RequestType = explicitRequestType
            };

            if (allowEnvironmentFallback && !resolved.RequestType.HasValue)
            {
                resolved.RequestType = TryParseRequestType(Environment.GetEnvironmentVariable("CHAT_REQUEST_TYPE"));
            }

            if (!resolved.RequestType.HasValue)
            {
                resolved.RequestType = AiRequestType.OpenAI;
            }

            if (resolved.RequestType == AiRequestType.LMStudio)
            {
                if (allowEnvironmentFallback)
                {
                    if (string.IsNullOrWhiteSpace(resolved.Endpoint))
                    {
                        var envEndpoint = !explicitRequestType.HasValue
                            ? Environment.GetEnvironmentVariable("ENDPOINT")
                            : null;
                        resolved.Endpoint = !string.IsNullOrWhiteSpace(envEndpoint)
                            ? envEndpoint
                            : Environment.GetEnvironmentVariable("LMSTUDIO_ENDPOINT");
                    }

                    if (string.IsNullOrWhiteSpace(resolved.ApiKey) && !explicitRequestType.HasValue)
                    {
                        resolved.ApiKey = Environment.GetEnvironmentVariable("CHAT_API_KEY");
                    }
                }

                resolved.Endpoint = NormalizeLmStudioEndpoint(resolved.Endpoint);
                resolved.ApiKey = string.IsNullOrWhiteSpace(resolved.ApiKey)
                    ? DefaultLmStudioApiKey
                    : resolved.ApiKey.Trim();

                return resolved;
            }

            if (allowEnvironmentFallback)
            {
                if (string.IsNullOrWhiteSpace(resolved.ApiKey))
                {
                    resolved.ApiKey = Environment.GetEnvironmentVariable("CHAT_API_KEY");
                }

                if (string.IsNullOrWhiteSpace(resolved.Endpoint))
                {
                    resolved.Endpoint = Environment.GetEnvironmentVariable("ENDPOINT");
                }
            }

            if (string.IsNullOrWhiteSpace(resolved.Endpoint))
            {
                resolved.Endpoint = DefaultOpenAiEndpoint;
            }

            return resolved;
        }

        public static AiRequestType? TryParseRequestType(string? requestType)
        {
            if (string.IsNullOrWhiteSpace(requestType))
            {
                return null;
            }

            var trimmed = requestType.Trim();
            if (Enum.TryParse<AiRequestType>(trimmed, true, out var parsed))
            {
                return parsed;
            }

            var normalized = trimmed
                .Replace("-", string.Empty, StringComparison.Ordinal)
                .Replace("_", string.Empty, StringComparison.Ordinal)
                .Replace(" ", string.Empty, StringComparison.Ordinal);

            if (Enum.TryParse<AiRequestType>(normalized, true, out parsed))
            {
                return parsed;
            }

            return normalized.ToLowerInvariant() switch
            {
                "google" => AiRequestType.Gemini,
                _ => null
            };
        }

        /// <summary>
        /// Creates an IChatClient with the specified tools.
        /// </summary>
        /// <param name="model">The model name to use.</param>
        /// <param name="tools">The AI tools to make available to the agent.</param>
        /// <param name="runOptions">Options for the agent run.</param>
        /// <param name="requestOptions">Optional request options override.</param>
        /// <returns>A tuple containing the IChatClient and the tools list.</returns>
        public (IChatClient Client, IList<AITool> Tools) CreateChatClientWithTools(
            string model,
            AITool[] tools,
            AgentRunOptions runOptions,
            AiRequestOptions? requestOptions = null)
        {
            var option = ResolveOptions(requestOptions ?? _options, true);

            // Ensure tools are set in chat options
            runOptions.ChatOptions ??= new ChatOptions();
            runOptions.ChatOptions.Tools = tools;
            runOptions.ChatOptions.ToolMode = ChatToolMode.Auto;
            var client = CreateChatClientInternal(model, option, _loggerFactory, _httpClientFactory);

            return (client, tools);
        }

        /// <summary>
        /// Creates a simple IChatClient without tools for translation tasks.
        /// </summary>
        /// <param name="model">The model name to use.</param>
        /// <param name="maxToken"></param>
        /// <param name="requestOptions">Optional request options override.</param>
        /// <returns>The IChatClient.</returns>
        public IChatClient CreateSimpleChatClient(
            string model,
            int maxToken = 32000,
            AiRequestOptions? requestOptions = null)
        {
            var option = ResolveOptions(requestOptions ?? _options, true);
            return CreateChatClientInternal(model, option, _loggerFactory, _httpClientFactory);
        }
    }
}