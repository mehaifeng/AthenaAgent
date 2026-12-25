using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.Updater;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            var sessionPath = ParseSessionPath(args);
            if (string.IsNullOrWhiteSpace(sessionPath) || !File.Exists(sessionPath))
            {
                Console.Error.WriteLine("Missing --session path.");
                return 2;
            }

            var sessionJson = await File.ReadAllTextAsync(sessionPath);
            var session = JsonSerializer.Deserialize(sessionJson, UpdaterJsonContext.Default.UpdaterSession);
            if (session == null)
            {
                Console.Error.WriteLine("Invalid session payload.");
                return 3;
            }

            await WaitForProcessExitAsync(session.MainProcessId, timeoutSeconds: 60);
            UpdateApplier.ApplyUpdate(session);
            UpdateBundleMetadata(session);
            StartMainApp(session);
            return 0;
        }
        catch (UnauthorizedAccessException ex)
        {
            Console.Error.WriteLine($"Permission denied: {ex.Message}");
            return 5;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static string ParseSessionPath(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--session", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }
        }

        return string.Empty;
    }

    private static async Task WaitForProcessExitAsync(int pid, int timeoutSeconds)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
            while (!process.HasExited && !cts.IsCancellationRequested)
            {
                await Task.Delay(200, cts.Token);
            }
        }
        catch (ArgumentException)
        {
            // Process already exited.
        }
        catch (TaskCanceledException)
        {
            // Timeout reached; proceed anyway.
        }
    }

    private static void UpdateBundleMetadata(UpdaterSession session)
    {
        try
        {
            var version = !string.IsNullOrWhiteSpace(session.Version)
                ? session.Version
                : StagedPayload.ResolveVersion(session.StagingDirectory, session.EntryExecutable);

            if (MacAppBundle.TryUpdateBundleMetadata(session.InstallDirectory, version))
            {
                Console.WriteLine($"Updated the bundle Info.plist metadata (version={version}).");
            }
        }
        catch (Exception ex)
        {
            // Same reasoning: a stale Info.plist is cosmetic next to losing the restart.
            Console.Error.WriteLine($"Could not update the bundle metadata: {ex.Message}");
        }
    }

    private static void StartMainApp(UpdaterSession session)
    {
        var executablePath = Path.Combine(session.InstallDirectory, session.EntryExecutable);
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException("Updated entry executable not found.", executablePath);
        }

        if (!OperatingSystem.IsWindows())
        {
            TryEnsureExecutable(executablePath);
            var cefHelper = Path.Combine(session.InstallDirectory, "BrowserRuntime", "athena_cef_helper");
            if (File.Exists(cefHelper))
            {
                TryEnsureExecutable(cefHelper);
            }

            var bundleRoot = MacAppBundle.ResolveBundleRoot(session.InstallDirectory);
            if (bundleRoot != null)
            {
                var frameworksDir = Path.Combine(bundleRoot, "Contents", "Frameworks");
                if (Directory.Exists(frameworksDir))
                {
                    foreach (var helperApp in Directory.GetDirectories(frameworksDir, "Athena Helper*.app"))
                    {
                        var helperName = Path.GetFileNameWithoutExtension(helperApp);
                        var helperBin = Path.Combine(helperApp, "Contents", "MacOS", helperName);
                        if (File.Exists(helperBin))
                        {
                            TryEnsureExecutable(helperBin);
                        }
                    }
                }
            }
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            WorkingDirectory = session.InstallDirectory
        });
    }

    private static void TryEnsureExecutable(string executablePath)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "chmod",
                Arguments = $"+x \"{executablePath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })?.WaitForExit(5000);
        }
        catch
        {
            // Best effort.
        }
    }
}
