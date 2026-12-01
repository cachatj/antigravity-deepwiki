using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Services.Wiki;
using Xunit;

namespace OpenDeepWiki.Tests.Wiki;

public class StructuredOutputRepairTests
{
    private sealed class SamplePayload
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public List<string> Items { get; set; } = [];
    }

    [Fact]
    public void StripMarkdownFences_RemovesJsonFenceAndThinkBlocks()
    {
        var raw = """
            <think>Let me construct the JSON response carefully.</think>
            ```json
            {"id": "1", "title": "Overview", "items": ["a", "b"]}
            ```
            """;

        var stripped = StructuredOutputRepair.StripMarkdownFences(raw);
        Assert.Equal("""{"id": "1", "title": "Overview", "items": ["a", "b"]}""", stripped);
    }

    [Fact]
    public void ExtractAndParseJson_HandlesLeadingAndTrailingProseWithBracesInStrings()
    {
        var raw = """
            Here is your structured output:
            {"id": "1", "title": "Use {braces} safely", "items": ["x"]}
            Hope that helps!
            """;

        var parsed = StructuredOutputRepair.ExtractAndParseJson<SamplePayload>(raw);
        Assert.Equal("1", parsed.Id);
        Assert.Equal("Use {braces} safely", parsed.Title);
        Assert.Single(parsed.Items, "x");
    }

    [Fact]
    public void RepairJson_FixesTrailingCommasAndStrayQuoteBeforeKeyWithoutCorruptingStrings()
    {
        var malformed = """
            {
              " "id": "42",
              "title": "Keep, } inside string",
              "items": [
                "first",
                "second",
              ],
            }
            """;

        var parsed = StructuredOutputRepair.ExtractAndParseJson<SamplePayload>(malformed);
        Assert.Equal("42", parsed.Id);
        Assert.Equal("Keep, } inside string", parsed.Title);
        Assert.Equal(["first", "second"], parsed.Items);
    }

    [Fact]
    public void RepairJson_EscapesRawNewlinesInsideStringLiterals()
    {
        var raw = "{\n  \"id\": \"7\",\n  \"title\": \"Line 1\nLine 2\",\n  \"items\": [\"ok\"]\n}";

        var parsed = StructuredOutputRepair.ExtractAndParseJson<SamplePayload>(raw);
        Assert.Equal("7", parsed.Id);
        Assert.Contains("Line 1", parsed.Title);
        Assert.Contains("Line 2", parsed.Title);
    }

    [Fact]
    public void SalvageTruncatedJson_ClosesUnclosedStringsArraysAndObjects()
    {
        var truncated = """
            ```json
            {
              "id": "9",
              "title": "Architecture",
              "items": ["core", "api", "cut_off
            """;

        var parsed = StructuredOutputRepair.ExtractAndParseJson<SamplePayload>(truncated);
        Assert.Equal("9", parsed.Id);
        Assert.Equal("Architecture", parsed.Title);
        Assert.Contains("core", parsed.Items);
        Assert.Contains("api", parsed.Items);
    }

    [Fact]
    public void SalvageTruncatedJson_DropsDanglingTrailingKeyColon()
    {
        var truncated = """
            {
              "id": "10",
              "title": "Pipeline",
              "items": ["stage1"],
              "danglingKey":
            """;

        var parsed = StructuredOutputRepair.ExtractAndParseJson<SamplePayload>(truncated);
        Assert.Equal("10", parsed.Id);
        Assert.Equal("Pipeline", parsed.Title);
        Assert.Equal(["stage1"], parsed.Items);
    }

    [Fact]
    public void DecodeXmlEntities_DecodesStandardAndNumericEntities()
    {
        var decoded = StructuredOutputRepair.DecodeXmlEntities("  Auth &amp; Security &lt;v2&gt; &#39;core&#39; &quot;api&quot;  ");
        Assert.Equal("Auth & Security <v2> 'core' \"api\"", decoded);
    }

    [Fact]
    public void TrySalvageXml_RecoversTruncatedXmlAndEscapesBareAmpersands()
    {
        var truncatedXml = """
            ```xml
            <wiki_structure>
              <title>Core & Runtime</title>
              <pages>
                <page id="page-1"><title>Setup & Config</title></page>
                <page id="page-2"><title>Truncated page without closing tag
            """;

        var ok = StructuredOutputRepair.TrySalvageXml(truncatedXml, "wiki_structure", out var doc);
        Assert.True(ok);
        Assert.NotNull(doc);
        Assert.Equal("Core & Runtime", doc!.Root?.Element("title")?.Value);
        var pageTitles = doc.Root!.Descendants("page").Select(p => p.Element("title")?.Value).ToList();
        Assert.Contains("Setup & Config", pageTitles);
    }

    [Fact]
    public void ExtractXmlElementTexts_ExtractsDecodedMatchesWhenXmlIsBroken()
    {
        var broken = "<root><title>A &amp; B</title><title>C &lt; D</title><title>Unclosed";
        var titles = StructuredOutputRepair.ExtractXmlElementTexts(broken, "title");
        Assert.Equal(["A & B", "C < D"], titles);
    }

    [Fact]
    public void WikiGeneratorOptions_HasExpectedDefaultPageRetrySettings()
    {
        var options = new WikiGeneratorOptions();
        Assert.True(options.PageRetries >= 0);
        Assert.True(options.PageRetryBaseDelayMs > 0);
    }

    [Fact]
    public void WikiHtmlExportService_RendersInlineAndBlockLatexMathWithKatexSupport()
    {
        var service = new WikiHtmlExportService(NullLogger<WikiHtmlExportService>.Instance);
        var docFile = new DocFile
        {
            Id = "doc-1",
            BranchLanguageId = "bl-1",
            Content = """
                # Physics Notes

                Einstein's relation is $E = mc^2$.

                $$
                \int_0^\infty e^{-x^2} dx = \frac{\sqrt{\pi}}{2}
                $$
                """
        };
        var catalog = new DocCatalog
        {
            Id = "cat-1",
            BranchLanguageId = "bl-1",
            Title = "Physics Notes",
            Path = "physics",
            Order = 1,
            DocFileId = docFile.Id,
            DocFile = docFile
        };

        var zipBytes = service.Build(new WikiHtmlExportService.ExportRequest(
            Owner: "acme",
            Repo: "math-docs",
            Branch: "main",
            LanguageCode: "en",
            Catalogs: [catalog]));

        using var ms = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);

        var indexEntry = archive.GetEntry("index.html");
        Assert.NotNull(indexEntry);
        using var reader = new StreamReader(indexEntry!.Open());
        var html = reader.ReadToEnd();

        Assert.Contains("katex.min.css", html);
        Assert.Contains("katex.min.js", html);
        Assert.Contains("auto-render.min.js", html);
        Assert.Contains("class=\"math\"", html);
        Assert.Contains("E = mc^2", html);

        var siteJsEntry = archive.GetEntry("assets/site.js");
        Assert.NotNull(siteJsEntry);
        using var jsReader = new StreamReader(siteJsEntry!.Open());
        var siteJs = jsReader.ReadToEnd();
        Assert.Contains("renderMathInElement", siteJs);
    }
}
