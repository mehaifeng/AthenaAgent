using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Athena.Updater;

internal sealed class UpdaterSession
{
    public int MainProcessId { get; init; }
    public string InstallDirectory { get; init; } = string.Empty;
    public string StagingDirectory { get; init; } = string.Empty;
    public string EntryExecutable { get; init; } = string.Empty;

    // Absent from sessions written by an app older than this field — the session comes
    // from the installed app, the updater from the downloaded package. StagedPayload
    // covers that case; never treat a missing version as a reason to stop.
    public string Version { get; init; } = string.Empty;

    public bool ReplaceBrowserRuntime { get; init; }

    public List<string>? PreservePaths { get; init; }

    // Present when the new client prepared a file-level HTTP Range delta staging directory.
    public bool IsDeltaStaging { get; init; }

    // Obsolete relative paths to remove from InstallDirectory (strictly validated against PreservePaths).
    public List<string>? DeleteRelativePaths { get; init; }

    // Authoritative managed file list for this version, persisted to .athena-installed-files.json after apply.
    public List<string>? InstalledRelativePaths { get; init; }
}

internal sealed class InstalledFilesManifest
{
    public int Format { get; init; } = 1;
    public string Version { get; init; } = string.Empty;
    public List<string> Files { get; init; } = new();
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, WriteIndented = true)]
[JsonSerializable(typeof(UpdaterSession))]
[JsonSerializable(typeof(InstalledFilesManifest))]
internal sealed partial class UpdaterJsonContext : JsonSerializerContext
{
}

internal static class UpdateApplier
{
    internal const string InstalledFilesManifestName = ".athena-installed-files.json";

    public static void ApplyUpdate(UpdaterSession session)
    {
        Directory.CreateDirectory(session.InstallDirectory);
        var files = new UpdateFileCopier();
        var preserveRoots = new HashSet<string>(
            (session.PreservePaths ?? new List<string>())
            .Select(NormalizeRelativePath)
            .Where(p => !string.IsNullOrWhiteSpace(p)),
            StringComparer.OrdinalIgnoreCase);

        // Defer CefBridge overlay so it ALWAYS applies after ApplyBrowserRuntime (when ReplaceBrowserRuntime=true)
        // and still updates native bridge binaries even when BrowserRuntime is preserved (including sessions
        // written by older 1.13.4 clients that place "BrowserRuntime" in PreservePaths).
        string? deferredCefBridgeDir = null;

        foreach (var entry in new DirectoryInfo(session.StagingDirectory).EnumerateFileSystemInfos())
        {
            var relative = Path.GetRelativePath(session.StagingDirectory, entry.FullName);
            var normalized = NormalizeRelativePath(relative);
            if (entry is DirectoryInfo cefBridgeDir
                && string.Equals(normalized, "CefBridge", StringComparison.OrdinalIgnoreCase))
            {
                deferredCefBridgeDir = cefBridgeDir.FullName;
                continue;
            }

            if (ShouldPreserve(relative, preserveRoots))
            {
                continue;
            }

            if (entry.LinkTarget is { } linkTarget)
            {
                var destinationLink = Path.Combine(session.InstallDirectory, relative);
                CopySymbolicLink(entry is DirectoryInfo, destinationLink, linkTarget);
                continue;
            }

            if (entry is DirectoryInfo sourceDir)
            {
                if (string.Equals(normalized, "BrowserRuntime", StringComparison.OrdinalIgnoreCase))
                {
                    ApplyBrowserRuntime(sourceDir.FullName, session.InstallDirectory, session.ReplaceBrowserRuntime, files);
                    continue;
                }

                var destinationDir = Path.Combine(session.InstallDirectory, relative);
                CopyDirectory(sourceDir.FullName, destinationDir, files);
            }
            else if (entry is FileInfo sourceFile)
            {
                var destinationFile = Path.Combine(session.InstallDirectory, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destinationFile) ?? session.InstallDirectory);
                files.Copy(sourceFile.FullName, destinationFile);
            }
        }

        if (!string.IsNullOrEmpty(deferredCefBridgeDir))
        {
            ApplyCefBridge(deferredCefBridgeDir, session.InstallDirectory, files);
        }

        if (session.DeleteRelativePaths is { Count: > 0 })
        {
            DeleteObsoleteFiles(session.InstallDirectory, session.DeleteRelativePaths, preserveRoots);
        }

