using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using OpenDeepWiki.EFCore;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Services.Diagrams;
using OpenDeepWiki.Services.Wiki;

namespace OpenDeepWiki.Agents.Tools;

/// <summary>
/// AI Tool for writing project architecture mind map content.
/// Provides methods for AI agents to create mind map documentation.
/// </summary>
public class MindMapTool
{
    private readonly IContext _context;
    private readonly string _branchLanguageId;
    private readonly ID2RenderService? _d2RenderService;

    /// <summary>
    /// Indicates whether <see cref="WriteMindMapAsync"/> has successfully persisted content.
    /// </summary>
    public bool HasWritten { get; private set; }

    /// <summary>
    /// Initializes a new instance of MindMapTool.
    /// </summary>
    /// <param name="context">The database context.</param>
    /// <param name="branchLanguageId">The branch language ID to operate on.</param>
    /// <param name="d2RenderService">Optional D2 rendering service for syntax validation and pre-rendering.</param>
    public MindMapTool(IContext context, string branchLanguageId, ID2RenderService? d2RenderService = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _branchLanguageId = branchLanguageId ?? throw new ArgumentNullException(nameof(branchLanguageId));
        _d2RenderService = d2RenderService;
    }

    /// <summary>
    /// Writes the project architecture mind map and/or lineage flow diagram content.
    /// Supports a fenced ```d2 (or legacy ```mermaid) lineage/flow diagram and/or hierarchical # ## ### outline.
    /// </summary>
    /// <param name="content">The architecture content (D2 flowchart and/or # ## ### hierarchy).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [Description(@"Writes the project architecture mind map and lineage flow diagram content.

Format:
- Include a fenced ```d2 block showing end-to-end data lineage or architecture flow
- Include hierarchical outline using # for level 1, ## for level 2, ### for level 3
- Append :file_path after heading title to link to source file

Example:
```d2
direction: right
src: ""raw.source_table"" { shape: cylinder }
stg: ""stg.cleaned"" { shape: cylinder }
src -> stg
```

# 1. Data Sources (IN)
## Source Feed:sql/01_ingest.sql
### IN: raw.source_table

Usage:
- Call this tool once with the complete content
- Content will be stored and displayed in the Project Architecture view")]
    public async Task<string> WriteMindMapAsync(
        [Description("Architecture content with a ```d2 lineage/flow diagram and/or # ## ### hierarchical outline")]
        string content,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return "ERROR: Mind map content cannot be empty. Provide a ```d2 flow diagram and/or hierarchical content using # ## ### for levels.";
        }

        content = NormalizeMindMapContent(content);

        // Validate format - should contain at least one # header, a d2 diagram, or a mermaid diagram
        var hasHeadings = content.Split('\n').Any(line => line.TrimStart().StartsWith('#'));
        var hasD2 = content.Contains("```d2", StringComparison.OrdinalIgnoreCase);
        var hasMermaid = content.Contains("```mermaid", StringComparison.OrdinalIgnoreCase);
        if (!hasHeadings && !hasD2 && !hasMermaid)
        {
            return "ERROR: Mind map content must contain a ```d2 diagram or at least one # header (# for level 1, ## for level 2, ### for level 3).";
        }

        if (_d2RenderService != null && hasD2)
        {
            var validation = await _d2RenderService.ValidateAndPreRenderMarkdownAsync(content, cancellationToken);
            if (!validation.IsValid)
            {
                return $"ERROR: Invalid D2 diagram syntax:\n{string.Join("\n", validation.Errors)}\nPlease fix the D2 syntax and call WriteMindMapAsync again.";
            }
        }

        try
        {
            // Find the branch language
            var branchLanguage = await _context.BranchLanguages
                .FirstOrDefaultAsync(bl => bl.Id == _branchLanguageId && !bl.IsDeleted, cancellationToken);

            if (branchLanguage == null)
            {
                return $"ERROR: BranchLanguage with ID '{_branchLanguageId}' not found.";
            }

            // Update the mind map content
            branchLanguage.MindMapContent = content;
            branchLanguage.MindMapStatus = MindMapStatus.Completed;
            branchLanguage.UpdateTimestamp();

            await _context.SaveChangesAsync(cancellationToken);
            HasWritten = true;
            return "SUCCESS: Mind map has been written successfully.";
        }
        catch (Exception ex)
        {
            return $"ERROR: Failed to write mind map: {ex.Message}";
        }
    }

    /// <summary>
    /// Normalizes mind map content while preserving embedded or standalone ```mermaid blocks.
    /// </summary>
    public static string NormalizeMindMapContent(string raw)
    {
        var cleaned = StructuredOutputRepair.StripThinkBlocks(raw).Trim();
        if (cleaned.StartsWith('\uFEFF'))
        {
            cleaned = cleaned[1..].TrimStart();
        }

        // Unwrap an outer markdown/text/plain fence, but preserve ```d2 and ```mermaid fences.
        if (cleaned.StartsWith("```", StringComparison.Ordinal) &&
            !cleaned.StartsWith("```d2", StringComparison.OrdinalIgnoreCase) &&
            !cleaned.StartsWith("```mermaid", StringComparison.OrdinalIgnoreCase))
        {
            var firstNewline = cleaned.IndexOf('\n');
            if (firstNewline >= 0 && cleaned.TrimEnd().EndsWith("```", StringComparison.Ordinal))
            {
                var inner = cleaned[(firstNewline + 1)..].TrimEnd();
                if (inner.EndsWith("```", StringComparison.Ordinal))
                {
                    cleaned = inner[..^3].Trim();
                }
            }
        }

        // If the model emitted a raw diagram without fences or headings, wrap it so the viewer renders it.
        var hasHeadings = cleaned.Split('\n').Any(line => line.TrimStart().StartsWith('#'));
        var hasD2Fence = cleaned.Contains("```d2", StringComparison.OrdinalIgnoreCase);
        var hasMermaidFence = cleaned.Contains("```mermaid", StringComparison.OrdinalIgnoreCase);
        if (!hasHeadings && !hasD2Fence && !hasMermaidFence)
        {
            if (IsRawMermaidDiagram(cleaned))
            {
                cleaned = $"```mermaid\n{cleaned}\n```";
            }
            else if (IsRawD2Diagram(cleaned))
            {
                cleaned = $"```d2\n{cleaned}\n```";
            }
        }

        return cleaned;
    }

    private static bool IsRawD2Diagram(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith("direction:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("->", StringComparison.Ordinal);
    }

    private static bool IsRawMermaidDiagram(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith("flowchart ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("flowchart\n", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("graph ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("graph\n", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("sequenceDiagram", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("stateDiagram", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("erDiagram", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets the available AI tools for mind map generation.
    /// </summary>
    /// <returns>Array of AI tools.</returns>
    public AITool[] GetTools()
    {
        return [AIFunctionFactory.Create(WriteMindMapAsync)];
    }
}
