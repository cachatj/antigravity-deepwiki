using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace OpenDeepWiki.Agents;

/// <summary>
/// Custom HTTP message handler for intercepting and logging request/response status.
/// Supports automatic retry for 502/429 errors.
/// </summary>
public class LoggingHttpHandler : DelegatingHandler
{
    // Retries are handled at the agent/orchestration layer (WikiGenerator) so we don't multiply retry counts.
    private const int MaxRetryAttempts = 1;
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);
    private readonly ILogger<LoggingHttpHandler> _logger;

    public LoggingHttpHandler(
        HttpMessageHandler innerHandler,
        ILogger<LoggingHttpHandler>? logger = null)
        : base(innerHandler)
    {
        _logger = logger ?? NullLogger<LoggingHttpHandler>.Instance;
    }

    public LoggingHttpHandler(ILogger<LoggingHttpHandler>? logger = null)
        : this(new HttpClientHandler(), logger)
    {
    }

    private LoggingHttpHandler(ILogger<LoggingHttpHandler>? logger, bool forHttpClientFactory)
        : base()
    {
        _logger = logger ?? NullLogger<LoggingHttpHandler>.Instance;
    }

    /// <summary>
    /// Creates a <see cref="LoggingHttpHandler"/> without a pre-attached inner handler,
    /// for use with <see cref="IHttpClientFactory"/> handler pipelines.
    /// </summary>
    public static LoggingHttpHandler CreateForFactory(ILogger<LoggingHttpHandler>? logger = null)
        => new(logger, forHttpClientFactory: true);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N")[..8];
        var startTime = DateTime.UtcNow;

        _logger.LogDebug("[{RequestId}] >>> Request started: {Method} {RequestUri}", requestId, request.Method, request.RequestUri);

        var attempt = 0;
        HttpResponseMessage? response = null;

        while (attempt < MaxRetryAttempts)
        {
            attempt++;

            try
            {
                // Clone request for retries (original may have been consumed)
                var requestToSend = attempt == 1 ? request : await CloneRequestAsync(request);

                response = await base.SendAsync(requestToSend, cancellationToken);

                // Check if retry is needed
                if (ShouldRetry(response.StatusCode) && attempt < MaxRetryAttempts)
                {
                    var retryDelay = GetRetryDelay(response, attempt);
                    _logger.LogWarning(
                        "[{RequestId}] Received {StatusCode} response, retrying (attempt {Attempt}) in {RetryDelaySeconds:F0}s",
                        requestId, (int)response.StatusCode, attempt + 1, retryDelay.TotalSeconds);

                    response.Dispose();
                    await Task.Delay(retryDelay, cancellationToken);
                    continue;
                }

                break;
            }
            catch (Exception ex) when (attempt < MaxRetryAttempts && IsTransientException(ex))
            {
                var retryDelay = GetExponentialDelay(attempt);
                _logger.LogWarning(
                    ex,
                    "[{RequestId}] Transient request exception, retrying (attempt {Attempt}) in {RetryDelaySeconds:F0}s",
                    requestId, attempt + 1, retryDelay.TotalSeconds);

                await Task.Delay(retryDelay, cancellationToken);
            }
            catch (Exception ex)
            {
                var elapsed = DateTime.UtcNow - startTime;
                _logger.LogError(
                    ex,
                    "[{RequestId}] Request exception after {ElapsedMs:F0}ms",
                    requestId, elapsed.TotalMilliseconds);
                throw;
            }
        }

        var totalElapsed = DateTime.UtcNow - startTime;

        if (response != null)
        {
            _logger.LogDebug(
                "[{RequestId}] <<< Response complete: {StatusCode} {StatusReason} | elapsed: {ElapsedMs:F0}ms | attempts: {Attempts}",
                requestId, (int)response.StatusCode, response.StatusCode, totalElapsed.TotalMilliseconds, attempt);

            if (!response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogWarning(
                    "[{RequestId}] Error response: {ErrorPreview}",
                    requestId, content[..Math.Min(500, content.Length)]);
            }
        }

        return response!;
    }

    private static bool ShouldRetry(HttpStatusCode statusCode)
    {
        var i = (int)statusCode;
        if (i >= 500)
        {
            return true;
        }

        return statusCode is HttpStatusCode.BadGateway or HttpStatusCode.TooManyRequests
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
    }

    private static bool IsTransientException(Exception ex)
    {
        return ex is HttpRequestException or TaskCanceledException { InnerException: TimeoutException };
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        // Prefer Retry-After header
        if (response.Headers.RetryAfter != null)
        {
            if (response.Headers.RetryAfter.Delta.HasValue)
            {
                var delay = response.Headers.RetryAfter.Delta.Value;
                return delay > MaxRetryDelay ? MaxRetryDelay : delay;
            }

            if (response.Headers.RetryAfter.Date.HasValue)
            {
                var delay = response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
                if (delay > TimeSpan.Zero)
                {
                    return delay > MaxRetryDelay ? MaxRetryDelay : delay;
                }
            }
        }

        // Use exponential backoff
        return GetExponentialDelay(attempt);
    }

    private static TimeSpan GetExponentialDelay(int attempt)
    {
        var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt - 1) * DefaultRetryDelay.TotalSeconds);
        return delay > MaxRetryDelay ? MaxRetryDelay : delay;
    }

    private static async Task<HttpRequestMessage> CloneRequestAsync(HttpRequestMessage request)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Version = request.Version
        };

        // Copy content
        if (request.Content != null)
        {
            var content = await request.Content.ReadAsByteArrayAsync();
            clone.Content = new ByteArrayContent(content);

            // Copy content headers
            foreach (var header in request.Content.Headers)
            {
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        // Copy request headers
        foreach (var header in request.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        // Copy options
        foreach (var option in request.Options)
        {
            clone.Options.TryAdd(option.Key, option.Value);
        }

        return clone;
    }
}