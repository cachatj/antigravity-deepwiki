using System.Diagnostics;
using System.Text;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenDeepWiki.Agents.Tools;
using OpenDeepWiki.Entities;
using GitRepository = LibGit2Sharp.Repository;

namespace OpenDeepWiki.Services.Repositories;

/// <summary>
/// Configuration options for the repository analyzer.
/// </summary>
public class RepositoryAnalyzerOptions
{
    /// <summary>
    /// The base directory for storing repository clones.
    /// Default: /data on Linux, C:\data on Windows.
    /// </summary>
    public string RepositoriesDirectory { get; set; } = 
        OperatingSystem.IsWindows() ? @"C:\data" : "/data";

    /// <summary>
    /// Whether to clean up the working directory after processing.
    /// </summary>
    public bool CleanupAfterProcessing { get; set; } = false;

    /// <summary>
    /// Maximum retry attempts for clone/pull operations.
    /// </summary>
    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>
    /// Delay between retry attempts in milliseconds.
    /// </summary>
    public int RetryDelayMs { get; set; } = 1000;
}

/// <summary>
/// Implementation of IRepositoryAnalyzer using LibGit2Sharp.
/// Handles cloning, updating, and analyzing Git repositories.
/// </summary>
public class RepositoryAnalyzer : IRepositoryAnalyzer
{
    private readonly RepositoryAnalyzerOptions _options;
    private readonly ILogger<RepositoryAnalyzer> _logger;

    public RepositoryAnalyzer(
        IOptions<RepositoryAnalyzerOptions> options,
        ILogger<RepositoryAnalyzer> logger)
    {
        _options = options.Value;
        _logger = logger;

        _logger.LogDebug(
            "RepositoryAnalyzer initialized. RepositoriesDirectory: {RepoDir}, CleanupAfterProcessing: {Cleanup}, MaxRetryAttempts: {MaxRetry}",
            _options.RepositoriesDirectory, _options.CleanupAfterProcessing, _options.MaxRetryAttempts);
    }

    /// <inheritdoc />
    public async Task<RepositoryWorkspace> PrepareWorkspaceAsync(
        Entities.Repository repository,
        string branchName,
        string? previousCommitId = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var workspace = new RepositoryWorkspace
        {
            Organization = repository.OrgName,
            RepositoryName = repository.RepoName,
            BranchName = branchName,
            GitUrl = repository.GitUrl,
            PreviousCommitId = previousCommitId,
            WorkingDirectory = GetWorkingDirectory(repository.OrgName, repository.RepoName)
        };

        _logger.LogInformation(
            "Preparing workspace. Repository: {Org}/{Repo}, Branch: {Branch}, WorkingDirectory: {Path}, PreviousCommit: {PreviousCommit}",
            workspace.Organization, workspace.RepositoryName, branchName, 
            workspace.WorkingDirectory, previousCommitId ?? "none");

        // Check if the GitUrl is a local directory path (e.g., Docker volume mount)
        if (IsLocalDirectory(workspace.GitUrl))
        {
            _logger.LogInformation(
                "Local directory detected at {GitUrl}, using directly without clone/pull",
                workspace.GitUrl);

            // Point the workspace directly at the local directory
            workspace.WorkingDirectory = workspace.GitUrl;

            // Get commit ID: use git HEAD if it's a git repo, otherwise generate a synthetic one
            if (Directory.Exists(Path.Combine(workspace.WorkingDirectory, ".git")))
            {
                workspace.CommitId = GetHeadCommitId(workspace.WorkingDirectory);
                _logger.LogInformation(
                    "Local git repository detected. CommitId: {CommitId}", workspace.CommitId);
            }
            else
            {
                // Generate a stable synthetic commit ID based on path + last modified time
                var lastModified = Directory.GetLastWriteTimeUtc(workspace.WorkingDirectory);
                workspace.CommitId = Convert.ToHexString(
                    System.Security.Cryptography.SHA1.HashData(
                        System.Text.Encoding.UTF8.GetBytes($"{workspace.GitUrl}:{lastModified:O}")
                    )).ToLowerInvariant()[..40];
                _logger.LogInformation(
                    "Plain directory (no .git), using synthetic CommitId: {CommitId}", workspace.CommitId);
            }

            stopwatch.Stop();
            _logger.LogInformation(
                "Workspace prepared from local directory. Repository: {Org}/{Repo}, Path: {Path}, CommitId: {CommitId}, Duration: {Duration}ms",
                workspace.Organization, workspace.RepositoryName,
                workspace.WorkingDirectory, workspace.CommitId, stopwatch.ElapsedMilliseconds);

            return workspace;
        }

        // Ensure the parent directory exists
        var parentDir = Path.GetDirectoryName(workspace.WorkingDirectory);
        if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
        {
            _logger.LogDebug("Creating parent directory: {ParentDir}", parentDir);
            Directory.CreateDirectory(parentDir);
        }

        // Build credentials if provided
        var credentials = BuildCredentials(repository);
        var hasCredentials = credentials != null;
        _logger.LogDebug("Credentials configured: {HasCredentials}", hasCredentials);

        // Clone or pull the repository
        var repoExists = Directory.Exists(workspace.WorkingDirectory) && 
                         Directory.Exists(Path.Combine(workspace.WorkingDirectory, ".git"));

        if (repoExists)
        {
            _logger.LogDebug("Repository exists locally, pulling latest changes");
            await PullRepositoryAsync(workspace, credentials, cancellationToken);
        }
        else
        {
            _logger.LogDebug("Repository does not exist locally, cloning");
            await CloneRepositoryAsync(workspace, credentials, cancellationToken);
        }

        // Get the current HEAD commit ID
        workspace.CommitId = GetHeadCommitId(workspace.WorkingDirectory);

        stopwatch.Stop();
        _logger.LogInformation(
            "Workspace prepared successfully. Repository: {Org}/{Repo}, CurrentCommit: {CommitId}, PreviousCommit: {PreviousCommitId}, IsIncremental: {IsIncremental}, Duration: {Duration}ms",
            workspace.Organization, workspace.RepositoryName,
            workspace.CommitId, workspace.PreviousCommitId ?? "none",
            workspace.IsIncremental, stopwatch.ElapsedMilliseconds);

        return workspace;
    }


