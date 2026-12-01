using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using OpenDeepWiki.Services.Codemap;

namespace OpenDeepWiki.Endpoints;

/// <summary>
/// Interactive Codemap and in-app CodeViewer API endpoints.
/// </summary>
public static class CodemapEndpoints
{
    private static readonly JsonSerializerOptions NdjsonSerializerOptions = new()
    {
        WriteIndented = false
    };

    public static void MapCodemapEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/repos")
            .WithTags("Codemap");

        group.MapGet("/{owner}/{repo}/file", GetRepoFileAsync)
            .WithName("GetRepoFile")
            .WithSummary("Read a source file safely from a repository")
            .WithDescription("Reads a repository text file with path traversal protection, binary detection, and non-UTF-8 encoding fallback.");

        group.MapPost("/{owner}/{repo}/codemap", GenerateCodemapAsync)
            .WithName("GenerateCodemap")
            .WithSummary("Stream an interactive codemap for a question")
            .WithDescription("Runs the two-stage codemap generation pipeline and streams application/x-ndjson progress and codemap events.");
    }

    private static async Task<IResult> GetRepoFileAsync(
        string owner,
        string repo,
        [FromQuery] string? path,
        [FromQuery] string? branch,
        ICodemapService codemapService,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Results.BadRequest(new { error = "Query parameter 'path' is required." });
        }

        try
        {
            var result = await codemapService.ReadRepoFileAsync(owner, repo, path, branch, cancellationToken);
            return Results.Ok(result);
        }
        catch (DirectoryNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (FileNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (NotSupportedException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task GenerateCodemapAsync(
        string owner,
        string repo,
        [FromBody] CodemapRequest? request,
        ICodemapService codemapService,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Question))
        {
            httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            await httpContext.Response.WriteAsJsonAsync(
                new { error = "Field 'question' is required." },
                cancellationToken);
            return;
        }

        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        httpContext.Response.ContentType = "application/x-ndjson; charset=utf-8";
        httpContext.Response.Headers.CacheControl = "no-cache";
        httpContext.Response.Headers["X-Accel-Buffering"] = "no";

        try
        {
            await foreach (var evt in codemapService.GenerateCodemapStreamAsync(owner, repo, request, cancellationToken))
            {
                await WriteNdjsonLineAsync(httpContext.Response, evt, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected
        }
        catch (Exception ex)
        {
            await WriteNdjsonLineAsync(
                httpContext.Response,
                CodemapStreamEvent.ErrorEvent(ex.Message),
                CancellationToken.None);
        }
    }

    private static async Task WriteNdjsonLineAsync(
        HttpResponse response,
        CodemapStreamEvent evt,
        CancellationToken cancellationToken)
    {
        var line = JsonSerializer.Serialize(evt, NdjsonSerializerOptions) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);
        await response.Body.WriteAsync(bytes, cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }
}
