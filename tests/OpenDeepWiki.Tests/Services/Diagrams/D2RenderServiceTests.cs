using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenDeepWiki.Agents.Tools;
using OpenDeepWiki.Services.Diagrams;
using Xunit;

namespace OpenDeepWiki.Tests.Services.Diagrams;

public class D2RenderServiceTests
{
    private static D2RenderService CreateService()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["REPOSITORIES_DIRECTORY"] = Path.Combine(Path.GetTempPath(), $"d2-test-{Guid.NewGuid():N}")
            })
            .Build();

        return new D2RenderService(config, NullLogger<D2RenderService>.Instance);
    }

    [Fact]
    public void TryValidateSecurity_BlocksFileImportsAndExternalIcons()
    {
        Assert.False(D2RenderService.TryValidateSecurity("...@/etc/passwd", out var err1));
        Assert.Contains("@file", err1);

        Assert.False(D2RenderService.TryValidateSecurity("x: @secret.d2", out var err2));
        Assert.Contains("@file", err2);

        Assert.False(D2RenderService.TryValidateSecurity("node: { icon: https://evil.example/a.png }", out var err3));
        Assert.Contains("External icon URLs", err3);
    }

    [Fact]
    public void TryValidateSecurity_AllowsQuotedAtSymbolsAndBuiltInShapes()
    {
        var validD2 = """
            direction: right
            owner: "data-eng@company.com" { shape: person }
            bq: "raw.events" { shape: cylinder }
            owner -> bq: "writes"
            """;

        Assert.True(D2RenderService.TryValidateSecurity(validD2, out var error));
        Assert.Null(error);
    }

    [Fact]
    public void ExtractD2Blocks_ExtractsMultipleBlocksOnly()
    {
        var service = CreateService();
        var markdown = """
            # Overview

            ```d2
            a -> b
            ```

            ```mermaid
            flowchart LR
              a --> b
            ```

            ```d2
            direction: right
            x -> y
            ```
            """;

        var blocks = service.ExtractD2Blocks(markdown);

        Assert.Equal(2, blocks.Count);
        Assert.Equal("a -> b", blocks[0]);
        Assert.Contains("x -> y", blocks[1]);
    }

    [Fact]
    public void NormalizeMindMapContent_PreservesD2FenceAndWrapsRawD2()
    {
        var fenced = "```d2\ndirection: right\nsrc -> dst\n```";
        Assert.Equal(fenced, MindMapTool.NormalizeMindMapContent(fenced));

        var raw = "direction: right\nsrc -> dst";
        Assert.Equal("```d2\ndirection: right\nsrc -> dst\n```", MindMapTool.NormalizeMindMapContent(raw));
    }
}