    /// <inheritdoc />
    public Task CleanupWorkspaceAsync(RepositoryWorkspace workspace, CancellationToken cancellationToken = default)
    {
        if (!_options.CleanupAfterProcessing)
        {
            _logger.LogDebug(
                "Cleanup disabled, keeping workspace. Path: {Path}, Repository: {Org}/{Repo}",
                workspace.WorkingDirectory, workspace.Organization, workspace.RepositoryName);
            return Task.CompletedTask;
        }

        if (Directory.Exists(workspace.WorkingDirectory))
        {
            _logger.LogInformation(
                "Cleaning up workspace. Path: {Path}, Repository: {Org}/{Repo}",
                workspace.WorkingDirectory, workspace.Organization, workspace.RepositoryName);
            
            var stopwatch = Stopwatch.StartNew();
            try
            {
                // Force delete all files including read-only ones (common in .git folder)
                DeleteDirectoryRecursive(workspace.WorkingDirectory);
                stopwatch.Stop();
                _logger.LogInformation(
                    "Workspace cleanup completed. Path: {Path}, Duration: {Duration}ms",
                    workspace.WorkingDirectory, stopwatch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _logger.LogWarning(ex, 
                    "Failed to cleanup workspace. Path: {Path}, Duration: {Duration}ms",
                    workspace.WorkingDirectory, stopwatch.ElapsedMilliseconds);
            }
        }
        else
        {
            _logger.LogDebug("Workspace directory does not exist, nothing to cleanup. Path: {Path}", 
                workspace.WorkingDirectory);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<string[]> GetChangedFilesAsync(
        RepositoryWorkspace workspace,
        string? fromCommitId,
        string toCommitId,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        if (string.IsNullOrEmpty(fromCommitId))
        {
            _logger.LogInformation(
                "No previous commit specified, returning all tracked files. Repository: {Org}/{Repo}",
                workspace.Organization, workspace.RepositoryName);
            var allFiles = GetAllTrackedFiles(workspace.WorkingDirectory);
            stopwatch.Stop();
            _logger.LogInformation(
                "Retrieved all tracked files. Count: {Count}, Duration: {Duration}ms",
                allFiles.Length, stopwatch.ElapsedMilliseconds);
            return Task.FromResult(allFiles);
        }

        _logger.LogInformation(
            "Getting changed files. Repository: {Org}/{Repo}, FromCommit: {FromCommit}, ToCommit: {ToCommit}",
            workspace.Organization, workspace.RepositoryName, fromCommitId, toCommitId);

        var changedFiles = GetChangedFilesBetweenCommits(
            workspace.WorkingDirectory, 
            fromCommitId, 
            toCommitId);

        stopwatch.Stop();
        _logger.LogInformation(
            "Changed files retrieved. Count: {Count}, Duration: {Duration}ms",
            changedFiles.Length, stopwatch.ElapsedMilliseconds);

        if (changedFiles.Length > 0 && changedFiles.Length <= 20)
        {
            _logger.LogDebug("Changed files: {Files}", string.Join(", ", changedFiles));
        }

        return Task.FromResult(changedFiles);
    }

    /// <summary>
    /// Gets the working directory path for a repository.
    /// Format: {RepositoriesDirectory}/{organization}/{name}/tree/
    /// </summary>
    private string GetWorkingDirectory(string organization, string repositoryName)
    {
        // Sanitize organization and repository names to prevent path traversal
        var safeOrg = SanitizePathComponent(organization);
        var safeRepo = SanitizePathComponent(repositoryName);

        return Path.Combine(_options.RepositoriesDirectory, safeOrg, safeRepo, "tree");
    }

    /// <summary>
    /// Sanitizes a path component to prevent directory traversal attacks.
    /// </summary>
    private static string SanitizePathComponent(string component)
    {
        if (string.IsNullOrWhiteSpace(component))
        {
            throw new ArgumentException("Path component cannot be empty.", nameof(component));
        }

        // Remove any path separators and dangerous characters
        var sanitized = component
            .Replace('/', '_')
            .Replace('\\', '_')
            .Replace("..", "_")
            .Trim();

        if (string.IsNullOrWhiteSpace(sanitized))
        {
            throw new ArgumentException("Path component is invalid after sanitization.", nameof(component));
        }

        return sanitized;
    }

    /// <summary>
    /// Builds LibGit2Sharp credentials from repository authentication info.
    /// </summary>
    private static Credentials? BuildCredentials(Entities.Repository repository)
    {
        if (string.IsNullOrWhiteSpace(repository.AuthAccount) && 
            string.IsNullOrWhiteSpace(repository.AuthPassword))
        {
            return null;
        }

        return new UsernamePasswordCredentials
        {
            Username = repository.AuthAccount ?? string.Empty,
            Password = repository.AuthPassword ?? string.Empty
        };
    }

    /// <summary>
    /// Determines if a GitUrl refers to an existing local directory rather than a remote URL.
    /// Supports absolute paths (e.g., /cah-sow) and file:// protocol URIs.
    /// </summary>
    private static bool IsLocalDirectory(string gitUrl)
    {
        if (string.IsNullOrWhiteSpace(gitUrl))
            return false;

        // Strip file:// protocol if present
        var path = gitUrl;
        if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            path = path["file://".Length..];
        }

        // Check if it's an absolute path that exists as a directory
        return Path.IsPathRooted(path) && Directory.Exists(path);
    }

    /// <summary>
    /// Clones a repository to the working directory using the git CLI as a blobless partial clone
    /// (--filter=blob:none --single-branch) with standard TLS certificate verification.
    /// </summary>
    private async Task CloneRepositoryAsync(
        RepositoryWorkspace workspace,
        Credentials? credentials,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "Starting blobless repository clone. GitUrl: {Url}, Branch: {Branch}, TargetPath: {Path}",
            workspace.GitUrl, workspace.BranchName, workspace.WorkingDirectory);

        var retryCount = 0;
        Exception? lastException = null;
        var useBloblessFilter = true;

        while (retryCount < _options.MaxRetryAttempts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Clean up any existing partial clone before each attempt
            if (Directory.Exists(workspace.WorkingDirectory))
            {
                _logger.LogDebug("Removing existing partial clone at {Path}", workspace.WorkingDirectory);
                DeleteDirectoryRecursive(workspace.WorkingDirectory);
            }

            try
            {
                _logger.LogDebug(
                    "Clone attempt {Attempt}/{MaxAttempts} (blobless={Blobless}). GitUrl: {Url}",
                    retryCount + 1, _options.MaxRetryAttempts, useBloblessFilter, workspace.GitUrl);

                var args = new List<string> { "clone" };
                if (useBloblessFilter)
                {
                    args.Add("--filter=blob:none");
                }
                args.Add("--single-branch");
                if (!string.IsNullOrWhiteSpace(workspace.BranchName))
                {
                    args.Add("--branch");
                    args.Add(workspace.BranchName);
                }
                args.Add("--");
                args.Add(workspace.GitUrl);
                args.Add(workspace.WorkingDirectory);

                await RunGitCliAsync(workingDirectory: null, args, credentials, cancellationToken);
                GitTool.InvalidateWorkspaceIndex(workspace.WorkingDirectory);

                stopwatch.Stop();
                _logger.LogInformation(
                    "Repository cloned successfully. GitUrl: {Url}, Branch: {Branch}, TargetPath: {Path}, Blobless: {Blobless}, Duration: {Duration}ms",
                    workspace.GitUrl, workspace.BranchName, workspace.WorkingDirectory, useBloblessFilter, stopwatch.ElapsedMilliseconds);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fall back to standard single-branch clone if the remote server rejects partial clone filters
                if (useBloblessFilter &&
                    (ex.Message.Contains("filter", StringComparison.OrdinalIgnoreCase) ||
                     ex.Message.Contains("partial clone", StringComparison.OrdinalIgnoreCase)))
                {
                    _logger.LogWarning(
                        "Remote rejected blobless partial clone; falling back to --single-branch clone. GitUrl: {Url}",
                        workspace.GitUrl);
                    useBloblessFilter = false;
                    continue;
                }

                lastException = ex;
                retryCount++;

                _logger.LogWarning(
                    ex,
                    "Clone attempt {Attempt}/{MaxAttempts} failed. GitUrl: {Url}, ErrorMessage: {ErrorMessage}",
                    retryCount, _options.MaxRetryAttempts, workspace.GitUrl, ex.Message);

                if (retryCount < _options.MaxRetryAttempts)
                {
                    _logger.LogInformation(
                        "Retrying clone in {Delay}ms. GitUrl: {Url}",
                        _options.RetryDelayMs, workspace.GitUrl);

                    await Task.Delay(_options.RetryDelayMs, cancellationToken);
                }
            }
        }

        stopwatch.Stop();
        _logger.LogError(
            lastException,
            "Repository clone failed after all retry attempts. GitUrl: {Url}, Attempts: {Attempts}, Duration: {Duration}ms",
            workspace.GitUrl, _options.MaxRetryAttempts, stopwatch.ElapsedMilliseconds);

        throw new InvalidOperationException(
            $"Failed to clone repository after {_options.MaxRetryAttempts} attempts: {workspace.GitUrl}",
            lastException);
    }

    /// <summary>
    /// Updates an existing working directory using git fetch + checkout + reset --hard
    /// (avoids merge conflicts and handles force-pushed branches cleanly).
    /// </summary>
    private async Task PullRepositoryAsync(
        RepositoryWorkspace workspace,
        Credentials? credentials,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "Starting repository fetch + reset. Path: {Path}, Branch: {Branch}",
            workspace.WorkingDirectory, workspace.BranchName);

        var retryCount = 0;
        Exception? lastException = null;

        while (retryCount < _options.MaxRetryAttempts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                _logger.LogDebug(
                    "Fetch attempt {Attempt}/{MaxAttempts}. Path: {Path}",
                    retryCount + 1, _options.MaxRetryAttempts, workspace.WorkingDirectory);

                var fetchArgs = new List<string> { "fetch", "origin", workspace.BranchName, "--prune" };
                await RunGitCliAsync(workspace.WorkingDirectory, fetchArgs, credentials, cancellationToken);

                var remoteRef = $"origin/{workspace.BranchName}";
                await RunGitCliAsync(
                    workspace.WorkingDirectory,
                    ["checkout", "-B", workspace.BranchName, remoteRef],
                    credentials: null,
                    cancellationToken);

                await RunGitCliAsync(
                    workspace.WorkingDirectory,
                    ["reset", "--hard", remoteRef],
                    credentials: null,
                    cancellationToken);

                GitTool.InvalidateWorkspaceIndex(workspace.WorkingDirectory);

                stopwatch.Stop();
                _logger.LogInformation(
                    "Repository updated via fetch + reset successfully. Path: {Path}, Branch: {Branch}, Duration: {Duration}ms",
                    workspace.WorkingDirectory, workspace.BranchName, stopwatch.ElapsedMilliseconds);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastException = ex;
                retryCount++;

                _logger.LogWarning(
                    ex,
                    "Fetch/reset attempt {Attempt}/{MaxAttempts} failed. Path: {Path}, ErrorMessage: {ErrorMessage}",
                    retryCount, _options.MaxRetryAttempts, workspace.WorkingDirectory, ex.Message);

                if (retryCount < _options.MaxRetryAttempts)
                {
                    _logger.LogInformation(
                        "Retrying fetch/reset in {Delay}ms. Path: {Path}",
                        _options.RetryDelayMs, workspace.WorkingDirectory);

                    await Task.Delay(_options.RetryDelayMs, cancellationToken);
                }
            }
        }

