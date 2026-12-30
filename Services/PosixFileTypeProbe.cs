using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace Athena.UI.Services;

internal enum SpecialFileKind
{
    Regular = 0,
    Directory = 1,
    Fifo = 2,
    Socket = 3,
    CharDevice = 4,
    BlockDevice = 5,
    UnknownSpecial = 6,
    Missing = 7
}

/// <summary>
/// 非阻塞文件类型探测：在打开任意文件前通过内核 <c>statx</c> / <c>stat</c> 检查 inode 类型，
/// 彻底防止 Linux/macOS 下对命名管道（FIFO，如 /tmp 与 /var/tmp 中的 .NET clr-debug-pipe-*-in/out）、
/// Unix 域套接字、字符/块设备调用 <c>FileStream</c> 时在内核 <c>fifo_open (wait_for_partner)</c> 中永久挂死且无视 CancellationToken。
/// </summary>
internal static class PosixFileTypeProbe
{
    // POSIX S_IFMT 掩码与文件类型位（Linux / macOS / BSD 全平台恒定）
    private const ushort S_IFMT = 0xF000;
    private const ushort S_IFIFO = 0x1000;
    private const ushort S_IFCHR = 0x2000;
    private const ushort S_IFDIR = 0x4000;
    private const ushort S_IFBLK = 0x6000;
    private const ushort S_IFREG = 0x8000;
    private const ushort S_IFLNK = 0xA000;
    private const ushort S_IFSOCK = 0xC000;

    // Linux statx 常量（跨架构 ABI 恒定：<linux/stat.h>）
    private const int AT_FDCWD = -100;
    private const int AT_SYMLINK_NOFOLLOW = 0x100;
    private const uint STATX_TYPE = 0x0001;
    private const int LinuxEnoent = 2;
    private const int LinuxEnotdir = 20;
    private const int LinuxEnosys = 38;
    private const int LinuxEperm = 1;

    private static volatile bool _linuxStatxUnsupported;

    /// <summary>
    /// 检测路径（默认解析软链）是否为非普通特殊文件（FIFO、Unix Socket、字符/块设备等）。
    /// 对普通文件、目录、不存在的路径或无法访问的路径返回 false，不阻断后续正常错误处理。
    /// </summary>
    public static bool IsNonRegularSpecialFile(string path, out SpecialFileKind kind, bool followSymlinks = true)
    {
        kind = GetFileKind(path, followSymlinks);
        return kind is SpecialFileKind.Fifo
            or SpecialFileKind.Socket
            or SpecialFileKind.CharDevice
            or SpecialFileKind.BlockDevice
            or SpecialFileKind.UnknownSpecial;
    }

    public static string DescribeKind(SpecialFileKind kind) => kind switch
    {
        SpecialFileKind.Fifo => "FIFO named pipe",
        SpecialFileKind.Socket => "Unix domain socket",
        SpecialFileKind.CharDevice => "character device",
        SpecialFileKind.BlockDevice => "block device",
        _ => "special non-regular file"
    };

    public static SpecialFileKind GetFileKind(string path, bool followSymlinks = true)
    {
        if (string.IsNullOrWhiteSpace(path))
            return SpecialFileKind.Missing;

        if (OperatingSystem.IsLinux())
            return ProbeLinux(path, followSymlinks);

        if (OperatingSystem.IsMacOS())
            return ProbeMacOS(path, followSymlinks);

        if (OperatingSystem.IsWindows())
            return ProbeWindows(path);

        return SpecialFileKind.Regular;
    }

    private static SpecialFileKind ClassifyPosixMode(ushort mode) => (mode & S_IFMT) switch
    {
        S_IFREG => SpecialFileKind.Regular,
        S_IFDIR => SpecialFileKind.Directory,
        S_IFIFO => SpecialFileKind.Fifo,
        S_IFSOCK => SpecialFileKind.Socket,
        S_IFCHR => SpecialFileKind.CharDevice,
        S_IFBLK => SpecialFileKind.BlockDevice,
        S_IFLNK => SpecialFileKind.UnknownSpecial,
        _ => SpecialFileKind.UnknownSpecial
    };