        if (session.InstalledRelativePaths is { Count: > 0 })
        {
            WriteInstalledFilesManifest(session.InstallDirectory, session.Version, session.InstalledRelativePaths);
        }
    }

    private static void ApplyCefBridge(
        string stagedBridgeDir,
        string installDirectory,
        UpdateFileCopier files)
    {
        var destinationRuntimeDir = Path.Combine(installDirectory, "BrowserRuntime");
        var bundleRoot = MacAppBundle.ResolveBundleRoot(installDirectory);
        var stagedFrameworksDir = Path.Combine(stagedBridgeDir, "Frameworks");

        if (bundleRoot != null && Directory.Exists(stagedFrameworksDir))
        {
            // Packaged macOS Athena.app keeps Helper .app bundles in Contents/Frameworks/ alongside
            // Chromium Embedded Framework.framework. Swap only each staged helper bundle so CEF stays untouched.
            var targetFrameworksDir = Path.Combine(bundleRoot, "Contents", "Frameworks");
            Directory.CreateDirectory(targetFrameworksDir);
            foreach (var helperSource in new DirectoryInfo(stagedFrameworksDir).EnumerateDirectories("*.app"))
            {
                var targetHelper = Path.Combine(targetFrameworksDir, helperSource.Name);
                ReplaceDirectoryAtomically(helperSource.FullName, targetHelper, files);
            }

            CopyDirectory(
                stagedBridgeDir,
                destinationRuntimeDir,
                files,
                excludedTopLevelNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Frameworks", "Contents" });
            return;
        }

        // Flat install (Linux / Windows / flat macOS): overlay bridge binaries directly into BrowserRuntime/
        // without disturbing libcef.*, locales/, or .cef-stamp.
        CopyDirectory(stagedBridgeDir, destinationRuntimeDir, files);
    }

    private static void ReplaceDirectoryAtomically(
        string sourceDir,
        string targetDir,
        UpdateFileCopier files)
    {
        var parentDir = Path.GetDirectoryName(targetDir)
            ?? throw new InvalidOperationException($"Cannot resolve parent directory for {targetDir}");
        Directory.CreateDirectory(parentDir);
        var name = Path.GetFileName(targetDir);
        var tempDir = Path.Combine(parentDir, $".{name}.new-{Guid.NewGuid():N}");
        var backupDir = Path.Combine(parentDir, $".{name}.old-{Guid.NewGuid():N}");

        CopyDirectory(sourceDir, tempDir, files);
        try
        {
            if (Directory.Exists(targetDir))
            {
                Directory.Move(targetDir, backupDir);
            }

            Directory.Move(tempDir, targetDir);
            if (Directory.Exists(backupDir))
            {
                Directory.Delete(backupDir, recursive: true);
            }
        }
        catch
        {
            if (!Directory.Exists(targetDir) && Directory.Exists(backupDir))
            {
                Directory.Move(backupDir, targetDir);
            }
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
            throw;
        }
    }

    private static void DeleteObsoleteFiles(
        string installDirectory,
        IEnumerable<string> relativePaths,
        HashSet<string> preserveRoots)
    {
        var installRoot = Path.GetFullPath(installDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootWithSep = installRoot + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var raw in relativePaths)
        {
            var normalized = NormalizeRelativePath(raw);
            if (string.IsNullOrWhiteSpace(normalized)
                || normalized.Equals(InstalledFilesManifestName, StringComparison.OrdinalIgnoreCase)
                || normalized.Equals("CefBridge", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("CefBridge/", StringComparison.OrdinalIgnoreCase)
                || Path.IsPathRooted(raw))
            {
                continue;
            }

            if (ShouldPreserve(normalized, preserveRoots))
            {
                continue;
            }

            var candidate = Path.GetFullPath(Path.Combine(installRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(rootWithSep, pathComparison))
            {
                continue;
            }

            try
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                    PruneEmptyParentDirectories(Path.GetDirectoryName(candidate), installRoot, pathComparison);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Warning: could not remove obsolete file '{normalized}': {ex.Message}");
            }
        }
    }

    private static void PruneEmptyParentDirectories(string? directory, string installRoot, StringComparison comparison)
    {
        while (!string.IsNullOrEmpty(directory))
        {
            var full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, installRoot, comparison) || !full.StartsWith(installRoot + Path.DirectorySeparatorChar, comparison))
            {
                break;
            }

            if (!Directory.Exists(full) || Directory.EnumerateFileSystemEntries(full).Any())
            {
                break;
            }

            Directory.Delete(full, recursive: false);
            directory = Path.GetDirectoryName(full);
        }
    }

    private static void WriteInstalledFilesManifest(string installDirectory, string version, List<string> installedPaths)
    {
        try
        {
            var manifest = new InstalledFilesManifest
            {
                Format = 1,
                Version = version ?? string.Empty,
                Files = installedPaths
                    .Select(NormalizeRelativePath)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(p => p, StringComparer.Ordinal)
                    .ToList()
            };
            var dest = Path.Combine(installDirectory, InstalledFilesManifestName);
            var temp = dest + $".tmp-{Guid.NewGuid():N}";
            var json = JsonSerializer.Serialize(manifest, UpdaterJsonContext.Default.InstalledFilesManifest);
            File.WriteAllText(temp, json);
            File.Move(temp, dest, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Warning: could not write {InstalledFilesManifestName}: {ex.Message}");
        }
    }

    private static void ApplyBrowserRuntime(
        string stagedRuntimeDir,
        string installDirectory,
        bool replaceExisting,
        UpdateFileCopier files)
    {
        var destinationRuntimeDir = Path.Combine(installDirectory, "BrowserRuntime");
        var bundleRoot = MacAppBundle.ResolveBundleRoot(installDirectory);
        var stagedFrameworksDir = Path.Combine(stagedRuntimeDir, "Frameworks");

        if (bundleRoot != null && Directory.Exists(stagedFrameworksDir))
        {
            // Packaged macOS Athena.app keeps CEF Framework and Helper .app bundles in Contents/Frameworks/
            // and the thin C ABI bridge + stamp in Contents/MacOS/BrowserRuntime/.
            var contentsDir = Path.Combine(bundleRoot, "Contents");
            var targetFrameworksDir = Path.Combine(contentsDir, "Frameworks");
            var tempFrameworksDir = Path.Combine(contentsDir, $".Frameworks.new-{Guid.NewGuid():N}");
            var backupFrameworksDir = Path.Combine(contentsDir, $".Frameworks.old-{Guid.NewGuid():N}");

            CopyDirectory(stagedFrameworksDir, tempFrameworksDir, files);
            try
            {
                if (Directory.Exists(targetFrameworksDir))
                {
                    Directory.Move(targetFrameworksDir, backupFrameworksDir);
                }

                Directory.Move(tempFrameworksDir, targetFrameworksDir);
                if (Directory.Exists(backupFrameworksDir))
                {
                    Directory.Delete(backupFrameworksDir, recursive: true);
                }
            }
            catch
            {
                if (!Directory.Exists(targetFrameworksDir) && Directory.Exists(backupFrameworksDir))
                {
                    Directory.Move(backupFrameworksDir, targetFrameworksDir);
                }
                if (Directory.Exists(tempFrameworksDir))
                {
                    Directory.Delete(tempFrameworksDir, recursive: true);
                }
                throw;
            }

            if (replaceExisting && Directory.Exists(destinationRuntimeDir))
            {
                Directory.Delete(destinationRuntimeDir, recursive: true);
            }

            CopyDirectory(
                stagedRuntimeDir,
                destinationRuntimeDir,
                files,
                excludedTopLevelNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Frameworks", "Contents" });
            return;
        }

        if (replaceExisting && Directory.Exists(destinationRuntimeDir))
        {
            Directory.Delete(destinationRuntimeDir, recursive: true);
        }

        CopyDirectory(stagedRuntimeDir, destinationRuntimeDir, files);
    }

    private static void CopyDirectory(
        string sourceDir,
        string destinationDir,
        UpdateFileCopier files,
        HashSet<string>? excludedTopLevelNames = null)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var entry in new DirectoryInfo(sourceDir).EnumerateFileSystemInfos())
        {
            if (excludedTopLevelNames != null && excludedTopLevelNames.Contains(entry.Name))
            {
                continue;
            }

            var destinationPath = Path.Combine(destinationDir, entry.Name);
            if (entry.LinkTarget is { } linkTarget)
            {
                CopySymbolicLink(entry is DirectoryInfo, destinationPath, linkTarget);
                continue;
            }

            if (entry is DirectoryInfo subDir)
            {
                CopyDirectory(subDir.FullName, destinationPath, files);
            }
            else if (entry is FileInfo file)
            {
                files.Copy(file.FullName, destinationPath);
            }
        }
    }

    private static void CopySymbolicLink(bool isDirectoryLink, string destinationPath, string linkTarget)
    {
        var parent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        DeleteExistingEntry(destinationPath);
        if (isDirectoryLink)
        {
            Directory.CreateSymbolicLink(destinationPath, linkTarget);
        }
        else
        {
            File.CreateSymbolicLink(destinationPath, linkTarget);
        }
    }

    private static void DeleteExistingEntry(string path)
    {
        var fileInfo = new FileInfo(path);
        if (fileInfo.LinkTarget != null)
        {
            fileInfo.Delete();
            return;
        }

        var dirInfo = new DirectoryInfo(path);
        if (dirInfo.LinkTarget != null)
        {
            dirInfo.Delete();
            return;
        }

        if (fileInfo.Exists)
        {
            fileInfo.Delete();
        }
        else if (dirInfo.Exists)
        {
            dirInfo.Delete(recursive: true);
        }
    }

    private static bool ShouldPreserve(string relativePath, HashSet<string> preserveRoots)
    {
        var normalized = NormalizeRelativePath(relativePath);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        return preserveRoots.Any(root =>
            normalized.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith($"{root}/", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeRelativePath(string value)
    {
        return value.Replace('\\', '/').Trim('/');
    }
}