        stopwatch.Stop();
        _logger.LogError(
            lastException,
            "Repository fetch/reset failed after all retry attempts. Path: {Path}, Attempts: {Attempts}, Duration: {Duration}ms",
            workspace.WorkingDirectory, _options.MaxRetryAttempts, stopwatch.ElapsedMilliseconds);

        throw new InvalidOperationException(
            $"Failed to update repository after {_options.MaxRetryAttempts} attempts",
            lastException);
    }

    /// <summary>
    /// Executes a git CLI command with optional HTTP Basic credentials passed via -c http.extraHeader
    /// (never written to .git/config or logs) and standard TLS verification enabled.
    /// </summary>
    private static async Task RunGitCliAsync(
        string? workingDirectory,
        IEnumerable<string> arguments,
        Credentials? credentials,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";

        if (credentials is UsernamePasswordCredentials upc &&
            (!string.IsNullOrEmpty(upc.Username) || !string.IsNullOrEmpty(upc.Password)))
        {
            var tokenBytes = Encoding.UTF8.GetBytes($"{upc.Username}:{upc.Password}");
            var basicHeader = $"Authorization: Basic {Convert.ToBase64String(tokenBytes)}";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"http.extraHeader={basicHeader}");
        }

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start 'git' CLI process.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException(
                $"git exited with code {process.ExitCode}: {detail.Trim()}");
        }
    }


    /// <summary>
    /// Gets the HEAD commit ID of a repository.
    /// </summary>
    private string GetHeadCommitId(string workingDirectory)
    {
        using var repo = new GitRepository(workingDirectory);
        return repo.Head.Tip.Sha;
    }

    /// <summary>
    /// Gets all tracked files in the repository.
    /// </summary>
    private string[] GetAllTrackedFiles(string workingDirectory)
    {
        using var repo = new GitRepository(workingDirectory);
        
        var files = new List<string>();
        var tree = repo.Head.Tip.Tree;

        CollectFilesFromTree(tree, string.Empty, files);

        return files.ToArray();
    }

    /// <summary>
    /// Recursively collects file paths from a Git tree.
    /// </summary>
    private static void CollectFilesFromTree(Tree tree, string basePath, List<string> files)
    {
        foreach (var entry in tree)
        {
            var path = string.IsNullOrEmpty(basePath) 
                ? entry.Name 
                : $"{basePath}/{entry.Name}";

            if (entry.TargetType == TreeEntryTargetType.Blob)
            {
                files.Add(path);
            }
            else if (entry.TargetType == TreeEntryTargetType.Tree)
            {
                CollectFilesFromTree((Tree)entry.Target, path, files);
            }
        }
    }

    /// <summary>
    /// Gets files changed between two commits.
    /// </summary>
    private string[] GetChangedFilesBetweenCommits(
        string workingDirectory,
        string fromCommitId,
        string toCommitId)
    {
        using var repo = new GitRepository(workingDirectory);

        var fromCommit = repo.Lookup<Commit>(fromCommitId);
        var toCommit = repo.Lookup<Commit>(toCommitId);

        if (fromCommit == null)
        {
            _logger.LogWarning("From commit {CommitId} not found, returning all files", fromCommitId);
            return GetAllTrackedFiles(workingDirectory);
        }

        if (toCommit == null)
        {
            throw new InvalidOperationException($"To commit {toCommitId} not found");
        }

        var changes = repo.Diff.Compare<TreeChanges>(fromCommit.Tree, toCommit.Tree);

        var changedFiles = new List<string>();

        foreach (var change in changes)
        {
            // Include added, modified, and renamed files
            switch (change.Status)
            {
                case ChangeKind.Added:
                case ChangeKind.Modified:
                case ChangeKind.Renamed:
                case ChangeKind.Copied:
                    changedFiles.Add(change.Path);
                    break;
                case ChangeKind.Deleted:
                    // We might want to track deleted files separately
                    // For now, we don't include them in the changed files list
                    break;
            }
        }

        return changedFiles.ToArray();
    }

    /// <inheritdoc />
    public async Task<string?> DetectPrimaryLanguageAsync(
        RepositoryWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "Detecting primary language. Repository: {Org}/{Repo}, Path: {Path}",
            workspace.Organization, workspace.RepositoryName, workspace.WorkingDirectory);

        var languageStats = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var gitTool = new OpenDeepWiki.Agents.Tools.GitTool(workspace.WorkingDirectory);
            // Get all tracked/unignored files. Use int.MaxValue to get all of them.
            var files = await gitTool.ListFilesAsync(null, int.MaxValue, cancellationToken);

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var extension = Path.GetExtension(file).ToLowerInvariant();
                var language = GetLanguageFromExtension(extension);

                if (language != null)
                {
                    var fileInfo = new FileInfo(Path.Combine(workspace.WorkingDirectory, file));
                    if (languageStats.ContainsKey(language))
                        languageStats[language] += fileInfo.Length;
                    else
                        languageStats[language] = fileInfo.Length;
                }
            }

            string? primaryLanguage = null;
            if (languageStats.Count > 0)
            {
                primaryLanguage = languageStats.OrderByDescending(kv => kv.Value).First().Key;
            }

            stopwatch.Stop();
            _logger.LogInformation(
                "Primary language detected. Repository: {Org}/{Repo}, Language: {Language}, Duration: {Duration}ms",
                workspace.Organization, workspace.RepositoryName, primaryLanguage ?? "unknown", stopwatch.ElapsedMilliseconds);

            if (languageStats.Count > 0)
            {
                var topLanguages = languageStats.OrderByDescending(kv => kv.Value).Take(5)
                    .Select(kv => $"{kv.Key}:{kv.Value / 1024}KB");
                _logger.LogDebug("Language statistics: {Stats}", string.Join(", ", topLanguages));
            }

            return primaryLanguage;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogWarning(ex,
                "Failed to detect primary language. Repository: {Org}/{Repo}, Duration: {Duration}ms",
                workspace.Organization, workspace.RepositoryName, stopwatch.ElapsedMilliseconds);
            return null;
        }
    }

    /// <summary>
    /// Determines if a path should be skipped during language detection.
    /// </summary>
    private static bool ShouldSkipPath(string relativePath)
    {
        var skipPatterns = new[]
        {
            ".git", "node_modules", "vendor", "bin", "obj", "dist", "build",
            ".vs", ".idea", ".vscode", "__pycache__", ".next", "packages"
        };

        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(part => skipPatterns.Contains(part, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Maps file extensions to programming language names.
    /// </summary>
    private static string? GetLanguageFromExtension(string extension)
    {
        return extension switch
        {
            ".cs" => "C#",
            ".java" => "Java",
            ".py" => "Python",
            ".js" => "JavaScript",
            ".ts" => "TypeScript",
            ".tsx" => "TypeScript",
            ".jsx" => "JavaScript",
            ".go" => "Go",
            ".rs" => "Rust",
            ".rb" => "Ruby",
            ".php" => "PHP",
            ".swift" => "Swift",
            ".kt" => "Kotlin",
            ".kts" => "Kotlin",
            ".scala" => "Scala",
            ".c" => "C",
            ".h" => "C",
            ".cpp" => "C++",
            ".cc" => "C++",
            ".cxx" => "C++",
            ".hpp" => "C++",
            ".m" => "Objective-C",
            ".mm" => "Objective-C",
            ".lua" => "Lua",
            ".pl" => "Perl",
            ".pm" => "Perl",
            ".r" => "R",
            ".dart" => "Dart",
            ".ex" => "Elixir",
            ".exs" => "Elixir",
            ".erl" => "Erlang",
            ".hrl" => "Erlang",
            ".hs" => "Haskell",
            ".fs" => "F#",
            ".fsx" => "F#",
            ".clj" => "Clojure",
            ".cljs" => "Clojure",
            ".vue" => "Vue",
            ".svelte" => "Svelte",
            ".sh" => "Shell",
            ".bash" => "Shell",
            ".zsh" => "Shell",
            ".ps1" => "PowerShell",
            ".sql" => "SQL",
            ".groovy" => "Groovy",
            ".gradle" => "Groovy",
            ".zig" => "Zig",
            ".nim" => "Nim",
            ".v" => "V",
            ".jl" => "Julia",
            _ => null
        };
    }

    /// <summary>
    /// Recursively deletes a directory, handling read-only files.
    /// </summary>
    private static void DeleteDirectoryRecursive(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        // Remove read-only attributes from all files
        foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }

        // Delete the directory
        Directory.Delete(path, true);
    }
}
