using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace OpenDeepWiki.Services.Diagrams;

/// <summary>
/// Compiles D2 diagrams to self-contained SVGs via the d2 CLI with content-addressed disk caching.
/// </summary>
public partial class D2RenderService : ID2RenderService
{
    private const int LightThemeId = 0;
    private const int DarkThemeId = 200;
    private const int D2TimeoutSeconds = 15;
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(20);
    private static readonly HashSet<string> AllowedLayouts = new(StringComparer.OrdinalIgnoreCase)
    {
        "elk", "dagre", "tala"
    };

    private readonly ILogger<D2RenderService> _logger;
    private readonly string _cacheDirectory;
    private readonly string _sandboxWorkDir;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly Lazy<bool> _isAvailable;

    [GeneratedRegex(@"```d2\s*\r?\n([\s\S]*?)```", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex D2FenceRegex();

    [GeneratedRegex(@"icon\s*:\s*https?://", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ExternalIconRegex();

    [GeneratedRegex(@"(?:^|\n)\s*(?:\.\.\.@|[\w.-]+\s*:\s*@)\s*\S+", RegexOptions.Compiled)]
    private static partial Regex FileImportRegex();

    [GeneratedRegex(@"""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'", RegexOptions.Compiled)]
    private static partial Regex QuotedStringRegex();

    public D2RenderService(IConfiguration configuration, ILogger<D2RenderService> logger)
    {
        _logger = logger;
        var repoDir = configuration["REPOSITORIES_DIRECTORY"];
        var baseDir = !string.IsNullOrWhiteSpace(repoDir) ? repoDir : Path.GetTempPath();
        _cacheDirectory = Path.Combine(baseDir, "diagrams");
        _sandboxWorkDir = Path.Combine(Path.GetTempPath(), "opendeepwiki-d2-sandbox");
        _concurrencyGate = new SemaphoreSlim(Math.Max(2, Environment.ProcessorCount / 2));

        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            Directory.CreateDirectory(_sandboxWorkDir);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not initialize D2 cache directory at {CacheDir}, falling back to temp", _cacheDirectory);
            _cacheDirectory = Path.Combine(Path.GetTempPath(), "opendeepwiki-diagrams");
            Directory.CreateDirectory(_cacheDirectory);
            Directory.CreateDirectory(_sandboxWorkDir);
        }

        _isAvailable = new Lazy<bool>(ProbeD2Binary);
    }

    /// <inheritdoc />
    public bool IsAvailable => _isAvailable.Value;

    /// <inheritdoc />
    public IReadOnlyList<string> ExtractD2Blocks(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return [];
        }

        var matches = D2FenceRegex().Matches(markdown);
        var blocks = new List<string>(matches.Count);
        foreach (Match match in matches)
        {
            var code = match.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(code))
            {
                blocks.Add(code);
            }
        }

        return blocks;
    }

    /// <inheritdoc />
    public async Task<D2ValidationResult> ValidateAndPreRenderMarkdownAsync(
        string markdown,
        CancellationToken cancellationToken = default)
    {
        var blocks = ExtractD2Blocks(markdown);
        if (blocks.Count == 0)
        {
            return new D2ValidationResult(true, 0, [], IsAvailable);
        }

        if (!IsAvailable)
        {
            return new D2ValidationResult(true, blocks.Count, [], BinaryAvailable: false);
        }

        var errors = new List<string>();
        for (var i = 0; i < blocks.Count; i++)
        {
            var lightResult = await RenderSvgAsync(blocks[i], darkMode: false, cancellationToken: cancellationToken);
            if (!lightResult.Success)
            {
                errors.Add($"Diagram #{i + 1}: {lightResult.ErrorMessage}");
                continue;
            }

            // Pre-warm dark theme cache as well; ignore if light succeeded (same syntax).
            _ = await RenderSvgAsync(blocks[i], darkMode: true, cancellationToken: cancellationToken);
        }

        return new D2ValidationResult(errors.Count == 0, blocks.Count, errors, BinaryAvailable: true);
    }

    /// <inheritdoc />
    public async Task<D2RenderResult> RenderSvgAsync(
        string d2Source,
        bool darkMode = false,
        string layout = "elk",
        bool sketch = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(d2Source))
        {
            return new D2RenderResult(false, null, null, "D2 source cannot be empty.");
        }

        var normalizedLayout = AllowedLayouts.Contains(layout) ? layout.ToLowerInvariant() : "elk";
        var themeId = darkMode ? DarkThemeId : LightThemeId;
        var normalizedSource = d2Source.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

        if (!TryValidateSecurity(normalizedSource, out var securityError))
        {
            return new D2RenderResult(false, null, null, securityError);
        }

        var hash = ComputeHash($"{normalizedLayout}|{themeId}|{(sketch ? 1 : 0)}|{normalizedSource}");
        var cachePath = Path.Combine(_cacheDirectory, $"{hash}.svg");

        if (File.Exists(cachePath))
        {
            try
            {
                var cachedSvg = await File.ReadAllTextAsync(cachePath, cancellationToken);
                if (!string.IsNullOrWhiteSpace(cachedSvg))
                {
                    return new D2RenderResult(true, cachedSvg, hash, null, FromCache: true);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed reading cached D2 SVG {CachePath}, re-rendering", cachePath);
            }
        }

        if (!IsAvailable)
        {
            return new D2RenderResult(false, null, hash, "D2 CLI binary is not installed in this environment.");
        }

        await _concurrencyGate.WaitAsync(cancellationToken);
        try
        {
            // Double-check cache after acquiring gate
            if (File.Exists(cachePath))
            {
                var cachedSvg = await File.ReadAllTextAsync(cachePath, cancellationToken);
                if (!string.IsNullOrWhiteSpace(cachedSvg))
                {
                    return new D2RenderResult(true, cachedSvg, hash, null, FromCache: true);
                }
            }

            var (exitCode, stdout, stderr) = await InvokeD2Async(
                normalizedSource,
                normalizedLayout,
                themeId,
                sketch,
                cancellationToken);

            if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                var error = string.IsNullOrWhiteSpace(stderr)
                    ? $"D2 exited with code {exitCode}."
                    : stderr.Trim();
                return new D2RenderResult(false, null, hash, error);
            }

            var svg = stdout.Trim();
            try
            {
                await File.WriteAllTextAsync(cachePath, svg, Encoding.UTF8, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to write D2 SVG cache file {CachePath}", cachePath);
            }

            return new D2RenderResult(true, svg, hash, null);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    public static bool TryValidateSecurity(string d2Source, out string? error)
    {
        // Strip quoted strings so literals like "user@example.com" or "https://..." are allowed as text labels.
        var unquoted = QuotedStringRegex().Replace(d2Source, "\"\"");

        if (FileImportRegex().IsMatch(unquoted))
        {
            error = "D2 file imports (@file) are not permitted for security reasons.";
            return false;
        }

        if (ExternalIconRegex().IsMatch(d2Source))
        {
            error = "External icon URLs (icon: http/https) are not permitted; use built-in D2 shapes instead.";
            return false;
        }

        error = null;
        return true;
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> InvokeD2Async(
        string d2Source,
        string layout,
        int themeId,
        bool sketch,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "d2",
            WorkingDirectory = _sandboxWorkDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("--layout");
        psi.ArgumentList.Add(layout);
        psi.ArgumentList.Add("--theme");
        psi.ArgumentList.Add(themeId.ToString());
        psi.ArgumentList.Add("--pad");
        psi.ArgumentList.Add("24");
        psi.ArgumentList.Add("--bundle=true");
        psi.ArgumentList.Add("--timeout");
        psi.ArgumentList.Add(D2TimeoutSeconds.ToString());
        if (sketch)
        {
            psi.ArgumentList.Add("--sketch");
        }
        psi.ArgumentList.Add("-");
        psi.ArgumentList.Add("-");

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            return (-1, string.Empty, $"Failed to start d2 process: {ex.Message}");
        }

        await process.StandardInput.WriteAsync(d2Source);
        await process.StandardInput.FlushAsync(cancellationToken);
        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ProcessTimeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best effort cleanup
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return (-1, string.Empty, "D2 rendering timed out.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return (process.ExitCode, stdout, stderr);
    }

    private bool ProbeD2Binary()
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "d2",
                    Arguments = "--version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            process.Start();
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