    private static SpecialFileKind ProbeLinux(string path, bool followSymlinks)
    {
        if (!_linuxStatxUnsupported)
        {
            Span<byte> buf = stackalloc byte[256];
            var flags = followSymlinks ? 0 : AT_SYMLINK_NOFOLLOW;
            var rc = LinuxStatx(AT_FDCWD, path, flags, STATX_TYPE, ref MemoryMarshal.GetReference(buf));
            if (rc == 0)
            {
                var stxMask = BinaryPrimitives.ReadUInt32LittleEndian(buf);
                if ((stxMask & STATX_TYPE) != 0)
                {
                    // struct statx 跨架构固定布局：stx_mode (__u16) 恒位于偏移 28。
                    var stxMode = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(28, 2));
                    return ClassifyPosixMode(stxMode);
                }
                return SpecialFileKind.Regular;
            }

            var err = Marshal.GetLastPInvokeError();
            if (err == LinuxEnoent || err == LinuxEnotdir)
                return SpecialFileKind.Missing;

            if (err != LinuxEnosys && err != LinuxEperm)
                return SpecialFileKind.Missing;

            if (err == LinuxEnosys)
                _linuxStatxUnsupported = true;
        }

        // 极老内核/容器 seccomp 屏蔽 statx 时的回退路径（按架构读取 struct stat 的 st_mode）
        var modeOffset = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 24,
            Architecture.Arm64 => 16,
            _ => -1
        };
        if (modeOffset < 0) return SpecialFileKind.Regular;

        Span<byte> statBuf = stackalloc byte[256];
        var statRc = followSymlinks
            ? LinuxStat(path, ref MemoryMarshal.GetReference(statBuf))
            : LinuxLstat(path, ref MemoryMarshal.GetReference(statBuf));
        if (statRc != 0)
            return SpecialFileKind.Missing;

        var mode = (ushort)BinaryPrimitives.ReadUInt32LittleEndian(statBuf.Slice(modeOffset, 4));
        return ClassifyPosixMode(mode);
    }

    private static SpecialFileKind ProbeMacOS(string path, bool followSymlinks)
    {
        Span<byte> buf = stackalloc byte[256];
        int rc;
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            rc = followSymlinks
                ? DarwinStatX64(path, ref MemoryMarshal.GetReference(buf))
                : DarwinLstatX64(path, ref MemoryMarshal.GetReference(buf));
        }
        else
        {
            rc = followSymlinks
                ? DarwinStat(path, ref MemoryMarshal.GetReference(buf))
                : DarwinLstat(path, ref MemoryMarshal.GetReference(buf));
        }

        if (rc != 0)
            return SpecialFileKind.Missing;

        // Darwin struct stat（arm64 与 x86_64 INODE64 布局一致）：st_dev (int32 @ 0), st_mode (uint16 @ 4)。
        var mode = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(4, 2));
        return ClassifyPosixMode(mode);
    }

    private static SpecialFileKind ProbeWindows(string path)
    {
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal)
            || path.StartsWith(@"\\?\PIPE\", StringComparison.OrdinalIgnoreCase))
        {
            return SpecialFileKind.UnknownSpecial;
        }

        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.Device) != 0)
                return SpecialFileKind.CharDevice;
            if ((attrs & FileAttributes.Directory) != 0)
                return SpecialFileKind.Directory;
            return SpecialFileKind.Regular;
        }
        catch
        {
            return SpecialFileKind.Missing;
        }
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatx(
        int dirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        int flags,
        uint mask,
        ref byte statxbuf);

    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern int LinuxStat(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        ref byte statbuf);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LinuxLstat(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        ref byte statbuf);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "stat", SetLastError = true)]
    private static extern int DarwinStat(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        ref byte statbuf);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "lstat", SetLastError = true)]
    private static extern int DarwinLstat(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        ref byte statbuf);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern int DarwinStatX64(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        ref byte statbuf);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int DarwinLstatX64(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        ref byte statbuf);
}
