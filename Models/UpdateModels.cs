using System;
using System.Collections.Generic;

namespace Athena.UI.Models;

public sealed class UpdateCheckResult
{
    public bool IsSuccess { get; init; }
    public bool IsUpdateAvailable { get; init; }
    public string CurrentVersion { get; init; } = string.Empty;
    public string LatestVersion { get; init; } = string.Empty;
    public string ReleaseTag { get; init; } = string.Empty;
    public DateTimeOffset? PublishedAt { get; init; }
    public string ReleaseNotes { get; init; } = string.Empty;
    public string ReleaseNotesUrl { get; init; } = string.Empty;
    public string ManifestDownloadUrl { get; init; } = string.Empty;
    public string ManifestSignatureUrl { get; init; } = string.Empty;
    public string SourceName { get; init; } = string.Empty;
    public bool IsIncrementalUpdate { get; init; }
    public bool IsFileDeltaUpdate { get; init; }
    public int? DeltaChangedFileCount { get; init; }
    public int? DeltaTotalFileCount { get; init; }
    public long? DownloadBytes { get; init; }
    public UpdateManifest? Manifest { get; init; }
    internal UpdateFileIndex? AppFileIndex { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
}

public sealed class UpdateApplyResult
{
    public bool IsSuccess { get; init; }
    public bool IsPermissionDenied { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
}

public enum UpdateProgressStage
{
    Preparing,
    DownloadingManifest,
    DownloadingPackage,
    VerifyingPackage,
    ExtractingPackage,
    LaunchingUpdater
}

public sealed class UpdateProgressInfo
{
    public UpdateProgressStage Stage { get; init; }
    public double? Progress { get; init; }
    public string ItemName { get; init; } = string.Empty;
    public long? BytesReceived { get; init; }
    public long? TotalBytes { get; init; }
}

public sealed class UpdateManifest
{
    public int SchemaVersion { get; init; }
    public string Version { get; init; } = string.Empty;
    public string Tag { get; init; } = string.Empty;
    public DateTimeOffset? PublishedAt { get; init; }
    public string ReleaseNotes { get; init; } = string.Empty;
    public string ReleaseNotesUrl { get; init; } = string.Empty;
    public Dictionary<string, UpdatePackageEntry> Packages { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> PreservePaths { get; init; } = new();
}

public sealed class UpdateArchiveArtifact
{
    public string Url { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public long? Size { get; init; }
    public string ArchiveType { get; init; } = string.Empty;
}

public sealed class UpdateRuntimeArtifact
{
    public string Version { get; init; } = string.Empty;
    public string Stamp { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public long? Size { get; init; }
    public string ArchiveType { get; init; } = string.Empty;
}

public sealed class UpdatePackageEntry
{
    public string Url { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public long? Size { get; init; }
    public string ArchiveType { get; init; } = string.Empty;
    public string EntryExecutable { get; init; } = string.Empty;
    public UpdateArchiveArtifact? App { get; init; }
    public UpdateArchiveArtifact? AppIndex { get; init; }
    public UpdateRuntimeArtifact? Runtime { get; init; }
}

public sealed class UpdateFileIndex
{
    public int Format { get; init; }
    public string Archive { get; init; } = string.Empty;
    public string ArchiveSha256 { get; init; } = string.Empty;
    public long ArchiveSize { get; init; }
    public List<UpdateFileIndexEntry> Files { get; init; } = new();
}

public sealed class UpdateFileIndexEntry
{
    public string Path { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public long Size { get; init; }
    public long Offset { get; init; }
    public long CompressedSize { get; init; }
    public int Method { get; init; }
    public int Mode { get; init; }
}

public sealed class UpdateSession
{
    public int MainProcessId { get; init; }
    public string InstallDirectory { get; init; } = string.Empty;
    public string StagingDirectory { get; init; } = string.Empty;
    public string EntryExecutable { get; init; } = string.Empty;

    /// <summary>
    /// 本次要装上的版本号，供更新器同步写回 macOS .app 的 Info.plist。
    /// </summary>
    /// <remarks>
    /// 会话由<em>旧</em>版应用写出，更新器却来自<em>新</em>下载的包，所以新更新器一定会读到
    /// 不带本字段的旧会话。更新器必须能从缺省值继续，不能因此中断更新。
    /// </remarks>
    public string Version { get; init; } = string.Empty;

    /// <summary>
    /// 为 true 时表示本次更新包含新的 BrowserRuntime，更新器应先清理旧运行时再写入新运行时
    /// （在 macOS .app 包中同步更新 Contents/Frameworks）。为 false 时表示增量更新，保留本地 BrowserRuntime。
    /// </summary>
    public bool ReplaceBrowserRuntime { get; init; }

    public List<string> PreservePaths { get; init; } = new();

    public bool IsDeltaStaging { get; init; }

    public List<string> DeleteRelativePaths { get; init; } = new();

    public List<string> InstalledRelativePaths { get; init; } = new();
}
