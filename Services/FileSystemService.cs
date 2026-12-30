using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services;

/// <summary>
/// 本地系统文件服务实现类
/// </summary>
public class FileSystemService : IFileSystemService
{
    private readonly IConfigService _configService;
    private readonly IPlatformPathService _pathService;
    private readonly ILogger _logger;

    private const int ChunkSizeBytes = 50 * 1024; // 50KB per chunk for reading large files

    public FileSystemService(IConfigService configService, IPlatformPathService pathService, ILogger logger)
    {
        _configService = configService;
        _pathService = pathService;
        _logger = logger.ForContext<FileSystemService>();
    }

    private string ExpandPath(string path) => ExpandPath(path, _pathService);

    internal static string? ResolveApprovalPath(string path, IPlatformPathService? paths)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            // Expanding an environment variable could put its secret value into a model request.
            if (Environment.ExpandEnvironmentVariables(path) != path) return null;
            var expanded = paths == null ? path : ExpandPath(path, paths);
            return Path.IsPathFullyQualified(expanded) && TryResolveFully(Path.GetFullPath(expanded), out var target)
                ? target : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static string ExpandPath(string path, IPlatformPathService paths)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        var expanded = Environment.ExpandEnvironmentVariables(path);
        if (expanded.StartsWith("~"))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                expanded = expanded.Length == 1 ? home : Path.Combine(home, expanded.Substring(2));
            }
        }
        else if (!Path.IsPathRooted(expanded) && !expanded.StartsWith("%"))
        {
            var kbDir = paths.GetKnowledgeBaseDirectory();
            var kbPath = Path.GetFullPath(Path.Combine(kbDir, expanded));
            if (File.Exists(kbPath) || Directory.Exists(kbPath)) return kbPath;

            var appDataDir = paths.GetAppDataDirectory();
            var appDataPath = Path.GetFullPath(Path.Combine(appDataDir, expanded));
            if (File.Exists(appDataPath) || Directory.Exists(appDataPath)) return appDataPath;

            return kbPath;
        }
        return expanded;
    }

    private void ValidatePathAndSecurity(string absolutePath, bool isWriteOperation, bool isDirectoryOperation = false, long dataSize = 0, bool enforceSizeLimit = true)
    {
        if (string.IsNullOrWhiteSpace(absolutePath)) throw new ArgumentException("File path cannot be empty");
        var policy = _configService.Load().FileSystemPolicy;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var fullPath = Path.GetFullPath(ExpandPath(absolutePath));

        _logger.Debug(
            "FileSystem validation started: Path={Path}, IsWrite={IsWrite}, IsDir={IsDir}, DataSize={DataSize}",
            fullPath, isWriteOperation, isDirectoryOperation, dataSize);

        // 受信任例程（知识库整理）的路径边界。必须判断解析之后的路径：相对路径在知识库里找不到时
        // 会回落到 AthenaData，「config.json」这种不带 .. 的参数照样落在知识库之外。
        EnforceTrustedConfinement(fullPath, comparison);

        // 不跟随符号链接时，黑名单要看到路径的每一种拼写，任一命中即拒绝：
        // - 字面路径：软链本身所在的位置；
        // - 完整解析的真实路径（TryResolveFully）：数据实际所在的位置。目标路径中途经过的软链、软链之后的
        //   ".." 都按真实目录展开，所以 a → allowed/b/id_rsa 且 b → ~/.ssh 落在 ~/.ssh；
        // - ResolveRealPath 的半解析拼写：单独用会漏（它只追到最终目标本身不再是链接为止），留着它是因为
        //   黑名单条目按字面比较——条目本身是软链时（dotfiles 管理的 ~/.ssh、merged-usr 的 /sbin），
        //   经链接到达的路径只有这个拼写还落在条目之下。它就是此前的检查，原样保留，此前拒绝的路径不会因此放行。
        // 完整解析失败（软链成环）时拒绝：说不清落到哪里的路径，不能当作不在黑名单里。
        var pathsToCheck = new List<string> { fullPath };
        if (!policy.Global.FollowSymlinks)
        {
            if (!TryResolveFully(fullPath, out var realPath))
            {
                _logger.Warning("FileSystem symlink resolution failed: Path={Path}", fullPath);
                throw new UnauthorizedAccessException(
                    $"The symbolic links in '{fullPath}' could not be resolved (a link loop or an unreadable link), so the security policy cannot tell where it leads; access denied.");
            }
            AddSpelling(pathsToCheck, realPath, comparison);
            AddSpelling(pathsToCheck, ResolveRealPath(fullPath), comparison);
        }

        if (isWriteOperation)
        {
            // 配置文件自己的路径也可能经过软链（macOS 的 /var 即 /private/var、被软链出去的应用目录），
            // 所以两种写法都要比：用它的真实写法写，或经软链链条落到它身上，写的都是配置文件。
            var configPath = Path.GetFullPath(_pathService.GetConfigFilePath());
            var configSpellings = new List<string> { configPath };
            if (TryResolveFully(configPath, out var realConfigPath))
                AddSpelling(configSpellings, realConfigPath, comparison);
            if (pathsToCheck.Any(p => configSpellings.Any(c => p.Equals(c, comparison))))
            {
                _logger.Warning("FileSystem config-file write protection rejected: Path={Path}", fullPath);
                throw new UnauthorizedAccessException("Self-protection: the application configuration file cannot be modified via filesystem tools.");
            }
        }

        var spillRoot = Athena.UI.Services.Functions.ToolOutputSpillStore.RootDirectory;
        var spillRootResolved = TryResolveFully(spillRoot, out var realSpillRoot);
        var isInsideSpillRoot = pathsToCheck.All(p =>
            Athena.UI.Services.Functions.ToolOutputSpillStore.IsPathInsideSpillRoot(p, comparison, spillRoot)
            || (spillRootResolved && Athena.UI.Services.Functions.ToolOutputSpillStore.IsPathInsideSpillRoot(p, comparison, realSpillRoot)));
        if (isInsideSpillRoot)
        {
            if (isWriteOperation)
            {
                _logger.Warning("FileSystem spill-root write denied: Path={Path}", fullPath);
                throw new UnauthorizedAccessException("Tool output spill directory is read-only; modification denied.");
            }
            // 会话级超长工具输出溢写文件允许模型通过 read_system_file / search_in_file 只读切片查阅，
            // 即使系统临时目录位于受保护前缀下（如 macOS /private/var/folders 或 Linux TMPDIR=/var/tmp）。
            return;
        }

        var platform = OperatingSystem.IsWindows() ? policy.Platforms.Windows : (OperatingSystem.IsMacOS() ? policy.Platforms.MacOS : policy.Platforms.Linux);
        var accessRules = isWriteOperation ? platform.WriteAccess : platform.ReadAccess;

        var blockedDirs = accessRules.BlockedDirectories.Select(dir => Path.GetFullPath(ExpandPath(dir))).ToList();
        if (pathsToCheck.Any(p => blockedDirs.Any(dir => p.StartsWith(dir, comparison))))
        {
            _logger.Warning(
                "FileSystem blocked-directory denied: Path={Path}, BlockedDirs={BlockedDirs}",
                fullPath, string.Join(";", blockedDirs));
            throw new UnauthorizedAccessException("System critical directory is protected by security policy; access denied.");
        }

        long targetLimit = isWriteOperation ? policy.Global.MaxWriteSizeBytes : policy.Global.MaxReadSizeBytes;
        if (enforceSizeLimit && (dataSize > targetLimit || (!isWriteOperation && !isDirectoryOperation && File.Exists(fullPath) && new FileInfo(fullPath).Length > targetLimit)))
        {
            _logger.Warning(
                "FileSystem size quota exceeded: Path={Path}, DataSize={DataSize}, Limit={Limit}",
                fullPath, dataSize, targetLimit);
            throw new InvalidOperationException($"Operation exceeds size limit ({targetLimit} bytes).");
        }
    }

    /// <summary>
    /// 受信任例程只能碰授权目录内的路径。审批闸门对它自动放行，这里就是它唯一的路径边界，
    /// 所以与 FollowSymlinks 无关，总是完整解析软链：点名的位置（字面路径）与实际落到的位置
    /// （真实路径）都必须在根内。按目录边界比较，同前缀的兄弟目录（KnowledgeBase.backup）不算在内。
    /// 根本身也可能经过软链（macOS 的 /var 即 /private/var），点名时用它的哪种写法都认。
    /// 软链解析失败时拒绝：说不清落到哪里的路径，不能当作落在根内。
    /// </summary>
    private void EnforceTrustedConfinement(string fullPath, StringComparison comparison)
    {
        var grant = ToolApprovalContext.CurrentTrustedGrant;
        if (grant == null) return;

        var root = grant.ConfinementRoot;
        var rootResolved = TryResolveFully(root, out var realRoot);
        var resolved = TryResolveFully(fullPath, out var realPath);

        var named = IsSameOrUnder(fullPath, root, comparison)
                    || (rootResolved && IsSameOrUnder(fullPath, realRoot, comparison));
        var lands = rootResolved && resolved && IsSameOrUnder(realPath, realRoot, comparison);
        if (named && lands) return;

        _logger.Warning(
            "FileSystem trusted-routine confinement denied: Routine={Routine}, Path={Path}, RealPath={RealPath}, Resolved={Resolved}, Root={Root}",
            grant.Routine, fullPath, realPath, resolved, root);
        var where = !named
            ? $"'{fullPath}' is outside it"
            : resolved
                ? $"'{fullPath}' resolves through a symbolic link to '{realPath}', which is outside it"
                : $"the symbolic links in '{fullPath}' could not be resolved";
        throw new UnauthorizedAccessException($"The {grant.Routine} routine may only access paths inside {root}; {where}.");
    }

    private static bool IsSameOrUnder(string path, string root, StringComparison comparison)
    {
        var trimmedPath = Path.TrimEndingDirectorySeparator(path);
        var trimmedRoot = Path.TrimEndingDirectorySeparator(root);
        if (trimmedPath.Equals(trimmedRoot, comparison)) return true;
        // 文件系统根（"/"、"C:\"）本身以分隔符结尾，不能再补一个。
        var prefix = Path.EndsInDirectorySeparator(trimmedRoot) ? trimmedRoot : trimmedRoot + Path.DirectorySeparatorChar;
        return trimmedPath.StartsWith(prefix, comparison);
    }

    private static void AddSpelling(List<string> spellings, string candidate, StringComparison comparison)
    {
        if (!spellings.Any(existing => existing.Equals(candidate, comparison)))
            spellings.Add(candidate);
    }

    // 与 Linux 内核的 MAXSYMLINKS 一致：再多就是环。
    private const int MaxSymlinkHops = 40;

    /// <summary>
    /// 完整解析软链（realpath(3) 的语义）：逐个组件检查，遇到链接就把它的目标拆回组件重新走一遍，
    /// 所以目标路径中途经过的软链同样会展开。<see cref="ResolveRealPath"/> 做不到这一点——它只追到
    /// 「最终目标本身不再是链接」为止：知识库里 a.md → 知识库/link-dir/x、而 link-dir → 知识库外，
    /// 它报告的是「知识库/link-dir/x」。不存在的尾部原样拼回（尚不存在的路径上不会再有链接）；
    /// 超过 <see cref="MaxSymlinkHops"/> 跳视为环。无法解析时返回 false，由调用方拒绝。
    /// </summary>
    internal static bool TryResolveFully(string fullPath, out string realPath)
    {
        realPath = fullPath;
        try
        {
            var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            IEnumerable<string> Components(string path) =>
                path[(Path.GetPathRoot(path)?.Length ?? 0)..].Split(separators, StringSplitOptions.RemoveEmptyEntries);

            var pending = new Stack<string>(Components(fullPath).Reverse());
            var resolved = Path.GetPathRoot(fullPath) ?? string.Empty;
            var existing = true;
            var hops = 0;
            while (pending.Count > 0)
            {
                var component = pending.Pop();
                if (component == ".") continue;
                if (component == "..")
                {
                    resolved = Path.GetDirectoryName(resolved) ?? resolved;
                    continue;
                }

                var candidate = Path.Combine(resolved, component);
                // File.Exists 对悬空软链也返回 true，所以悬空链接同样会被读出目标。
                if (!existing || (!File.Exists(candidate) && !Directory.Exists(candidate)))
                {
                    existing = false;
                    resolved = candidate;
                    continue;
                }

                FileSystemInfo entry = Directory.Exists(candidate) ? new DirectoryInfo(candidate) : new FileInfo(candidate);
                var target = entry.LinkTarget;
                if (target == null)
                {
                    resolved = candidate;
                    continue;
                }

                if (++hops > MaxSymlinkHops) return false;
                // 相对目标相对于链接所在的目录。
                var targetPath = Path.IsPathRooted(target) ? target : Path.Combine(resolved, target);
                foreach (var part in Components(targetPath).Reverse()) pending.Push(part);
                resolved = Path.GetPathRoot(targetPath) ?? string.Empty;
            }

            realPath = Path.GetFullPath(resolved);
            return true;
        }
        catch (Exception)
        {
            // 无权读取链接、非法路径等：说不清落点，交给调用方按「未解析」拒绝。
            return false;
        }
    }

    /// <summary>
    /// 半解析拼写：沿最近的已存在祖先逐级解析原路径里的软链组件，再拼回尚不存在的尾部
    /// （写/建新文件时叶子可能还不存在）。它不是真实路径：每个软链只追到最终目标本身不再是链接为止，
    /// 目标路径中途经过的软链保持字面，软链之后的 ".." 也按字面消掉——真实路径见 <see cref="TryResolveFully"/>。
    /// 黑名单把它当作额外的一种拼写：条目本身是软链时，经链接到达的路径只有这个拼写还落在条目之下。
    /// 解析失败时回退原路径。
    /// </summary>
    private static string ResolveRealPath(string fullPath)
    {
        try
        {
            var tail = new List<string>();
            var current = fullPath;

            while (!File.Exists(current) && !Directory.Exists(current))
            {
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent.Equals(current, StringComparison.Ordinal))
                    return fullPath; // 到根仍不存在，无从解析
                tail.Add(Path.GetFileName(current));
                current = parent;
            }

            var real = CanonicalizeExisting(current);

            tail.Reverse();
            foreach (var seg in tail)
                real = Path.Combine(real, seg);

            return Path.GetFullPath(real);
        }
        catch
        {
            return fullPath;
        }
    }

    /// <summary>
    /// 逐级解析一个已存在路径里的软链组件。每个组件只追到 ResolveLinkTarget 报告的最终目标为止，
    /// 目标路径中途的软链与 ".." 按字面处理（见 <see cref="ResolveRealPath"/>）。
    /// </summary>
    private static string CanonicalizeExisting(string existingPath)
    {
        var root = Path.GetPathRoot(existingPath) ?? string.Empty;
        var segments = existingPath.Substring(root.Length)
            .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);

        var accumulated = string.IsNullOrEmpty(root) ? Path.DirectorySeparatorChar.ToString() : root;
        foreach (var seg in segments)
        {
            accumulated = Path.Combine(accumulated, seg);

            FileSystemInfo? info = Directory.Exists(accumulated)
                ? new DirectoryInfo(accumulated)
                : File.Exists(accumulated) ? new FileInfo(accumulated) : null;
            if (info == null) break;

            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target != null)
            {
                // 软链目标可能是相对路径：相对链接所在目录解析为绝对路径。
                accumulated = Path.IsPathRooted(target.FullName)
                    ? target.FullName
                    : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(accumulated) ?? accumulated, target.FullName));
            }
        }
        return Path.GetFullPath(accumulated);
    }

    private const long MaxLineNumberPrefixScanBytes = 20L * 1024 * 1024;
    private const long MaxSingleFileSearchBytes = 100L * 1024 * 1024;

    public async Task<string?> ReadFileAsync(string absolutePath, int? startLine = null, int? endLine = null, string? sectionTitle = null, int? chunkIndex = null, bool includeLineNumbers = false)
    {
        var fullPath = Path.GetFullPath(ExpandPath(absolutePath));
        _logger.Debug("FileSystem ReadFile: Path={Path}", fullPath);
        // 所有读取路径均有单次 50 KiB 输出上界（行区间/章节流式截断、或 50 KiB 分块窗口），
        // 因此豁免整文件 10 MiB 拒绝护栏，保留完整路径黑名单、软链解析与受信任例程隔离。
        ValidatePathAndSecurity(fullPath, false, enforceSizeLimit: false);

        if (!File.Exists(fullPath))
        {
            _logger.Debug("FileSystem ReadFile target missing: Path={Path}", fullPath);
            return null;
        }
        EnsureRegularFile(fullPath, "read");

        var fileInfo = new FileInfo(fullPath);

        // Handle a Markdown ATX section via bounded streaming (never loads huge files whole into memory).
        if (!string.IsNullOrEmpty(sectionTitle))
        {
            var sectionLines = new List<string>();
            int sectionStart = -1;
            int sectionLevel = 0;
            int lineNo = 0;
            int accumulatedChars = 0;
            bool truncatedByBudget = false;
            int lastIncludedLine = 0;
            using var reader = new StreamReader(fullPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                lineNo++;
                var heading = Regex.Match(line, @"^\s{0,3}(#{1,6})\s+(.+?)\s*#*\s*$");
                if (sectionStart < 0 && heading.Success
                    && string.Equals(heading.Groups[2].Value.Trim(), sectionTitle.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    sectionStart = lineNo;
                    sectionLevel = heading.Groups[1].Value.Length;
                    sectionLines.Add(line);
                    accumulatedChars += line.Length + 1;
                    lastIncludedLine = lineNo;
                    continue;
                }
                if (sectionStart > 0 && heading.Success && heading.Groups[1].Value.Length <= sectionLevel) break;
                if (sectionStart > 0)
                {
                    if (accumulatedChars + line.Length + 1 > ChunkSizeBytes && sectionLines.Count > 0)
                    {
                        truncatedByBudget = true;
                        break;
                    }
                    sectionLines.Add(line);
                    accumulatedChars += line.Length + 1;
                    lastIncludedLine = lineNo;
                }
            }

            if (sectionLines.Count == 0) return string.Empty;
            var rendered = includeLineNumbers
                ? NumberLines(sectionLines, sectionStart)
                : string.Join(Environment.NewLine, sectionLines);
            if (truncatedByBudget)
                rendered += $"\n[章节内容超过 50 KiB 单次上限，已截断至第 {lastIncludedLine} 行；如需后续内容请使用 startLine={lastIncludedLine + 1} 续读]";
            return rendered;
        }

        // Handle Line Ranges via bounded streaming (supports files >10 MiB without loading full file into RAM).
        if (startLine.HasValue || endLine.HasValue)
        {
            int start = Math.Max(1, startLine ?? 1);
            int end = endLine ?? int.MaxValue;
            var range = new List<string>();
            int lineNo = 0;
            int accumulatedChars = 0;
            bool truncatedByBudget = false;
            int lastIncludedLine = start - 1;

            using var reader = new StreamReader(fullPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                lineNo++;
                if (lineNo < start) continue;
                if (lineNo > end) break;
                if (accumulatedChars + line.Length + 1 > ChunkSizeBytes && range.Count > 0)
                {
                    truncatedByBudget = true;
                    break;
                }
                range.Add(line);
                accumulatedChars += line.Length + 1;
                lastIncludedLine = lineNo;
                if (lineNo == end) break;
            }

            if (range.Count == 0) return string.Empty;
            var rendered = includeLineNumbers
                ? NumberLines(range, start)
                : string.Join(Environment.NewLine, range);
            if (truncatedByBudget)
                rendered += $"\n[输出已达 50 KiB 单次上限，已返回至第 {lastIncludedLine} 行；如需后续内容请设置 startLine={lastIncludedLine + 1} 续读]";
            return rendered;
        }

        // Handle Chunking for large files
        if (fileInfo.Length > ChunkSizeBytes || chunkIndex.HasValue)
        {
            int idx = chunkIndex ?? 0;
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read);

            // 块边界必须落在 UTF-8 字符起始字节上，否则跨边界的多字节字符会被解码成 U+FFFD——
            // 两侧各留下一段乱码，而模型看不出那是截断产物。一律向前对齐到字符首字节：
            // 边界处的半个字符完整归属后一块，块与块严丝合缝，既不丢内容也不重复。
            long start = await AlignToCharBoundaryAsync(stream, (long)idx * ChunkSizeBytes);
            long end = await AlignToCharBoundaryAsync(stream, (long)(idx + 1) * ChunkSizeBytes);
            if (start >= stream.Length) return string.Empty;

            stream.Seek(start, SeekOrigin.Begin);
            byte[] buffer = new byte[Math.Max(0, end - start)];
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length));
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            if (!includeLineNumbers) return text;

            if (start > MaxLineNumberPrefixScanBytes)
            {
                return $"[本块自字节偏移 {start} 开始（偏移超过 20 MiB，省略前置行号扫描）；可用 startLine/endLine 按行号定位]\n{text}";
            }

            // 分块按字节偏移，需先统计块起点之前的换行数，才能给出行号。
            var prefix = await ScanPrefixAsync(fullPath, start);
            var chunkLines = text.Split('\n').ToList();
            bool endsMidLine = chunkLines.Count > 0 && chunkLines[^1].Length > 0 && start + read < stream.Length;
            if (chunkLines.Count > 0 && chunkLines[^1].Length == 0) chunkLines.RemoveAt(chunkLines.Count - 1); // 块以换行结尾时的空尾元素

            long firstLineNo = prefix.Newlines + 1;
            var body = NumberLines(chunkLines, (int)firstLineNo);

            // 块边界落在行中部时必须说明，否则模型会把半行当成完整行去构造 SEARCH。
            var notes = new StringBuilder();
            if (prefix.CharsSinceNewline > 0)
                notes.Append($"[本块自第 {firstLineNo} 行第 {prefix.CharsSinceNewline + 1} 个字符处开始，该行前半部分在上一块]\n");
            notes.Append(body);
            if (endsMidLine)
                notes.Append($"\n[第 {firstLineNo + chunkLines.Count - 1} 行在此截断，后续内容在下一块]");
            return notes.ToString();
        }

        if (includeLineNumbers)
        {
            var lines = await File.ReadAllLinesAsync(fullPath);
            return NumberLines(lines, 1);
        }

        return await File.ReadAllTextAsync(fullPath, Encoding.UTF8);
    }

    /// <summary>
    /// 为每行加 1-based 行号前缀（格式 "N | 内容"），供模型精确定位后再编辑。
    /// </summary>
    private static string NumberLines(IEnumerable<string> lines, int firstLineNumber)
    {
        var sb = new StringBuilder();
        int n = firstLineNumber;
        foreach (var line in lines)
        {
            sb.Append(n).Append(" | ").Append(line).Append('\n');
            n++;
        }
        if (sb.Length > 0) sb.Length--; // 去掉末尾换行，与原有输出保持一致
        return sb.ToString();
    }

    /// <summary>
    /// 单趟扫描文件前 offset 字节，得到换行符数量（用于行号）与最后一个换行符之后的字符数
    /// （用于说明块起点落在某行的第几个字符）。字符数按 UTF-8 首字节计数，不需要解码。
    /// </summary>
    private static async Task<(long Newlines, long CharsSinceNewline)> ScanPrefixAsync(string fullPath, long offset)
    {
        long newlines = 0, charsSinceNewline = 0;
        var buffer = new byte[64 * 1024];
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read);
        long remaining = Math.Min(offset, stream.Length);
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
            if (read <= 0) break;
            for (int i = 0; i < read; i++)
            {
                if (buffer[i] == (byte)'\n') { newlines++; charsSinceNewline = 0; }
                else if ((buffer[i] & 0xC0) != 0x80) charsSinceNewline++; // 跳过续字节，只数字符首字节
            }
            remaining -= read;
        }
        return (newlines, charsSinceNewline);
    }

    /// <summary>
    /// 把字节位置向前对齐到 UTF-8 字符的首字节，保证分块边界不会切开多字节字符。
    /// </summary>
    private static async Task<long> AlignToCharBoundaryAsync(FileStream stream, long position)
    {
        long pos = Math.Clamp(position, 0, stream.Length);
        if (pos <= 0 || pos >= stream.Length) return pos;

        var probe = new byte[1];
        // UTF-8 字符最长 4 字节，最多回退 3 次即可落到首字节。
        for (int i = 0; i < 3 && pos > 0; i++)
        {
            stream.Seek(pos, SeekOrigin.Begin);
            if (await stream.ReadAsync(probe.AsMemory(0, 1)) != 1) break;
            if ((probe[0] & 0xC0) != 0x80) break; // 已是首字节
            pos--;
        }
        return pos;
    }

    public async Task<bool> WriteFileAsync(string absolutePath, string content)
    {
        var fullPath = Path.GetFullPath(ExpandPath(absolutePath));
        var sizeBytes = Encoding.UTF8.GetByteCount(content);
        _logger.Information(
            "FileSystem WriteFile started: Path={Path}, Bytes={Bytes}",
            fullPath, sizeBytes);
        ValidatePathAndSecurity(fullPath, true, false, sizeBytes);
        EnsureNotSpecialFile(fullPath, "write");
        // 无 BOM 写入 + 原子替换，避免污染文件并防止写入中崩溃损坏数据。
        await AtomicWriteAsync(fullPath, EncodeUtf8(content, withBom: false));
        _logger.Information("FileSystem WriteFile succeeded: Path={Path}", fullPath);
        return true;
    }

    public async Task<FileUpdateResult> ModifyFileAsync(
        string absolutePath,
        IReadOnlyList<TextEditOperation> edits,
        bool fuzzyMatch = true,
        bool replaceAll = false)
    {
        var fullPath = Path.GetFullPath(ExpandPath(absolutePath));
        _logger.Information("FileSystem ModifyFile started: Path={Path}, Edits={Count}", fullPath, edits?.Count ?? 0);
        ValidatePathAndSecurity(fullPath, true);
        if (!File.Exists(fullPath)) return new FileUpdateResult { Success = false, Message = "文件不存在。" };
        EnsureRegularFile(fullPath, "modify");
        if (edits == null || edits.Count == 0)
            return new FileUpdateResult { Success = false, Message = "至少需要提供一个编辑项。" };

        // 读原始字节 → 探测编码/换行风格 → 在按 \n 规范化的字符空间内匹配。
        byte[] raw = await File.ReadAllBytesAsync(fullPath);
        string text = DecodeUtf8(raw);
        var profile = FileEncodingProfile.Detect(raw, text);

        var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");

        var applyResult = DiffApplier.Apply(normalized, edits, fuzzyMatch, replaceAll);
        if (!applyResult.Success) return applyResult;

        // 按原换行风格与 BOM 还原落盘，避免污染文件。
        string newText = applyResult.ModifiedContent ?? normalized;
        if (profile.DominantEol != "\n") newText = newText.Replace("\n", profile.DominantEol);
        byte[] outBytes = EncodeUtf8(newText, profile.HasUtf8Bom);

        // 以最终字节数复核写入配额。
        ValidatePathAndSecurity(fullPath, true, false, outBytes.Length);

        await AtomicWriteAsync(fullPath, outBytes);
        return applyResult;
    }

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static string DecodeUtf8(byte[] raw)
    {
        int offset = (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF) ? 3 : 0;
        return Utf8NoBom.GetString(raw, offset, raw.Length - offset);
    }

    private static byte[] EncodeUtf8(string text, bool withBom)
    {
        byte[] body = Utf8NoBom.GetBytes(text);
        if (!withBom) return body;
        var result = new byte[3 + body.Length];
        result[0] = 0xEF; result[1] = 0xBB; result[2] = 0xBF;
        Buffer.BlockCopy(body, 0, result, 3, body.Length);
        return result;
    }

    /// <summary>先写同目录临时文件，再原子替换，避免写入中崩溃损坏原文件。</summary>
    private static async Task AtomicWriteAsync(string fullPath, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        await File.WriteAllBytesAsync(tmp, bytes);
        try
        {
            File.Replace(tmp, fullPath, null);
        }
        catch
        {
            // 跨卷/网络盘等 File.Replace 不支持的场景退化为覆盖移动。
            File.Move(tmp, fullPath, overwrite: true);
        }
    }

    public Task<bool> DeleteFileAsync(string absolutePath, bool recursive = false)
    {
        var fullPath = Path.GetFullPath(ExpandPath(absolutePath));
        ValidatePathAndSecurity(fullPath, true);
        if (File.Exists(fullPath)) { File.Delete(fullPath); _logger.Information("FileSystem DeleteFile succeeded: Path={Path}", fullPath); return Task.FromResult(true); }
        if (Directory.Exists(fullPath))
        {
            if (!recursive)
            {
                _logger.Warning("FileSystem Delete rejected (directory without recursive): Path={Path}", fullPath);
                throw new InvalidOperationException(
                    $"Target is a directory not a file; recursive delete would remove all its contents. Pass recursive=true to confirm. ({absolutePath})");
            }
            Directory.Delete(fullPath, true);
            _logger.Information("FileSystem DeleteDirectory succeeded: Path={Path}, Recursive={Recursive}", fullPath, recursive);
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public Task<bool> MoveFileAsync(string sourcePath, string destinationPath)
    {
        var src = Path.GetFullPath(ExpandPath(sourcePath));
        var dest = Path.GetFullPath(ExpandPath(destinationPath));
        ValidatePathAndSecurity(src, true);
        ValidatePathAndSecurity(dest, true);

        if (File.Exists(src))
        {
            EnsureRegularFile(src, "copy");
            EnsureNotSpecialFile(dest, "copy into");
            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
            File.Move(src, dest);
            _logger.Information("FileSystem MoveFile succeeded: {Src} -> {Dest}", src, dest);
            return Task.FromResult(true);
        }
        if (Directory.Exists(src))
        {
            Directory.Move(src, dest);
            _logger.Information("FileSystem MoveDirectory succeeded: {Src} -> {Dest}", src, dest);
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public Task<bool> CopyFileAsync(string sourcePath, string destinationPath, bool overwrite = false)
    {
        var src = Path.GetFullPath(ExpandPath(sourcePath));
        var dest = Path.GetFullPath(ExpandPath(destinationPath));
        ValidatePathAndSecurity(src, false);
        ValidatePathAndSecurity(dest, true);

        if (File.Exists(src))
        {
            EnsureRegularFile(src, "copy");
            EnsureNotSpecialFile(dest, "copy into");
            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
            File.Copy(src, dest, overwrite);
            _logger.Information("FileSystem CopyFile succeeded: {Src} -> {Dest}, Overwrite={Overwrite}", src, dest, overwrite);
            return Task.FromResult(true);
        }
        // Directory copy logic could be added if needed, but keeping it simple for now
        return Task.FromResult(false);
    }

    public Task<DirectoryCreateOutcome> CreateDirectoryAsync(string absolutePath)
    {
        var fullPath = Path.GetFullPath(ExpandPath(absolutePath));
        ValidatePathAndSecurity(fullPath, true, true);
        if (Directory.Exists(fullPath))
        {
            _logger.Debug("FileSystem CreateDirectory no-op, already exists: Path={Path}", fullPath);
            return Task.FromResult(DirectoryCreateOutcome.AlreadyExisted);
        }

        Directory.CreateDirectory(fullPath);
        _logger.Information("FileSystem CreateDirectory succeeded: Path={Path}", fullPath);
        return Task.FromResult(DirectoryCreateOutcome.Created);
    }

    public Task<DirectoryListResult> ListDirectoryAsync(
        string absolutePath,
        bool recursive = false,
        string? filter = null,
        CancellationToken cancellationToken = default)
        => ListDirectoryBoundedAsync(
            absolutePath,
            recursive,
            filter,
            maxEntries: 1000,
            maxDirectoriesVisited: DefaultMaxDirectoriesVisited,
            maxDuration: DefaultDirectoryTraversalDuration,
            maxDepth: null,
            includeIgnoredDirectories: false,
            cancellationToken: cancellationToken);

    public Task<DirectoryListResult> ListDirectoryAsync(
        string absolutePath,
        bool recursive,
        string? filter,
        int? maxDepth,
        bool includeIgnoredDirectories,
        CancellationToken cancellationToken = default)
        => ListDirectoryBoundedAsync(
            absolutePath,
            recursive,
            filter,
            maxEntries: 1000,
            maxDirectoriesVisited: DefaultMaxDirectoriesVisited,
            maxDuration: DefaultDirectoryTraversalDuration,
            maxDepth: maxDepth,
            includeIgnoredDirectories: includeIgnoredDirectories,
            cancellationToken: cancellationToken);

    internal async Task<DirectoryListResult> ListDirectoryBoundedAsync(
        string absolutePath,
        bool recursive,
        string? filter,
        int maxEntries,
        int maxDirectoriesVisited,
        TimeSpan maxDuration,
        CancellationToken cancellationToken = default)
        => await ListDirectoryBoundedAsync(
            absolutePath,
            recursive,
            filter,
            maxEntries,
            maxDirectoriesVisited,
            maxDuration,
            maxDepth: null,
            includeIgnoredDirectories: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

    internal async Task<DirectoryListResult> ListDirectoryBoundedAsync(
        string absolutePath,
        bool recursive,
        string? filter,
        int maxEntries,
        int maxDirectoriesVisited,
        TimeSpan maxDuration,
        int? maxDepth,
        bool includeIgnoredDirectories,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(ExpandPath(absolutePath));
        _logger.Debug("FileSystem ListDirectory: Path={Path}, Recursive={Recursive}, MaxDepth={MaxDepth}", fullPath, recursive, maxDepth);
        ValidatePathAndSecurity(fullPath, false, true);
        if (!Directory.Exists(fullPath)) return new DirectoryListResult();

        var clampedMaxEntries = Math.Clamp(maxEntries, 1, 10_000);
        var clampedMaxDirs = Math.Clamp(maxDirectoriesVisited, 1, HardMaxDirectoriesVisited);
        var clampedDuration = ClampTraversalDuration(maxDuration);
        var traversalPolicy = GetReadTraversalPolicy();
        var effectiveFilter = string.IsNullOrWhiteSpace(filter) || filter == "*" ? null : filter.Trim();

        return await Task.Run(() => ListDirectoryCore(
            fullPath,
            recursive,
            effectiveFilter,
            clampedMaxEntries,
            clampedMaxDirs,
            clampedDuration,
            maxDepth,
            includeIgnoredDirectories,
            traversalPolicy,
            cancellationToken), CancellationToken.None).ConfigureAwait(false);
    }

    private DirectoryListResult ListDirectoryCore(
        string rootPath,
        bool recursive,
        string? filter,
        int maxEntries,
        int maxDirectoriesVisited,
        TimeSpan maxDuration,
        int? maxDepth,
        bool includeIgnoredDirectories,
        ReadTraversalPolicy traversalPolicy,
        CancellationToken cancellationToken)
    {
        var result = new DirectoryListResult();
        var directories = new List<FileSystemEntry>();
        var files = new List<FileSystemEntry>();
        var ignoreCase = !OperatingSystem.IsLinux();
        var stopwatch = Stopwatch.StartNew();
        var effectiveMaxDepth = !recursive ? 1 : (maxDepth.HasValue ? Math.Clamp(maxDepth.Value, 1, 20) : (int?)null);
        result.MaxDepthApplied = effectiveMaxDepth;

        var compiledFilters = PathGlobMatcher.CompileCommaSeparated(filter, ignoreCase);
        var hasPathGlob = compiledFilters.Exists(p => p.IsPathGlob);
        var gitIgnore = includeIgnoredDirectories ? null : GitIgnoreMatcher.Create(rootPath, ignoreCase);
        var skippedDirsSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((rootPath, 0));
        var visitedRealDirs = CreateVisitedRealDirectorySet(rootPath, traversalPolicy);

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (stopwatch.Elapsed >= maxDuration)
            {
                result.Truncated = true;
                result.TruncationReason = $"listing stopped after reaching the {FormatDurationLimit(maxDuration)} time limit ({result.DirectoriesVisited} directories visited); use a more specific path or recursive=false";
                break;
            }

            if (result.DirectoriesVisited >= maxDirectoriesVisited)
            {
                result.Truncated = true;
                result.TruncationReason = $"listing stopped after visiting {maxDirectoriesVisited} directories; use a more specific path or recursive=false";
                break;
            }

            var (current, depth) = queue.Dequeue();
            result.DirectoriesVisited++;

            var canGoDeeper = recursive && (!effectiveMaxDepth.HasValue || depth + 1 < effectiveMaxDepth.Value);
            var dirIgnoreRules = gitIgnore?.GetEffectiveRulesForDirectory(current);
            var nextSubDirs = canGoDeeper ? new List<string>() : null;
            var hitLimit = false;
            var entryTick = 0;

            try
            {
                var enumerable = new System.IO.Enumeration.FileSystemEnumerable<ScannedEntry>(
                    current,
                    static (ref System.IO.Enumeration.FileSystemEntry entry) => new ScannedEntry(
                        entry.FileName.ToString(),
                        entry.ToFullPath(),
                        entry.IsDirectory,
                        (entry.Attributes & FileAttributes.ReparsePoint) != 0,
                        entry.IsDirectory ? 0 : entry.Length,
                        entry.LastWriteTimeUtc.ToLocalTime().DateTime),
                    NonRecursiveEnumerationOptions);

                foreach (var entry in enumerable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((++entryTick & 63) == 0 && stopwatch.Elapsed >= maxDuration)
                    {
                        result.Truncated = true;
                        result.TruncationReason = $"listing stopped after reaching the {FormatDurationLimit(maxDuration)} time limit ({result.DirectoriesVisited} directories visited); use a more specific path or recursive=false";
                        hitLimit = true;
                        break;
                    }

                    var isDir = entry.IsDirectory || (entry.IsReparsePoint && Directory.Exists(entry.FullPath));
                    if (!includeIgnoredDirectories)
                    {
                        if (isDir && (IsSkippedSearchSubdirectory(entry.Name) || (dirIgnoreRules is { Count: > 0 } && gitIgnore!.IsEntryIgnored(dirIgnoreRules, entry.FullPath, isDirectory: true))))
                        {
                            RecordSkippedIgnoredDir(rootPath, entry.FullPath, skippedDirsSeen, result.SkippedIgnoredDirectories);
                            continue;
                        }
                        if (!isDir && dirIgnoreRules is { Count: > 0 } && gitIgnore!.IsEntryIgnored(dirIgnoreRules, entry.FullPath, isDirectory: false))
                        {
                            continue;
                        }
                    }

                    var matchesFilter = compiledFilters.Count == 0;
                    if (!matchesFilter)
                    {
                        var rel = hasPathGlob ? Path.GetRelativePath(rootPath, entry.FullPath).Replace('\\', '/') : entry.Name;
                        matchesFilter = PathGlobMatcher.MatchesAny(compiledFilters, rel, entry.Name, ignoreCase);
                    }

                    if (isDir)
                    {
                        if (matchesFilter)
                        {
                            if (directories.Count + files.Count >= maxEntries)
                            {
                                result.Truncated = true;
                                result.TruncationReason = $"results truncated to the first {maxEntries} entries; use a more specific path, smaller maxDepth, or filter";
                                hitLimit = true;
                                break;
                            }

                            directories.Add(new FileSystemEntry
                            {
                                Name = entry.Name,
                                FullPath = entry.FullPath,
                                Type = "Directory",
                                LastModified = entry.LastModified
                            });
                        }

                        if (nextSubDirs != null && CanDescendDirectory(entry.FullPath, entry.IsReparsePoint, traversalPolicy, visitedRealDirs))
                        {
                            nextSubDirs.Add(entry.FullPath);
                        }
                    }
                    else if (matchesFilter)
                    {
                        if (directories.Count + files.Count >= maxEntries)
                        {
                            result.Truncated = true;
                            result.TruncationReason = $"results truncated to the first {maxEntries} entries; use a more specific path, smaller maxDepth, or filter";
                            hitLimit = true;
                            break;
                        }

                        var sizeBytes = entry.Length;
                        if (entry.IsReparsePoint)
                        {
                            try { sizeBytes = new FileInfo(entry.FullPath).Length; }
                            catch { /* preserve dirent length */ }
                        }
                        var entryType = "File";
                        if (PosixFileTypeProbe.IsNonRegularSpecialFile(entry.FullPath, out var listedKind, followSymlinks: false))
                        {
                            entryType = listedKind switch
                            {
                                SpecialFileKind.Fifo => "Fifo",
                                SpecialFileKind.Socket => "Socket",
                                SpecialFileKind.CharDevice or SpecialFileKind.BlockDevice => "Device",
                                _ => "Special"
                            };
                        }
                        files.Add(new FileSystemEntry
                        {
                            Name = entry.Name,
                            FullPath = entry.FullPath,
                            Type = entryType,
                            SizeBytes = sizeBytes,
                            LastModified = entry.LastModified
                        });
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.Debug(ex, "FileSystem ListDirectory skipped unreadable directory: {Path}", current);
                continue;
            }

            if (hitLimit || !recursive) break;

            if (nextSubDirs != null)
            {
                nextSubDirs.Sort(StringComparer.Ordinal);
                foreach (var subDir in nextSubDirs)
                {
                    queue.Enqueue((subDir, depth + 1));
                }
            }
        }

        result.Entries.AddRange(directories);
        result.Entries.AddRange(files);

        if (result.Truncated)
        {
            _logger.Information(
                "FileSystem ListDirectory truncated: Path={Path}, Entries={Entries}, DirectoriesVisited={Dirs}, Reason={Reason}",
                rootPath, result.Entries.Count, result.DirectoriesVisited, result.TruncationReason);
        }
        return result;
    }

    public async Task<FileMetadata?> GetFileInfoAsync(string absolutePath, bool includeTextStatistics = false)
    {
        var fullPath = Path.GetFullPath(ExpandPath(absolutePath));
        _logger.Debug("FileSystem GetFileInfo: Path={Path}", fullPath);
        // 查元数据不加载文件内容，不受整文件大小配额限制。
        ValidatePathAndSecurity(fullPath, false, enforceSizeLimit: false);
        if (!File.Exists(fullPath)) return null;

        if (PosixFileTypeProbe.IsNonRegularSpecialFile(fullPath, out var specialKind))
        {
            var specialInfo = new FileInfo(fullPath);
            return new FileMetadata
            {
                SizeBytes = specialInfo.Length,
                LastModified = specialInfo.LastWriteTime,
                ChunkCount = 0,
                MimeType = $"inode/{specialKind.ToString().ToLowerInvariant()}",
                Encoding = $"n/a ({PosixFileTypeProbe.DescribeKind(specialKind)})"
            };
        }

        var info = new FileInfo(fullPath);
        var metadata = new FileMetadata
        {
            SizeBytes = info.Length,
            LastModified = info.LastWriteTime,
            ChunkCount = Math.Max(1, (int)Math.Ceiling((double)info.Length / ChunkSizeBytes)),
            MimeType = GetMimeType(fullPath),
            Encoding = await DetectEncodingFromBomAsync(fullPath)
        };

        var maxReadBytes = _configService.Load().FileSystemPolicy.Global.MaxReadSizeBytes;
        if (includeTextStatistics && info.Length <= maxReadBytes)
        {
            (metadata.CharCount, metadata.LineCount, metadata.Encoding) = await ScanTextStatisticsAsync(fullPath);
        }

        return metadata;
    }

    public async Task<FileSearchResult> SearchInFileAsync(string absolutePath, string pattern, int contextLines = 3, int maxMatches = 10)
    {
        var fullPath = Path.GetFullPath(ExpandPath(absolutePath));
        _logger.Debug("FileSystem SearchInFile: Path={Path}, Pattern={Pattern}", fullPath, pattern);
        // 流式逐行匹配，支持 >10 MiB 日志/CSV 搜索（受 100 MiB 扫描上限与二进制探测保护）。
        ValidatePathAndSecurity(fullPath, false, enforceSizeLimit: false);
        var result = new FileSearchResult();
        if (!File.Exists(fullPath)) return result;
        EnsureRegularFile(fullPath, "search");

        // 快速二进制探测：前 8 KiB 含 NUL 字节直接跳过，避免对大权重/归档文件空扫。
        using (var probeStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var probe = new byte[Math.Min(8192, probeStream.Length)];
            var probeRead = await probeStream.ReadAsync(probe.AsMemory(0, probe.Length));
            if (Array.IndexOf(probe, (byte)0, 0, probeRead) >= 0)
                return result;
        }

        // 超时同 SearchInDirectoryAsync：用户提供的正则可能灾难性回溯，没有时限会挂死调用线程。
        var regex = new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
        var beforeQueue = new Queue<string>(Math.Max(1, contextLines));
        var pendingAfter = new List<(FileSearchMatch Match, List<string> After, int Remaining)>();
        var lineNo = 0;

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            lineNo++;

            for (var p = pendingAfter.Count - 1; p >= 0; p--)
            {
                var item = pendingAfter[p];
                item.After.Add(line);
                var remaining = item.Remaining - 1;
                if (remaining <= 0)
                {
                    item.Match.ContextAfter = string.Join("\n", item.After);
                    pendingAfter.RemoveAt(p);
                }
                else
                {
                    pendingAfter[p] = (item.Match, item.After, remaining);
                }
            }

            if (stream.Position > MaxSingleFileSearchBytes && pendingAfter.Count == 0)
            {
                _logger.Information("FileSystem SearchInFile stopped at streaming scan cap ({Cap} bytes): Path={Path}", MaxSingleFileSearchBytes, fullPath);
                break;
            }

            var matched = false;
            if (stream.Position <= MaxSingleFileSearchBytes)
            {
                try
                {
                    matched = regex.IsMatch(line);
                }
                catch (RegexMatchTimeoutException)
                {
                    matched = false;
                }
            }

            if (matched)
            {
                result.TotalMatches++;
                if (result.Matches.Count < maxMatches)
                {
                    var match = new FileSearchMatch
                    {
                        LineNumber = lineNo,
                        Content = line,
                        ContextBefore = contextLines > 0 ? string.Join("\n", beforeQueue) : string.Empty,
                        ContextAfter = string.Empty
                    };
                    result.Matches.Add(match);
                    if (contextLines > 0)
                        pendingAfter.Add((match, new List<string>(contextLines), contextLines));
                }
            }

            if (contextLines > 0)
            {
                if (beforeQueue.Count >= contextLines) beforeQueue.Dequeue();
                beforeQueue.Enqueue(line);
            }
        }

        foreach (var item in pendingAfter)
            item.Match.ContextAfter = string.Join("\n", item.After);

        if (result.TotalMatches > result.Matches.Count)
        {
            _logger.Information("FileSystem SearchInFile truncated: Path={Path}, MaxMatches={Max}", fullPath, maxMatches);
        }
        return result;
    }

    /// <summary>
    /// 跨文件搜索。在此之前工具面只有单文件的 SearchInFileAsync，模型要在代码库里定位一个符号
    /// 只能「递归列目录 → 逐文件调用」，N 次往返 + N 份结果进上下文，或者退回终端跑 grep。
    ///
    /// 三重边界把一次搜索的代价钉死：扫描文件数、每文件命中数、总命中数。
    /// 二进制、超限、越权文件一律跳过而不是让整次搜索失败——半个结果远好过一个异常。
    /// </summary>
    public async Task<DirectorySearchResult> SearchInDirectoryAsync(
        string absolutePath,
        string pattern,
        DirectorySearchOptions options,
        CancellationToken cancellationToken = default)
    {
        var rootPath = Path.GetFullPath(ExpandPath(absolutePath));
        _logger.Debug("FileSystem SearchInDirectory: Root={Root}, Pattern={Pattern}", rootPath, pattern);
        ValidatePathAndSecurity(rootPath, false, true);

        var result = new DirectorySearchResult();
        if (!Directory.Exists(rootPath))
        {
            result.Warnings.Add($"Directory not found: {rootPath}");
            return result;
        }

        // 用户提供的正则可能灾难性回溯（如 (a+)+$）。没有超时的话一次搜索能把 UI 线程池拖死，
        // 所以这里给引擎一个硬时限，超时按「该行不匹配」处理并在结果里说明。
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            result.Warnings.Add($"Invalid regular expression: {ex.Message}");
            return result;
        }

        var ignoreCase = !OperatingSystem.IsLinux();
        var compiledPatterns = PathGlobMatcher.CompileCommaSeparated(options.FilePattern, ignoreCase);
        var contextLines = Math.Clamp(options.ContextLines, 0, 20);
        var maxPerFile = Math.Clamp(options.MaxMatchesPerFile, 1, 50);
        var maxTotal = Math.Clamp(options.MaxTotalMatches, 1, 500);
        var maxFiles = Math.Clamp(options.MaxFilesScanned, 1, 20_000);
        var maxDirectories = Math.Clamp(options.MaxDirectoriesVisited, 1, HardMaxDirectoriesVisited);
        var maxDuration = ClampTraversalDuration(options.MaxDuration);
        var traversalPolicy = GetReadTraversalPolicy();

        return await Task.Run(() => SearchInDirectoryCoreAsync(
            rootPath,
            regex,
            compiledPatterns,
            options.Recursive,
            options.IncludeGeneratedDirectories,
            options.OutputMode,
            contextLines,
            maxPerFile,
            maxTotal,
            maxFiles,
            maxDirectories,
            maxDuration,
            traversalPolicy,
            cancellationToken), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<DirectorySearchResult> SearchInDirectoryCoreAsync(
        string rootPath,
        Regex regex,
        IReadOnlyList<PathGlobMatcher.CompiledPattern> filePatterns,
        bool recursive,
        bool includeGenerated,
        DirectorySearchOutputMode outputMode,
        int contextLines,
        int maxPerFile,
        int maxTotal,
        int maxFiles,
        int maxDirectories,
        TimeSpan maxDuration,
        ReadTraversalPolicy traversalPolicy,
        CancellationToken cancellationToken)
    {
        var result = new DirectorySearchResult();
        var regexTimeouts = 0;
        var ignoreCase = !OperatingSystem.IsLinux();
        var hasPathGlob = filePatterns.Any(p => p.IsPathGlob);
        var stopwatch = Stopwatch.StartNew();

        var gitIgnore = includeGenerated ? null : GitIgnoreMatcher.Create(rootPath, ignoreCase);
        var skippedDirsSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 使用按层广度优先（BFS Queue）代替深度优先（DFS Stack）：
        // 优先扫完所有浅层兄弟目录（如 Services/、Views/、ViewModels/），避免被单个深层大子树吸干 maxFiles 预算。
        var queue = new Queue<string>();
        queue.Enqueue(rootPath);
        var visitedRealDirs = CreateVisitedRealDirectorySet(rootPath, traversalPolicy);

        try
        {
            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (result.FilesScanned >= maxFiles)
                {
                    result.Truncated = true;
                    result.Warnings.Add($"Stopped after scanning {maxFiles} files. Narrow the search with filePattern or a deeper starting path.");
                    break;
                }
                if (HasReachedMatchCap(result, outputMode, maxTotal))
                {
                    result.Truncated = true;
                    result.Warnings.Add(outputMode == DirectorySearchOutputMode.Content
                        ? $"Stopped at {maxTotal} total matches. Refine the pattern or use outputMode='files_with_matches' to see all matched files."
                        : $"Stopped at {maxTotal} matched files. Refine the pattern or narrow path to see the rest.");
                    break;
                }
                if (stopwatch.Elapsed >= maxDuration)
                {
                    result.Truncated = true;
                    result.Warnings.Add(
                        $"Stopped after reaching the {FormatDurationLimit(maxDuration)} directory search time limit (visited {result.DirectoriesVisited} directories, scanned {result.FilesScanned} files). Narrow 'path' or set recursive=false.");
                    break;
                }
                if (result.DirectoriesVisited >= maxDirectories)
                {
                    result.Truncated = true;
                    result.Warnings.Add(
                        $"Stopped after visiting {maxDirectories} directories (scanned {result.FilesScanned} files). Narrow 'path', start deeper, or set recursive=false.");
                    break;
                }

                var current = queue.Dequeue();
                result.DirectoriesVisited++;

                var dirIgnoreRules = gitIgnore?.GetEffectiveRulesForDirectory(current);
                var matchedFiles = new List<string>();
                var childDirectories = recursive ? new List<string>() : null;
                var stoppedByDuration = false;
                var entryTick = 0;

                try
                {
                    var enumerable = new System.IO.Enumeration.FileSystemEnumerable<SearchDirectoryEntry>(
                        current,
                        static (ref System.IO.Enumeration.FileSystemEntry entry) => new SearchDirectoryEntry(
                            entry.FileName.ToString(),
                            entry.ToFullPath(),
                            entry.IsDirectory,
                            (entry.Attributes & FileAttributes.ReparsePoint) != 0),
                        NonRecursiveEnumerationOptions)
                    {
                        ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) =>
                        {
                            var isReparse = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                            if (isReparse) return true;
                            if (entry.IsDirectory) return recursive;
                            if (filePatterns.Count == 0 || hasPathGlob) return true;
                            var name = entry.FileName.ToString();
                            return PathGlobMatcher.MatchesAny(filePatterns, name, name, ignoreCase);
                        }
                    };

                    foreach (var entry in enumerable)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if ((++entryTick & 63) == 0 && stopwatch.Elapsed >= maxDuration)
                        {
                            result.Truncated = true;
                            result.Warnings.Add(
                                $"Stopped after reaching the {FormatDurationLimit(maxDuration)} directory search time limit (visited {result.DirectoriesVisited} directories, scanned {result.FilesScanned} files). Narrow 'path' or set recursive=false.");
                            stoppedByDuration = true;
                            break;
                        }

                        var isDir = entry.IsDirectory || (entry.IsReparsePoint && Directory.Exists(entry.FullPath));
                        if (isDir)
                        {
                            if (childDirectories == null) continue;
                            if (!includeGenerated && (IsSkippedSearchSubdirectory(entry.Name) || (dirIgnoreRules is { Count: > 0 } && gitIgnore!.IsEntryIgnored(dirIgnoreRules, entry.FullPath, isDirectory: true))))
                            {
                                RecordSkippedIgnoredDir(rootPath, entry.FullPath, skippedDirsSeen, result.SkippedIgnoredDirectories);
                                continue;
                            }
                            if (!CanDescendDirectory(entry.FullPath, entry.IsReparsePoint, traversalPolicy, visitedRealDirs)) continue;
                            childDirectories.Add(entry.FullPath);
                        }
                        else
                        {
                            if (!includeGenerated && dirIgnoreRules is { Count: > 0 } && gitIgnore!.IsEntryIgnored(dirIgnoreRules, entry.FullPath, isDirectory: false))
                            {
                                result.FilesSkipped++;
                                continue;
                            }
                            if (filePatterns.Count > 0 && (hasPathGlob || entry.IsReparsePoint))
                            {
                                var rel = hasPathGlob ? Path.GetRelativePath(rootPath, entry.FullPath).Replace('\\', '/') : entry.Name;
                                if (!PathGlobMatcher.MatchesAny(filePatterns, rel, entry.Name, ignoreCase))
                                    continue;
                            }
                            matchedFiles.Add(entry.FullPath);
                        }
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    continue;
                }

                if (stoppedByDuration) break;

                matchedFiles.Sort(StringComparer.Ordinal);
                var stoppedByLimit = false;

                foreach (var file in matchedFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (stopwatch.Elapsed >= maxDuration)
                    {
                        result.Truncated = true;
                        result.Warnings.Add(
                            $"Stopped after reaching the {FormatDurationLimit(maxDuration)} directory search time limit (visited {result.DirectoriesVisited} directories, scanned {result.FilesScanned} files). Narrow 'path' or set recursive=false.");
                        stoppedByLimit = true;
                        break;
                    }
                    if (result.FilesScanned >= maxFiles)
                    {
                        result.Truncated = true;
                        result.Warnings.Add($"Stopped after scanning {maxFiles} files. Narrow the search with filePattern or a deeper starting path.");
                        stoppedByLimit = true;
                        break;
                    }
                    if (HasReachedMatchCap(result, outputMode, maxTotal))
                    {
                        result.Truncated = true;
                        result.Warnings.Add(outputMode == DirectorySearchOutputMode.Content
                            ? $"Stopped at {maxTotal} total matches. Refine the pattern or use outputMode='files_with_matches' to see all matched files."
                            : $"Stopped at {maxTotal} matched files. Refine the pattern or narrow path to see the rest.");
                        stoppedByLimit = true;
                        break;
                    }

                    // 先做零成本的扩展名判定：已知的二进制/媒体文件根本不会被打开，
                    // 也就不必为它们付一次完整的安全校验（每次都要解析软链、展开黑名单目录）。
                    if (BinaryExtensions.Contains(Path.GetExtension(file)))
                    {
                        result.FilesSkipped++;
                        continue;
                    }

                    // 每个文件都独立过安全策略：黑名单目录/扩展名、体积配额、软链逃逸。
                    // 单个文件被拒不该让整次搜索失败，计入 FilesSkipped 即可。
                    try
                    {
                        ValidatePathAndSecurity(file, false);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
                    {
                        result.FilesSkipped++;
                        continue;
                    }

                    // 绝不打开 FIFO 管道、Unix 域套接字、字符/块设备等非普通文件：
                    // Linux 上对 FIFO 调用阻塞 openat 会永久卡在内核 wait_for_partner 且无视 CancellationToken。
                    if (PosixFileTypeProbe.IsNonRegularSpecialFile(file, out _))
                    {
                        result.FilesSkipped++;
                        continue;
                    }

                    // 校验通过后才允许打开文件探测内容。
                    if (await HasBinaryContentAsync(file, cancellationToken).ConfigureAwait(false))
                    {
                        result.FilesSkipped++;
                        continue;
                    }

                    FileSearchGroup? group = null;
                    try
                    {
                        group = await SearchOneFileAsync(file, regex, outputMode, contextLines, maxPerFile, cancellationToken,
                            () => regexTimeouts++).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug(ex, "FileSystem SearchInDirectory skipped an unreadable file: {Path}", file);
                        result.FilesSkipped++;
                        continue;
                    }

                    result.FilesScanned++;

                    if (group is null) continue;

                    result.Files.Add(group);
                    result.TotalMatches += group.TotalMatches;
                }

                if (stoppedByLimit || !recursive) break;

                if (childDirectories != null && childDirectories.Count > 0)
                {
                    childDirectories.Sort(StringComparer.Ordinal);
                    foreach (var child in childDirectories)
                    {
                        queue.Enqueue(child);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (result.FilesScanned > 0 || result.TotalMatches > 0)
            {
                result.Truncated = true;
                if (regexTimeouts > 0)
                {
                    result.Warnings.Add(
                        $"The regular expression timed out on {regexTimeouts} line(s); those lines were treated as non-matching. Simplify the pattern.");
                }
                result.Warnings.Add(
                    $"Search was interrupted by user after scanning {result.FilesScanned} file(s) across {result.DirectoriesVisited} director(ies); partial matches are preserved.");
                throw new DirectorySearchCancelledException(result, cancellationToken);
            }
            throw;
        }

        if (regexTimeouts > 0)
        {
            result.Warnings.Add(
                $"The regular expression timed out on {regexTimeouts} line(s); those lines were treated as non-matching. Simplify the pattern.");
        }

        _logger.Information(
            "FileSystem SearchInDirectory finished: Root={Root}, Dirs={Dirs}, Scanned={Scanned}, Skipped={Skipped}, Files={Files}, Matches={Matches}, Truncated={Truncated}",
            rootPath, result.DirectoriesVisited, result.FilesScanned, result.FilesSkipped, result.Files.Count, result.TotalMatches, result.Truncated);
        return result;
    }

    private static bool HasReachedMatchCap(DirectorySearchResult result, DirectorySearchOutputMode outputMode, int maxTotal)
        => outputMode == DirectorySearchOutputMode.Content
            ? result.TotalMatches >= maxTotal
            : result.Files.Count >= maxTotal;

    private static void RecordSkippedIgnoredDir(
        string rootPath,
        string dirPath,
        HashSet<string> seen,
        List<string> target)
    {
        if (target.Count >= 20) return;
        var rel = Path.GetRelativePath(rootPath, dirPath).Replace('\\', '/');
        if (string.IsNullOrEmpty(rel) || rel == ".") return;
        if (seen.Add(rel))
            target.Add(rel);
    }

    private static async Task<FileSearchGroup?> SearchOneFileAsync(
        string path,
        Regex regex,
        DirectorySearchOutputMode outputMode,
        int contextLines,
        int maxPerFile,
        CancellationToken cancellationToken,
        Action onRegexTimeout)
    {
        // 逐行流式读取 + 环形缓冲保留前文：整份文件绝不进内存，
        // 因此对几百 MB 的日志做搜索也只是常数级内存开销。
        var collectContent = outputMode == DirectorySearchOutputMode.Content;
        var firstMatchOnly = outputMode == DirectorySearchOutputMode.FilesWithMatches;
        var before = collectContent && contextLines > 0 ? new Queue<string>(contextLines + 1) : null;
        var pendingAfter = collectContent && contextLines > 0 ? new List<(FileSearchMatch Match, List<string> Lines)>() : null;
        FileSearchGroup? group = null;

        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lineNumber = 0;
        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) != null)
        {
            lineNumber++;

            if (pendingAfter != null)
            {
                for (int i = pendingAfter.Count - 1; i >= 0; i--)
                {
                    pendingAfter[i].Lines.Add(line);
                    if (pendingAfter[i].Lines.Count >= contextLines)
                    {
                        pendingAfter[i].Match.ContextAfter = string.Join("\n", pendingAfter[i].Lines);
                        pendingAfter.RemoveAt(i);
                    }
                }
            }

            bool matched;
            try
            {
                matched = regex.IsMatch(line);
            }
            catch (RegexMatchTimeoutException)
            {
                onRegexTimeout();
                matched = false;
            }

            if (matched)
            {
                group ??= new FileSearchGroup { Path = path };
                group.TotalMatches++;
                if (firstMatchOnly)
                {
                    return group;
                }
                if (collectContent && group.Matches.Count < maxPerFile)
                {
                    var match = new FileSearchMatch
                    {
                        LineNumber = lineNumber,
                        Content = line,
                        ContextBefore = before != null ? string.Join("\n", before) : string.Empty
                    };
                    group.Matches.Add(match);
                    if (pendingAfter != null) pendingAfter.Add((match, new List<string>()));
                }
            }

            if (before != null)
            {
                before.Enqueue(line);
                while (before.Count > contextLines) before.Dequeue();
            }
        }

        if (pendingAfter != null)
        {
            foreach (var (match, lines) in pendingAfter)
            {
                match.ContextAfter = string.Join("\n", lines);
            }
        }

        return group;
    }

    /// <summary>已知的二进制/压缩/媒体扩展名，直接跳过，不必读首块探测。</summary>
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".so", ".dylib", ".bin", ".obj", ".o", ".a", ".lib", ".pdb", ".class", ".jar",
        ".zip", ".gz", ".tar", ".7z", ".rar", ".bz2", ".xz",
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".tiff", ".svgz",
        ".mp3", ".mp4", ".wav", ".avi", ".mov", ".mkv", ".flac", ".ogg", ".webm",
        ".pdf", ".doc", ".docx", ".ppt", ".pptx", ".xls", ".xlsx", ".odt", ".ods",
        ".ttf", ".otf", ".woff", ".woff2", ".eot",
        ".db", ".sqlite", ".sqlite3", ".pyc", ".wasm"
    };

    private const int DefaultMaxDirectoriesVisited = 5_000;
    private const int HardMaxDirectoriesVisited = 20_000;
    private static readonly TimeSpan DefaultDirectoryTraversalDuration = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MinDirectoryTraversalDuration = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MaxDirectoryTraversalDuration = TimeSpan.FromSeconds(60);

    private static readonly EnumerationOptions NonRecursiveEnumerationOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0
    };

    private static readonly HashSet<string> SkippedSearchDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".Trash",
        "$RECYCLE.BIN",
        "System Volume Information"
    };

    private static readonly string[] SkippedBundleDirectorySuffixes =
    [
        ".photoslibrary",
        ".photolibrary",
        ".musiclibrary",
        ".tvlibrary",
        ".aplibrary",
        ".app",
        ".framework",
        ".xcarchive",
        ".xcframework",
        ".kext",
        ".appex"
    ];

    private readonly record struct ReadTraversalPolicy(
        bool FollowSymlinks,
        IReadOnlyList<string> BlockedDirectories,
        StringComparison Comparison);

    private readonly record struct SearchDirectoryEntry(
        string Name,
        string FullPath,
        bool IsDirectory,
        bool IsReparsePoint);

    private readonly record struct ScannedEntry(
        string Name,
        string FullPath,
        bool IsDirectory,
        bool IsReparsePoint,
        long Length,
        DateTime LastModified);

    private ReadTraversalPolicy GetReadTraversalPolicy()
    {
        var policy = _configService.Load().FileSystemPolicy;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var platform = OperatingSystem.IsWindows()
            ? policy.Platforms.Windows
            : (OperatingSystem.IsMacOS() ? policy.Platforms.MacOS : policy.Platforms.Linux);
        var blockedDirs = platform.ReadAccess.BlockedDirectories
            .Select(dir => Path.GetFullPath(ExpandPath(dir)))
            .ToList();
        return new ReadTraversalPolicy(policy.Global.FollowSymlinks, blockedDirs, comparison);
    }

    private static HashSet<string>? CreateVisitedRealDirectorySet(string rootPath, ReadTraversalPolicy policy)
    {
        if (!policy.FollowSymlinks) return null;
        var comparer = policy.Comparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var visited = new HashSet<string>(comparer);
        if (TryResolveFully(rootPath, out var realRoot)) visited.Add(realRoot);
        return visited;
    }

    private static bool CanDescendDirectory(
        string directoryPath,
        bool isReparsePoint,
        ReadTraversalPolicy policy,
        HashSet<string>? visitedRealDirs)
    {
        if (IsBlockedDirectory(directoryPath, policy.BlockedDirectories, policy.Comparison))
            return false;

        if (!isReparsePoint)
            return true;

        if (!policy.FollowSymlinks)
            return false;

        if (!TryResolveFully(directoryPath, out var realPath))
            return false;

        if (IsBlockedDirectory(realPath, policy.BlockedDirectories, policy.Comparison))
            return false;

        return visitedRealDirs == null || visitedRealDirs.Add(realPath);
    }

    private static bool IsBlockedDirectory(
        string directoryPath,
        IReadOnlyList<string> blockedDirectories,
        StringComparison comparison)
    {
        for (var i = 0; i < blockedDirectories.Count; i++)
        {
            if (IsSameOrUnder(directoryPath, blockedDirectories[i], comparison))
                return true;
        }
        return false;
    }

    internal static bool IsSkippedSearchSubdirectory(string directoryName)
    {
        if (string.IsNullOrEmpty(directoryName)) return false;
        if (GeneratedDirectories.IsGenerated(directoryName)) return true;
        if (SkippedSearchDirectoryNames.Contains(directoryName)) return true;
        foreach (var suffix in SkippedBundleDirectorySuffixes)
        {
            if (directoryName.Length > suffix.Length
                && directoryName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static TimeSpan ClampTraversalDuration(TimeSpan requested)
    {
        if (requested <= TimeSpan.Zero) return DefaultDirectoryTraversalDuration;
        if (requested < MinDirectoryTraversalDuration) return MinDirectoryTraversalDuration;
        if (requested > MaxDirectoryTraversalDuration) return MaxDirectoryTraversalDuration;
        return requested;
    }

    private static string FormatDurationLimit(TimeSpan duration)
        => duration.TotalSeconds >= 1
            ? $"{duration.TotalSeconds:0.#}s"
            : $"{(int)duration.TotalMilliseconds}ms";

    /// <summary>读首 4 KB 探 NUL 字节判定二进制（UTF-16 文本除外）。调用前路径必须已过安全校验。</summary>
    private static async Task<bool> HasBinaryContentAsync(string path, CancellationToken cancellationToken)
    {
        if (PosixFileTypeProbe.IsNonRegularSpecialFile(path, out _))
            return true;

        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
            var buffer = new byte[4096];
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0) return false;

            // UTF-16 BOM：正文里 NUL 字节是正常的，按文本处理。
            if (read >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF)))
                return false;

            for (int i = 0; i < read; i++)
            {
                if (buffer[i] == 0) return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return true;
        }
    }

    public async Task<DocumentOutline> GetDocumentOutlineAsync(string absolutePath)
    {
        var fullPath = Path.GetFullPath(ExpandPath(absolutePath));
        _logger.Debug("FileSystem GetDocumentOutline: Path={Path}", fullPath);
        ValidatePathAndSecurity(fullPath, false);
        if (!File.Exists(fullPath)) return new DocumentOutline();
        EnsureRegularFile(fullPath, "inspect");
        return await DocumentOutlineExtractor.ExtractLocalAsync(fullPath);
    }

    private static void EnsureRegularFile(string fullPath, string operation)
    {
        if (PosixFileTypeProbe.IsNonRegularSpecialFile(fullPath, out var kind))
        {
            throw new InvalidOperationException(
                $"Cannot {operation} non-regular file ({PosixFileTypeProbe.DescribeKind(kind)}): '{fullPath}'. Only regular files are supported.");
        }
    }

    private static void EnsureNotSpecialFile(string fullPath, string operation)
    {
        if (PosixFileTypeProbe.IsNonRegularSpecialFile(fullPath, out var kind, followSymlinks: true)
            || PosixFileTypeProbe.IsNonRegularSpecialFile(fullPath, out kind, followSymlinks: false))
        {
            throw new InvalidOperationException(
                $"Cannot {operation} non-regular file ({PosixFileTypeProbe.DescribeKind(kind)}): '{fullPath}'. Only regular files are supported.");
        }
    }

    private string GetMimeType(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".md" or ".markdown" or ".mdx" => "text/markdown",
            ".cs" => "text/x-csharp",
            ".json" or ".jsonc" => "application/json",
            ".yaml" or ".yml" => "application/yaml",
            ".py" or ".pyi" => "text/x-python",
            ".js" or ".jsx" or ".mjs" or ".cjs" => "text/javascript",
            ".ts" or ".tsx" => "text/typescript",
            ".html" or ".htm" => "text/html",
            ".xml" or ".xaml" or ".axaml" => "application/xml",
            ".pdf" => "application/pdf",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            _ => "text/plain"
        };
    }

    public string GetAbsoluteSecurePath(string path, bool enforceReadSizeLimit = true)
    {
        var fullPath = Path.GetFullPath(ExpandPath(path));
        ValidatePathAndSecurity(fullPath, false, enforceSizeLimit: enforceReadSizeLimit);
        return fullPath;
    }

    public string GetAbsoluteSecureDirectoryPath(string path)
    {
        var fullPath = Path.GetFullPath(ExpandPath(path));
        ValidatePathAndSecurity(fullPath, false, isDirectoryOperation: true, enforceSizeLimit: false);
        return fullPath;
    }

    public string GetAbsoluteSecureWritePath(string path, long estimatedSizeBytes = 0)
    {
        var fullPath = Path.GetFullPath(ExpandPath(path));
        ValidatePathAndSecurity(fullPath, true, dataSize: estimatedSizeBytes);
        return fullPath;
    }

    private static async Task<(long CharCount, long LineCount, string Encoding)> ScanTextStatisticsAsync(string fullPath)
    {
        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 16 * 1024, useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 16 * 1024, leaveOpen: false);
        var buffer = new char[16 * 1024];
        long charCount = 0;
        long newlineCount = 0;
        var sawAny = false;
        var lastWasCarriageReturn = false;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length))) > 0)
        {
            sawAny = true;
            charCount += read;
            for (var i = 0; i < read; i++)
            {
                var ch = buffer[i];
                if (ch == '\n')
                {
                    if (!lastWasCarriageReturn) newlineCount++;
                    lastWasCarriageReturn = false;
                }
                else if (ch == '\r')
                {
                    newlineCount++;
                    lastWasCarriageReturn = true;
                }
                else
                {
                    lastWasCarriageReturn = false;
                }
            }
        }

        return (charCount, sawAny ? newlineCount + 1 : 0, reader.CurrentEncoding.WebName);
    }

    private static async Task<string> DetectEncodingFromBomAsync(string fullPath)
    {
        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4, useAsync: true);
        var bytes = new byte[4];
        var read = await stream.ReadAsync(bytes.AsMemory(0, bytes.Length));
        if (read >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF) return "utf-32BE";
        if (read >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00) return "utf-32";
        if (read >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return "utf-8";
        if (read >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return "utf-16BE";
        if (read >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return "utf-16";
        return "utf-8";
    }
}
