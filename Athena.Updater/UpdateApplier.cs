using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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
}

internal static class UpdateApplier
{
    public static void ApplyUpdate(UpdaterSession session)
    {
        Directory.CreateDirectory(session.InstallDirectory);
        var files = new UpdateFileCopier();
        var preserveRoots = new HashSet<string>(
            (session.PreservePaths ?? new List<string>())
            .Select(NormalizeRelativePath)
            .Where(p => !string.IsNullOrWhiteSpace(p)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var entry in new DirectoryInfo(session.StagingDirectory).EnumerateFileSystemInfos())
        {
            var relative = Path.GetRelativePath(session.StagingDirectory, entry.FullName);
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
                if (string.Equals(NormalizeRelativePath(relative), "BrowserRuntime", StringComparison.OrdinalIgnoreCase))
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
