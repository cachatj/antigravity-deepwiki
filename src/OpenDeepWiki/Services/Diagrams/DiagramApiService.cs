using Microsoft.AspNetCore.Mvc;

namespace OpenDeepWiki.Services.Diagrams;

/// <summary>
/// API endpoints for rendering D2 diagrams to self-contained SVGs.
/// </summary>
[MiniApi(Route = "/api/v1/diagrams")]
[Tags("Diagrams")]
public class DiagramApiService(ID2RenderService d2RenderService)
{
    /// <summary>
    /// Renders a D2 diagram definition to SVG (cached on disk by content hash).
    /// </summary>
    [HttpPost("/d2/render")]
    public async Task<IResult> RenderD2Async(
        [FromBody] D2RenderRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return Results.BadRequest(new { error = "Diagram code is required" });
        }

        var result = await d2RenderService.RenderSvgAsync(
            request.Code,
            darkMode: request.Dark,
            layout: request.Layout ?? "elk",
            sketch: request.Sketch ?? true,
            cancellationToken: cancellationToken);

        if (!result.Success || string.IsNullOrWhiteSpace(result.Svg))
        {
            return Results.BadRequest(new
            {
                error = result.ErrorMessage ?? "Failed to render D2 diagram",
                hash = result.Hash
            });
        }

        return Results.Ok(new D2RenderResponse
        {
            Svg = result.Svg,
            Hash = result.Hash ?? string.Empty,
            FromCache = result.FromCache
        });
    }
}

public sealed class D2RenderRequest
{
    public string Code { get; set; } = string.Empty;
    public bool Dark { get; set; }
    public string? Layout { get; set; }
    public bool? Sketch { get; set; }
}

public sealed class D2RenderResponse
{
    public string Svg { get; set; } = string.Empty;
    public string Hash { get; set; } = string.Empty;
    public bool FromCache { get; set; }
}
