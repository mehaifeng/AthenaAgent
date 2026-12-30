using Athena.UI.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.Interfaces;

/// <summary>
/// 本地系统文件服务，提供面向本机文件系统的读写能力（受白名单保护）
/// </summary>
public interface IFileSystemService
{
    Task<string?> ReadFileAsync(string absolutePath, int? startLine = null, int? endLine = null, string? sectionTitle = null, int? chunkIndex = null, bool includeLineNumbers = false);
    Task<bool> WriteFileAsync(string absolutePath, string content);
    Task<FileUpdateResult> ModifyFileAsync(string absolutePath, IReadOnlyList<TextEditOperation> edits, bool fuzzyMatch = true, bool replaceAll = false);
    Task<bool> DeleteFileAsync(string absolutePath, bool recursive = false);
    Task<bool> MoveFileAsync(string sourcePath, string destinationPath);
    Task<bool> CopyFileAsync(string sourcePath, string destinationPath, bool overwrite = false);
    Task<DirectoryCreateOutcome> CreateDirectoryAsync(string absolutePath);
    Task<DirectoryListResult> ListDirectoryAsync(string absolutePath, bool recursive = false, string? filter = null, CancellationToken cancellationToken = default);
    Task<DirectoryListResult> ListDirectoryAsync(string absolutePath, bool recursive, string? filter, int? maxDepth, bool includeIgnoredDirectories, CancellationToken cancellationToken = default)
        => ListDirectoryAsync(absolutePath, recursive, filter, cancellationToken);
    Task<FileMetadata?> GetFileInfoAsync(string absolutePath, bool includeTextStatistics = false);
    Task<FileSearchResult> SearchInFileAsync(string absolutePath, string pattern, int contextLines = 3, int maxMatches = 10);
    Task<DirectorySearchResult> SearchInDirectoryAsync(string absolutePath, string pattern, DirectorySearchOptions options, CancellationToken cancellationToken = default);
    Task<DocumentOutline> GetDocumentOutlineAsync(string absolutePath);
    string GetAbsoluteSecurePath(string path, bool enforceReadSizeLimit = true);
    string GetAbsoluteSecureDirectoryPath(string path) => GetAbsoluteSecurePath(path, enforceReadSizeLimit: false);
    string GetAbsoluteSecureWritePath(string path, long estimatedSizeBytes = 0);
}

public class FileSystemEntry
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string Type { get; set; } = "File"; // "File" or "Directory"
    public long SizeBytes { get; set; }
    public DateTime LastModified { get; set; }
}

/// <summary>有界目录列举结果，保留截断状态、原因与已遍历目录数，避免大目录静默不完整。</summary>
public class DirectoryListResult
{
    public List<FileSystemEntry> Entries { get; set; } = new();
    public bool Truncated { get; set; }
    public string? TruncationReason { get; set; }
    public int DirectoriesVisited { get; set; }
    public int? MaxDepthApplied { get; set; }
    public List<string> SkippedIgnoredDirectories { get; set; } = new();
}

public class FileMetadata
{
    public long? LineCount { get; set; }
    public long? CharCount { get; set; }
    public long SizeBytes { get; set; }
    public string Encoding { get; set; } = "utf-8";
    public DateTime LastModified { get; set; }
    public string MimeType { get; set; } = "text/plain";
    public int ChunkCount { get; set; }
}

public class FileSearchResult
{
    public List<FileSearchMatch> Matches { get; set; } = new();
    public int TotalMatches { get; set; }
}

public class FileSearchMatch
{
    public int LineNumber { get; set; }
    public string Content { get; set; } = string.Empty;
    public string ContextBefore { get; set; } = string.Empty;
    public string ContextAfter { get; set; } = string.Empty;
}

