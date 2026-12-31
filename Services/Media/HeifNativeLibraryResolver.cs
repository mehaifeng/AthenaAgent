using LibHeifSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace Athena.UI.Services.Media;

/// <summary>
/// 为 <see cref="HeifContext"/> 所在的 <c>LibHeifSharp</c> 程序集注册跨平台原生库解析器：
/// 优先命中 NuGet <c>LibHeif.Native</c> 随包分发的 <c>runtimes/{rid}/native/</c> 库；
/// 在 macOS 或非 x64 Linux 等未随包分发原生二进制的环境中，依次探测常见系统/Homebrew 路径。
/// </summary>
internal static class HeifNativeLibraryResolver
{
    private static int _registered;

    internal static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0)
            return;

        try
        {
            NativeLibrary.SetDllImportResolver(typeof(HeifContext).Assembly, Resolve);
        }
        catch (InvalidOperationException)
        {
            // 已由其他入口注册解析器时忽略。
        }
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, "libheif", StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;

        // 1. 优先走 .NET 标准 deps.json / 应用目录解析（命中 LibHeif.Native 的 runtimes/{rid}/native）。
        if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var defaultHandle))
            return defaultHandle;

        // 2. 兜底显式候选路径（含非标准目录布局、Linux 系统 libheif.so.1 与 macOS Homebrew）。
        foreach (var candidate in EnumerateCandidatePaths())
        {
            if (NativeLibrary.TryLoad(candidate, out var handle))
                return handle;
        }

        return IntPtr.Zero;
    }

    private static IEnumerable<string> EnumerateCandidatePaths()
    {
        var baseDir = AppContext.BaseDirectory;
        var rid = GetCurrentRid();

        if (OperatingSystem.IsWindows())
        {
            if (!string.IsNullOrEmpty(rid))
                yield return Path.Combine(baseDir, "runtimes", rid, "native", "libheif.dll");
            yield return Path.Combine(baseDir, "libheif.dll");
            yield return "libheif.dll";
            yield break;
        }

        if (OperatingSystem.IsMacOS())
        {
            if (!string.IsNullOrEmpty(rid))
                yield return Path.Combine(baseDir, "runtimes", rid, "native", "libheif.dylib");
            yield return Path.Combine(baseDir, "libheif.dylib");
            yield return "libheif.dylib";
            yield return "libheif.1.dylib";
            yield return "/opt/homebrew/lib/libheif.dylib";
            yield return "/opt/homebrew/lib/libheif.1.dylib";
            yield return "/usr/local/lib/libheif.dylib";
            yield return "/usr/local/lib/libheif.1.dylib";
            yield break;
        }

        if (OperatingSystem.IsLinux())
        {
            if (!string.IsNullOrEmpty(rid))
                yield return Path.Combine(baseDir, "runtimes", rid, "native", "libheif.so");
            yield return Path.Combine(baseDir, "libheif.so");
            yield return "libheif.so";
            yield return "libheif.so.1";
        }
    }

    private static string? GetCurrentRid()
    {
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => null
        };
        if (arch == null) return null;

        if (OperatingSystem.IsWindows()) return $"win-{arch}";
        if (OperatingSystem.IsMacOS()) return $"osx-{arch}";
        if (OperatingSystem.IsLinux()) return $"linux-{arch}";
        return null;
    }
}
