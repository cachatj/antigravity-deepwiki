using System.Text;
using OpenDeepWiki.Agents.Tools;
using Xunit;

namespace OpenDeepWiki.Tests.Tools;

public class GitToolEncodingTests : IDisposable
{
    private readonly string _tempDir;
    private readonly GitTool _gitTool;

    static GitToolEncodingTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public GitToolEncodingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"GitToolEncodingTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _gitTool = new GitTool(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ReadFullFileSafeAsync_DecodesUtf8AndCountsLines()
    {
        var path = Path.Combine(_tempDir, "hello.cs");
        await File.WriteAllTextAsync(path, "line1\nline2\nline3\n", new UTF8Encoding(false));

        var result = await _gitTool.ReadFullFileSafeAsync("hello.cs");

        Assert.Equal("hello.cs", result.Path);
        Assert.Equal("utf-8", result.Encoding);
        Assert.Equal(3, result.LineCount);
        Assert.Contains("line2", result.Content);
    }

    [Fact]
    public async Task ReadFullFileSafeAsync_DecodesUtf8WithBomCleanly()
    {
        var path = Path.Combine(_tempDir, "bom.txt");
        await File.WriteAllTextAsync(path, "Hello BOM 世界", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var result = await _gitTool.ReadFullFileSafeAsync("bom.txt");

        Assert.Equal("utf-8", result.Encoding);
        Assert.Equal("Hello BOM 世界", result.Content);
        Assert.False(result.Content.StartsWith('\uFEFF'));
    }

    [Fact]
    public async Task ReadFullFileSafeAsync_FallsBackToGb18030ForGbkChineseFiles()
    {
        const string expected = "// 中文注释：系统架构与配置管理\npublic class Demo {}";
        var gb18030 = Encoding.GetEncoding("GB18030");
        var bytes = gb18030.GetBytes(expected);

        var filePath = Path.Combine(_tempDir, "gbk_demo.cs");
        await File.WriteAllBytesAsync(filePath, bytes);

        var safeResult = await _gitTool.ReadFullFileSafeAsync("gbk_demo.cs");
        Assert.Equal("gb18030", safeResult.Encoding);
        Assert.Equal(expected, safeResult.Content);
        Assert.Equal(2, safeResult.LineCount);

        // Verify ReadAsync and GrepAsync also decode GB18030 cleanly
        var readOutput = await _gitTool.ReadAsync("gbk_demo.cs");
        Assert.Contains("系统架构与配置管理", readOutput);

        var grepResults = await _gitTool.GrepAsync("系统架构");
        Assert.Single(grepResults);
        Assert.Equal("gbk_demo.cs", grepResults[0].FilePath);
    }

    [Fact]
    public async Task ReadFullFileSafeAsync_FallsBackToWindows1252ForWesternLegacyFiles()
    {
        // Use bytes that are invalid UTF-8 and invalid GB18030 (e.g. single 0xE9 before space / EOL, 0x80 Euro sign)
        const string expected = "Price: 50€ - caf\u00E9";
        var win1252 = Encoding.GetEncoding(1252);
        var bytes = win1252.GetBytes(expected);

        var filePath = Path.Combine(_tempDir, "legacy_win1252.txt");
        await File.WriteAllBytesAsync(filePath, bytes);

        var result = await _gitTool.ReadFullFileSafeAsync("legacy_win1252.txt");

        Assert.Equal("windows-1252", result.Encoding);
        Assert.Equal(expected, result.Content);
        Assert.Equal(1, result.LineCount);
    }

    [Fact]
    public void DecodeBytesWithFallback_FallsBackToWindows1252OrLatin1AndNeverThrowsOnArbitraryNonBinaryBytes()
    {
        // Bytes invalid in UTF-8 and GB18030 -> falls back safely to Windows-1252 / Latin-1 without throwing
        var bytes = new byte[] { 0x41, 0x81, 0x20, 0x8D, 0x20, 0x42 };

        var (content, encodingName) = GitTool.DecodeBytesWithFallback(bytes);

        Assert.True(encodingName is "windows-1252" or "iso-8859-1", $"Unexpected encoding: {encodingName}");
        Assert.Equal(6, content.Length);
        Assert.StartsWith("A", content);
        Assert.EndsWith("B", content);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("src/../../outside.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\System32\\drivers\\etc\\hosts")]
    [InlineData("   ")]
    public async Task ReadFullFileSafeAsync_RejectsPathTraversalAndInvalidPaths(string badPath)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _gitTool.ReadFullFileSafeAsync(badPath));
    }

    [Fact]
    public async Task ReadFullFileSafeAsync_BlocksBinaryExtensionAndNullByteFiles()
    {
        var pngPath = Path.Combine(_tempDir, "logo.png");
        await File.WriteAllBytesAsync(pngPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        await Assert.ThrowsAsync<NotSupportedException>(() => _gitTool.ReadFullFileSafeAsync("logo.png"));

        var unknownBinPath = Path.Combine(_tempDir, "blob.custom");
        await File.WriteAllBytesAsync(unknownBinPath, new byte[] { 0x7F, 0x45, 0x4C, 0x46, 0x00, 0x01, 0x02 });
        await Assert.ThrowsAsync<NotSupportedException>(() => _gitTool.ReadFullFileSafeAsync("blob.custom"));
    }

    [Fact]
    public async Task ReadFullFileSafeAsync_ThrowsFileNotFoundForMissingFile()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => _gitTool.ReadFullFileSafeAsync("does/not/exist.cs"));
    }

    [Fact]
    public async Task ReadFullFileSafeAsync_BlocksSymlinkEscapingRepository()
    {
        var outsideFile = Path.Combine(Path.GetTempPath(), $"outside_secret_{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(outsideFile, "TOP SECRET");

        try
        {
            var symlinkPath = Path.Combine(_tempDir, "escape.txt");
            File.CreateSymbolicLink(symlinkPath, outsideFile);

            await Assert.ThrowsAsync<ArgumentException>(() => _gitTool.ReadFullFileSafeAsync("escape.txt"));
        }
        finally
        {
            if (File.Exists(outsideFile))
            {
                File.Delete(outsideFile);
            }
        }
    }
}
