using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services.Composer;

/// <summary>工作区文件/目录轻量索引条目（纯数据，无 UI 依赖）。</summary>
public sealed record WorkspaceMentionEntry(
    string RelativePath,
    string FullPath,
    bool IsDirectory,
    long SizeBytes);

/// <summary>只读 Git 变更快照结果。</summary>
public sealed record WorkspaceGitDiffSnapshot(
    bool IsGitRepository,
    bool HasChanges,
    string BranchName,
    string StatusSummary,
    string DiffContent,
    bool WasTruncated,
    string? ErrorMessage = null);

/// <summary>
/// 服务层工作区文件/目录索引与只读 Git Diff 快照器。
/// 独立于 <c>WorkspaceWorkbenchViewModel</c>（严守服务层零 ViewModel 引用约束），
/// 复用相同的常见构建产物忽略目录，并监听 <see cref="IWorkspaceWatcherService"/> 失效缓存。
/// </summary>
public sealed class WorkspaceMentionIndexService : IDisposable
{
    public const int MaxIndexedEntries = 8_000;
    public const int MaxGitDiffChars = 24_000;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan GitCommandTimeout = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", ".vscode",
        "publish", "artifacts", "Output", "dist", "build", "__pycache__", ".venv"
    };

    private readonly IWorkspaceWatcherService? _watcher;
    private readonly ILogger _logger;
    private readonly object _cacheLock = new();
    private string? _cachedRoot;
    private DateTimeOffset _cachedAtUtc;
    private IReadOnlyList<WorkspaceMentionEntry> _cachedEntries = Array.Empty<WorkspaceMentionEntry>();
    private bool _disposed;

    public WorkspaceMentionIndexService(ILogger logger, IWorkspaceWatcherService? watcher = null)
    {
        _logger = logger.ForContext<WorkspaceMentionIndexService>();
        _watcher = watcher;
        if (_watcher is not null)
        {
            _watcher.Changed += OnWorkspaceChanged;
        }
    }

    public Task<IReadOnlyList<WorkspaceMentionEntry>> GetEntriesAsync(string? workspaceDirectory, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workspaceDirectory) || !Directory.Exists(workspaceDirectory))
        {
            return Task.FromResult<IReadOnlyList<WorkspaceMentionEntry>>(Array.Empty<WorkspaceMentionEntry>());
        }

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceDirectory));
        lock (_cacheLock)
        {
            if (string.Equals(_cachedRoot, normalizedRoot, StringComparison.OrdinalIgnoreCase)
                && DateTimeOffset.UtcNow - _cachedAtUtc < CacheTtl)
            {
                return Task.FromResult(_cachedEntries);
            }
        }

        return Task.Run<IReadOnlyList<WorkspaceMentionEntry>>(() =>
        {
            var entries = ScanWorkspace(normalizedRoot, cancellationToken);
            lock (_cacheLock)
            {
                _cachedRoot = normalizedRoot;
                _cachedAtUtc = DateTimeOffset.UtcNow;
                _cachedEntries = entries;
            }
            return entries;
        }, cancellationToken);
    }

    /// <summary>
    /// 聚合多个活跃作用域目录（工作区 + 漫游会话动态挂载目录）的联合文件索引。
    /// 单目录保持无前缀相对路径；多目录时用目录名作为前缀（如 <c>RepoA/src/App.cs</c>）避免重名歧义。
    /// </summary>
    public async Task<IReadOnlyList<WorkspaceMentionEntry>> GetEntriesForScopesAsync(
        IReadOnlyList<string> scopeDirectories,
        CancellationToken cancellationToken)
    {
        var validDirs = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var raw in scopeDirectories)
        {
            if (string.IsNullOrWhiteSpace(raw) || !Directory.Exists(raw)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            if (seen.Add(full)) validDirs.Add(full);
        }

        if (validDirs.Count == 0) return Array.Empty<WorkspaceMentionEntry>();
        if (validDirs.Count == 1) return await GetEntriesAsync(validDirs[0], cancellationToken).ConfigureAwait(false);

        return await Task.Run<IReadOnlyList<WorkspaceMentionEntry>>(() =>
        {
            var combined = new List<WorkspaceMentionEntry>(512);
            var perRootCap = Math.Max(400, MaxIndexedEntries / validDirs.Count);
            foreach (var root in validDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rootLabel = Path.GetFileName(root);
                if (string.IsNullOrWhiteSpace(rootLabel)) rootLabel = root;
                var scanned = ScanWorkspace(root, cancellationToken, perRootCap);
                foreach (var entry in scanned)
                {
                    combined.Add(entry with { RelativePath = $"{rootLabel}/{entry.RelativePath}" });
                }
            }
            return combined;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 无工作区/无挂载时的本地绝对路径（如 <c>@/home/...</c>、<c>@~/...</c>）即时单层浏览，
    /// 严守 <see cref="SensitiveLocations"/> 黑名单与 60 条上限。
    /// </summary>
    public Task<IReadOnlyList<WorkspaceMentionEntry>> BrowseLocalPathAsync(
        string rawPathQuery,
        SensitiveLocations? sensitiveLocations,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawPathQuery))
            return Task.FromResult<IReadOnlyList<WorkspaceMentionEntry>>(Array.Empty<WorkspaceMentionEntry>());

        return Task.Run<IReadOnlyList<WorkspaceMentionEntry>>(() =>
        {
            var expanded = rawPathQuery.Trim();
            if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded == "~")
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(home)) return Array.Empty<WorkspaceMentionEntry>();
                expanded = expanded.Length <= 2
                    ? home + Path.DirectorySeparatorChar
                    : Path.Combine(home, expanded[2..]);
            }

            if (!Path.IsPathRooted(expanded))
                return Array.Empty<WorkspaceMentionEntry>();

            string parentDir;
            string prefix;
            if (expanded.EndsWith('/') || expanded.EndsWith('\\'))
            {
                parentDir = expanded;
                prefix = string.Empty;
            }
            else if (Directory.Exists(expanded))
            {
                parentDir = expanded;
                prefix = string.Empty;
            }
            else
            {
                parentDir = Path.GetDirectoryName(expanded) ?? string.Empty;
                prefix = Path.GetFileName(expanded) ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
                return Array.Empty<WorkspaceMentionEntry>();

            var results = new List<WorkspaceMentionEntry>(32);
            const int MaxBrowseEntries = 60;
            try
            {
                foreach (var entryPath in Directory.EnumerateFileSystemEntries(parentDir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (results.Count >= MaxBrowseEntries) break;
                    var name = Path.GetFileName(entryPath);
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!string.IsNullOrEmpty(prefix) && !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (IgnoredDirectoryNames.Contains(name)) continue;
                    if (sensitiveLocations != null && sensitiveLocations.Match(entryPath, null) is not null) continue;

                    var isDir = Directory.Exists(entryPath);
                    long size = 0;
                    if (!isDir)
                    {
                        try { size = new FileInfo(entryPath).Length; } catch { /* ignore */ }
                    }
                    results.Add(new WorkspaceMentionEntry(entryPath.Replace('\\', '/'), entryPath, isDir, size));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.Debug(ex, "Local path browse skipped unreadable directory: {Dir}", parentDir);
            }

            return results;
        }, cancellationToken);
    }

    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cachedRoot = null;
            _cachedAtUtc = DateTimeOffset.MinValue;
            _cachedEntries = Array.Empty<WorkspaceMentionEntry>();
        }
    }

    /// <summary>快速检查目录是否属于 Git 仓库（只读，不产生任何修改）。</summary>
    public async Task<bool> IsGitRepositoryAsync(string? workspaceDirectory, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workspaceDirectory) || !Directory.Exists(workspaceDirectory))
            return false;
        var probe = await RunGitReadOnlyAsync(workspaceDirectory, cancellationToken, "rev-parse", "--is-inside-work-tree").ConfigureAwait(false);
        return probe.ExitCode == 0 && string.Equals(probe.Output.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 读取当前工作区未提交的只读 Git 状态与差异（合并已暂存与未暂存，有界截断）。
    /// 全程使用 ArgumentList 直接调用 git 可执行文件，绝不经由 shell。
    /// </summary>
    public async Task<WorkspaceGitDiffSnapshot> GetBoundedGitDiffAsync(string? workspaceDirectory, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workspaceDirectory) || !Directory.Exists(workspaceDirectory))
        {
            return new WorkspaceGitDiffSnapshot(false, false, string.Empty, string.Empty, string.Empty, false, "当前会话未绑定有效工作区。");
        }

        var top = await RunGitReadOnlyAsync(workspaceDirectory, cancellationToken, "rev-parse", "--show-toplevel").ConfigureAwait(false);
        if (top.ExitCode != 0 || string.IsNullOrWhiteSpace(top.Output))
        {
            return new WorkspaceGitDiffSnapshot(false, false, string.Empty, string.Empty, string.Empty, false, "当前工作区不是 Git 仓库。");
        }

        var repoRoot = top.Output.Trim();
        var branchProbe = await RunGitReadOnlyAsync(repoRoot, cancellationToken, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false);
        var branchName = branchProbe.ExitCode == 0 && !string.IsNullOrWhiteSpace(branchProbe.Output)
            ? branchProbe.Output.Trim()
            : "HEAD";

        var statusProbe = await RunGitReadOnlyAsync(repoRoot, cancellationToken, "status", "--porcelain=v1", "--untracked-files=normal").ConfigureAwait(false);
        var statusText = statusProbe.ExitCode == 0 ? statusProbe.Output.TrimEnd() : string.Empty;

        var unstaged = await RunGitReadOnlyAsync(repoRoot, cancellationToken, "diff", "--no-color", "--", ".").ConfigureAwait(false);
        var staged = await RunGitReadOnlyAsync(repoRoot, cancellationToken, "diff", "--cached", "--no-color", "--", ".").ConfigureAwait(false);

        var combined = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(staged.Output))
        {
            combined.AppendLine("### Staged Changes (`git diff --cached`)");
            combined.AppendLine(staged.Output.TrimEnd());
        }
        if (!string.IsNullOrWhiteSpace(unstaged.Output))
        {
            if (combined.Length > 0) combined.AppendLine();
            combined.AppendLine("### Unstaged Changes (`git diff`)");
            combined.AppendLine(unstaged.Output.TrimEnd());
        }

        var hasChanges = !string.IsNullOrWhiteSpace(statusText) || combined.Length > 0;
        var fullDiff = combined.ToString();
        var truncated = false;
        if (fullDiff.Length > MaxGitDiffChars)
        {
            var span = fullDiff.AsSpan(0, MaxGitDiffChars);
            var lastNl = span.LastIndexOf('\n');
            var cut = lastNl > 0 ? lastNl : MaxGitDiffChars;
            fullDiff = fullDiff[..cut] + $"\n…[git diff truncated from {fullDiff.Length:N0} chars to {cut:N0} chars]";
            truncated = true;
        }

        return new WorkspaceGitDiffSnapshot(
            IsGitRepository: true,
            HasChanges: hasChanges,
            BranchName: branchName,
            StatusSummary: statusText,
            DiffContent: fullDiff,
            WasTruncated: truncated);
    }

    private IReadOnlyList<WorkspaceMentionEntry> ScanWorkspace(string normalizedRoot, CancellationToken cancellationToken, int maxEntries = MaxIndexedEntries)
    {
        var results = new List<WorkspaceMentionEntry>(256);
        var queue = new Queue<string>();
        queue.Enqueue(normalizedRoot);

        while (queue.Count > 0 && results.Count < maxEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentDir = queue.Dequeue();

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(currentDir); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.Debug(ex, "Skipping unreadable workspace directory during mention scan: {Dir}", currentDir);
                continue;
            }

            foreach (var dir in subDirs)
            {
                if (results.Count >= maxEntries) break;
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name) || IgnoredDirectoryNames.Contains(name)) continue;
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    _logger.Debug(ex, "Skipping directory with unreadable attributes: {Dir}", dir);
                    continue;
                }

                var rel = Path.GetRelativePath(normalizedRoot, dir).Replace('\\', '/');
                results.Add(new WorkspaceMentionEntry(rel, dir, IsDirectory: true, SizeBytes: 0));
                queue.Enqueue(dir);
            }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(currentDir); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.Debug(ex, "Skipping unreadable files in workspace directory: {Dir}", currentDir);
                continue;
            }

            foreach (var file in files)
            {
                if (results.Count >= MaxIndexedEntries) break;
                var name = Path.GetFileName(file);
                if (string.IsNullOrEmpty(name) || string.Equals(name, ".DS_Store", StringComparison.OrdinalIgnoreCase)) continue;
                long size = 0;
                try
                {
                    var info = new FileInfo(file);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    size = info.Length;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    _logger.Debug(ex, "Skipping unreadable file metadata: {File}", file);
                    continue;
                }

                var rel = Path.GetRelativePath(normalizedRoot, file).Replace('\\', '/');
                results.Add(new WorkspaceMentionEntry(rel, file, IsDirectory: false, SizeBytes: size));
            }
        }

        return results;
    }

    private async Task<(int ExitCode, string Output, string Error)> RunGitReadOnlyAsync(
        string workingDirectory, CancellationToken cancellationToken, params string[] args)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(GitCommandTimeout);

            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process is null) return (-1, string.Empty, "git process could not start");

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Read-only git command failed in {WorkingDirectory}", workingDirectory);
            return (-1, string.Empty, ex.Message);
        }
    }

    private void OnWorkspaceChanged(object? sender, WorkspaceFileChange e) => InvalidateCache();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_watcher is not null)
        {
            _watcher.Changed -= OnWorkspaceChanged;
        }
    }
}