/// <summary>
/// 建目录的结果。刻意不用 bool：目录已存在既不是「成功创建」也不是「失败」，
/// 而把两者压进一个 bool 正是让模型陷入无限重试的原因——它拿到一个失败，
/// 却无从判断该改参数还是该继续往下走。
/// 真正的失败（权限、路径非法）由 Directory.CreateDirectory 抛异常表达。
/// </summary>
public enum DirectoryCreateOutcome
{
    Created,
    AlreadyExisted
}

/// <summary>跨文件搜索输出模式：content（完整行与上下文）、files_with_matches（仅命中路径）、count（每文件命中计数）。</summary>
public enum DirectorySearchOutputMode
{
    Content = 0,
    FilesWithMatches = 1,
    Count = 2
}

/// <summary>跨文件搜索的边界参数。每一项都是硬上限，用来把一次搜索的代价钉死。</summary>
public class DirectorySearchOptions
{
    /// <summary>逗号分隔的文件名或路径通配（如 "*.cs,*.axaml" 或 "Services/**/*.cs"）。为空表示全部文本文件。</summary>
    public string? FilePattern { get; set; }
    public bool Recursive { get; set; } = true;
    public int ContextLines { get; set; } = 2;
    public int MaxMatchesPerFile { get; set; } = 5;
    public int MaxTotalMatches { get; set; } = 100;
    public int MaxFilesScanned { get; set; } = 2000;

    /// <summary>最多遍历的目录数（与 MaxFilesScanned 互补，防止无命中大目录树扫穿整盘）。</summary>
    public int MaxDirectoriesVisited { get; set; } = 5_000;

    /// <summary>单次目录搜索的墙钟时长上限，超时后返回已收集结果并标记截断。</summary>
    public TimeSpan MaxDuration { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>是否搜索 bin/obj/node_modules/.git 以及 .gitignore/.ignore 忽略的目录与文件。</summary>
    public bool IncludeGeneratedDirectories { get; set; }

    /// <summary>输出粒度：Content（默认）返回带上下文行；FilesWithMatches 仅返回命中路径；Count 返回每文件命中计数。</summary>
    public DirectorySearchOutputMode OutputMode { get; set; } = DirectorySearchOutputMode.Content;
}

public class DirectorySearchResult
{
    public List<FileSearchGroup> Files { get; set; } = new();
    public int TotalMatches { get; set; }
    public int FilesScanned { get; set; }
    public int FilesSkipped { get; set; }
    public int DirectoriesVisited { get; set; }
    public bool Truncated { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<string> SkippedIgnoredDirectories { get; set; } = new();
}

/// <summary>
/// 目录搜索被用户中断时抛出的取消异常，携带中断前已扫描文件数与部分命中结果，
/// 在保持标准 <see cref="OperationCanceledException"/> 契约的同时不丢弃已查到的搜索结果。
/// </summary>
public sealed class DirectorySearchCancelledException(DirectorySearchResult partialResult, CancellationToken cancellationToken)
    : OperationCanceledException("Directory search was cancelled.", cancellationToken)
{
    public DirectorySearchResult PartialResult { get; } = partialResult ?? throw new ArgumentNullException(nameof(partialResult));
}

/// <summary>某一个文件内的命中集合。按文件聚合，避免上千条散装命中淹没结果。</summary>
public class FileSearchGroup
{
    public string Path { get; set; } = string.Empty;
    public int TotalMatches { get; set; }
    public List<FileSearchMatch> Matches { get; set; } = new();
}

public class DocumentOutline
{
    public string OutlineType { get; set; } = "Unknown";
    public string Format { get; set; } = string.Empty;
    public string Source { get; set; } = "local";
    public int? PageCount { get; set; }
    public bool IsPartial { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<OutlineEntry> Entries { get; set; } = new();
}

public class OutlineEntry
{
    public string Title { get; set; } = string.Empty;
    public string Kind { get; set; } = "section";
    public int Level { get; set; } = 1;
    public int? LineNumber { get; set; }
    public int? PageNumber { get; set; }
    public long CharOffset { get; set; }
}
