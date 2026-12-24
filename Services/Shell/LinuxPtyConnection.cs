using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.Shell;

/// <summary>
/// 跨平台 PTY 连接抽象：Linux 使用纯 libc <see cref="LinuxPtyConnection"/>（仅依赖标准 POSIX /
/// GLIBC &lt;= 2.29 符号，彻底消除 Porta.Pty 1.0.7 的 <c>forkpty@GLIBC_2.34</c> 兼容性障碍），
/// macOS / Windows 继续使用 Porta.Pty。
/// </summary>
internal interface ITerminalPtyConnection : IDisposable
{
    event EventHandler<int>? ProcessExited;

    Stream ReaderStream { get; }

    Stream WriterStream { get; }

    int Pid { get; }

    int ExitCode { get; }

    bool WaitForExit(int milliseconds);

    void Kill();

    void Resize(int cols, int rows);
}

/// <summary>
/// 纯托管 + 标准 Linux libc 的 PTY 实现：
/// 通过 <c>/dev/ptmx</c> + <c>posix_spawnp(POSIX_SPAWN_SETSID)</c> + <c>addopen(0, slave, O_RDWR)</c>
/// 为子 Shell 建立独立的 Session 与 Controlling TTY，避免在多线程 .NET 进程中直接 <c>fork()</c>，
/// 同时兼容 Debian 11 (glibc 2.31)、Ubuntu 20.04、RHEL 8、现代发行版与 musl 容器。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxPtyConnection : ITerminalPtyConnection
{
    private const int O_RDWR = 0x2;
    private const int O_NOCTTY = 0x100;
    private const int O_NONBLOCK = 0x800;
    private const int O_CLOEXEC = 0x80000;

    private const int F_GETFL = 3;
    private const int F_SETFL = 4;

    private const nuint TIOCSWINSZ = 0x5414;

    private const short POSIX_SPAWN_SETSIGDEF = 0x04;
    private const short POSIX_SPAWN_SETSIGMASK = 0x08;
    private const short POSIX_SPAWN_SETSID = 0x80;

    private const short POLLIN = 0x001;
    private const short POLLOUT = 0x004;
    private const short POLLERR = 0x008;
    private const short POLLHUP = 0x010;
    private const short POLLNVAL = 0x020;

    private const int EINTR = 4;
    private const int EIO = 5;
    private const int EAGAIN = 11;

    private const int SIGHUP = 1;
    private const int SIGINT = 2;
    private const int SIGQUIT = 3;
    private const int SIGKILL = 9;
    private const int SIGPIPE = 13;
    private const int SIGTERM = 15;
    private const int SIGCHLD = 17;
    private const int SIGTSTP = 20;
    private const int SIGTTIN = 21;
    private const int SIGTTOU = 22;

    // 慷慨预留空间以同时覆盖 glibc (336/80/128) 与 musl 在 x86_64/arm64 上的结构体尺寸。
    private const int SpawnAttrBufferSize = 512;
    private const int FileActionsBufferSize = 256;
    private const int SigSetBufferSize = 128;

    private static readonly Lazy<IntPtr> AddChdirNpSymbol = new(() =>
    {
        if (NativeLibrary.TryLoad("libc.so.6", out var handle) || NativeLibrary.TryLoad("libc", out handle))
        {
            if (NativeLibrary.TryGetExport(handle, "posix_spawn_file_actions_addchdir_np", out var export))
                return export;
        }

        return IntPtr.Zero;
    });

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PosixSpawnAddChdirNpDelegate(IntPtr fileActions, IntPtr path);

    private readonly ManualResetEventSlim _exitSignal = new(false);
    private readonly ManualResetEventSlim _fdIdleSignal = new(true);
    private readonly object _fdStateLock = new();
    private readonly object _killLock = new();
    private readonly LinuxPtyReadStream _readerStream;
    private readonly LinuxPtyWriteStream _writerStream;

    private int _masterFd;
    private int _wakeReadFd;
    private int _wakeWriteFd;
    private int _activeFdUsers;
    private volatile bool _disposing;
    private volatile bool _readerDisposed;
    private int _disposed;
    private int _exitCode = -1;

    private LinuxPtyConnection(int pid, int masterFd, int wakeReadFd, int wakeWriteFd)
    {
        Pid = pid;
        _masterFd = masterFd;
        _wakeReadFd = wakeReadFd;
        _wakeWriteFd = wakeWriteFd;
        _readerStream = new LinuxPtyReadStream(this);
        _writerStream = new LinuxPtyWriteStream(this);

        var reaper = new Thread(ReapChildLoop)
        {
            IsBackground = true,
            Name = $"LinuxPtyReaper-{pid}"
        };
        reaper.Start();
    }

    public event EventHandler<int>? ProcessExited;

    public Stream ReaderStream => _readerStream;

    public Stream WriterStream => _writerStream;

    public int Pid { get; }

    public int ExitCode => Volatile.Read(ref _exitCode);

    public static Task<ITerminalPtyConnection> SpawnAsync(
        string executable,
        string[] arguments,
        string workingDirectory,
        IDictionary<string, string>? environmentOverrides,
        int cols,
        int rows,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<ITerminalPtyConnection>(
            SpawnCore(executable, arguments, workingDirectory, environmentOverrides, cols, rows));
    }

    private static LinuxPtyConnection SpawnCore(
        string executable,
        string[] arguments,
        string workingDirectory,
        IDictionary<string, string>? environmentOverrides,
        int cols,
        int rows)
    {
        int masterFd = -1;
        int wakeReadFd = -1;
        int wakeWriteFd = -1;

        IntPtr attr = IntPtr.Zero;
        IntPtr fileActions = IntPtr.Zero;
        IntPtr emptySigMask = IntPtr.Zero;
        IntPtr defaultSigSet = IntPtr.Zero;
        IntPtr slavePathPtr = IntPtr.Zero;
        IntPtr cwdPtr = IntPtr.Zero;
        IntPtr filePtr = IntPtr.Zero;
        var allocatedPtrs = new List<IntPtr>();
        IntPtr argvPtr = IntPtr.Zero;
        IntPtr envpPtr = IntPtr.Zero;
        var attrInitialized = false;
        var fileActionsInitialized = false;

        try
        {
            masterFd = NativeOpen("/dev/ptmx", O_RDWR | O_NOCTTY | O_CLOEXEC);
            if (masterFd < 0)
                ThrowPosix("open(/dev/ptmx)");

            if (NativeGrantPt(masterFd) != 0)
                ThrowPosix("grantpt");

            if (NativeUnlockPt(masterFd) != 0)
                ThrowPosix("unlockpt");

            var slaveBuf = new byte[256];
            var ptsRc = NativePtsNameR(masterFd, slaveBuf, (nuint)slaveBuf.Length);
            if (ptsRc != 0)
                throw new IOException($"ptsname_r failed with errno {ptsRc}.");

            var nulIdx = Array.IndexOf(slaveBuf, (byte)0);
            var slavePath = Encoding.UTF8.GetString(slaveBuf, 0, nulIdx >= 0 ? nulIdx : slaveBuf.Length);
            if (string.IsNullOrWhiteSpace(slavePath))
                throw new IOException("ptsname_r returned an empty slave device path.");

            var winSize = new WinSize
            {
                Row = (ushort)Math.Clamp(rows, 1, 500),
                Col = (ushort)Math.Clamp(cols, 2, 500),
                XPixel = 0,
                YPixel = 0
            };
            if (NativeIoctlWinSize(masterFd, TIOCSWINSZ, ref winSize) != 0)
                ThrowPosix("ioctl(TIOCSWINSZ)");

            var currentFlags = NativeFcntlGet(masterFd, F_GETFL);
            if (currentFlags >= 0)
                _ = NativeFcntlSet(masterFd, F_SETFL, currentFlags | O_NONBLOCK);

            var pipeFds = new int[2];
            if (NativePipe2(pipeFds, O_CLOEXEC | O_NONBLOCK) != 0)
                ThrowPosix("pipe2");
            wakeReadFd = pipeFds[0];
            wakeWriteFd = pipeFds[1];

            attr = AllocZeroed(SpawnAttrBufferSize);
            fileActions = AllocZeroed(FileActionsBufferSize);
            emptySigMask = AllocZeroed(SigSetBufferSize);
            defaultSigSet = AllocZeroed(SigSetBufferSize);

            ThrowIfError(NativeSpawnAttrInit(attr), "posix_spawnattr_init");
            attrInitialized = true;

            ThrowIfError(NativeSigEmptySet(emptySigMask), "sigemptyset(mask)");
            ThrowIfError(NativeSigEmptySet(defaultSigSet), "sigemptyset(default)");
            foreach (var sig in new[] { SIGHUP, SIGINT, SIGQUIT, SIGPIPE, SIGTERM, SIGCHLD, SIGTSTP, SIGTTIN, SIGTTOU })
                ThrowIfError(NativeSigAddSet(defaultSigSet, sig), "sigaddset");

            ThrowIfError(NativeSpawnAttrSetSigMask(attr, emptySigMask), "posix_spawnattr_setsigmask");
            ThrowIfError(NativeSpawnAttrSetSigDefault(attr, defaultSigSet), "posix_spawnattr_setsigdefault");
            ThrowIfError(
                NativeSpawnAttrSetFlags(attr, (short)(POSIX_SPAWN_SETSID | POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK)),
                "posix_spawnattr_setflags");

            ThrowIfError(NativeFileActionsInit(fileActions), "posix_spawn_file_actions_init");
            fileActionsInitialized = true;

            var useShCwdFallback = false;
            var hasWorkingDirectory = !string.IsNullOrWhiteSpace(workingDirectory);
            if (hasWorkingDirectory)
            {
                var addChdirPtr = AddChdirNpSymbol.Value;
                if (addChdirPtr != IntPtr.Zero)
                {
                    cwdPtr = AllocUtf8(workingDirectory, allocatedPtrs);
                    var addChdir = Marshal.GetDelegateForFunctionPointer<PosixSpawnAddChdirNpDelegate>(addChdirPtr);
                    ThrowIfError(addChdir(fileActions, cwdPtr), "posix_spawn_file_actions_addchdir_np");
                }
                else
                {
                    useShCwdFallback = true;
                }
            }

            ThrowIfError(NativeFileActionsAddClose(fileActions, masterFd), "posix_spawn_file_actions_addclose(master)");
            ThrowIfError(NativeFileActionsAddClose(fileActions, wakeReadFd), "posix_spawn_file_actions_addclose(wakeRead)");
            ThrowIfError(NativeFileActionsAddClose(fileActions, wakeWriteFd), "posix_spawn_file_actions_addclose(wakeWrite)");

            slavePathPtr = AllocUtf8(slavePath, allocatedPtrs);
            // 在 POSIX_SPAWN_SETSID 创建的新会话中首次以不带 O_NOCTTY 打开 slave PTY，
            // 内核会自动将其绑定为该子进程的 Controlling TTY。
            ThrowIfError(NativeFileActionsAddOpen(fileActions, 0, slavePathPtr, O_RDWR, 0), "posix_spawn_file_actions_addopen(slave)");
            ThrowIfError(NativeFileActionsAddDup2(fileActions, 0, 1), "posix_spawn_file_actions_adddup2(1)");
            ThrowIfError(NativeFileActionsAddDup2(fileActions, 0, 2), "posix_spawn_file_actions_adddup2(2)");

            string spawnExecutable;
            List<string> spawnArgv;
            if (useShCwdFallback)
            {
                spawnExecutable = "/bin/sh";
                spawnArgv = ["/bin/sh", "-c", "cd \"$1\" && shift && exec \"$@\"", "_", workingDirectory, executable];
                spawnArgv.AddRange(arguments);
            }
            else
            {
                spawnExecutable = executable;
                spawnArgv = [executable, .. arguments];
            }

            filePtr = AllocUtf8(spawnExecutable, allocatedPtrs);
            argvPtr = AllocStringArray(spawnArgv, allocatedPtrs);
            envpPtr = AllocStringArray(BuildEnvironmentList(environmentOverrides), allocatedPtrs);

            var spawnRc = NativePosixSpawnP(out var childPid, filePtr, fileActions, attr, argvPtr, envpPtr);
            ThrowIfError(spawnRc, $"posix_spawnp({spawnExecutable})");

            var conn = new LinuxPtyConnection(childPid, masterFd, wakeReadFd, wakeWriteFd);
            masterFd = -1;
            wakeReadFd = -1;
            wakeWriteFd = -1;
            return conn;
        }
        finally
        {
            if (fileActionsInitialized)
                _ = NativeFileActionsDestroy(fileActions);
            if (attrInitialized)
                _ = NativeSpawnAttrDestroy(attr);

            FreeIfNonZero(attr);
            FreeIfNonZero(fileActions);
            FreeIfNonZero(emptySigMask);
            FreeIfNonZero(defaultSigSet);
            FreeIfNonZero(argvPtr);
            FreeIfNonZero(envpPtr);
            foreach (var p in allocatedPtrs)
                FreeIfNonZero(p);

            if (masterFd >= 0) _ = NativeClose(masterFd);
            if (wakeReadFd >= 0) _ = NativeClose(wakeReadFd);
            if (wakeWriteFd >= 0) _ = NativeClose(wakeWriteFd);
        }
    }

    public bool WaitForExit(int milliseconds)
    {
        if (milliseconds < 0)
        {
            _exitSignal.Wait();
            return true;
        }

        return _exitSignal.Wait(milliseconds);
    }

    public void Kill()
    {
        lock (_killLock)
        {
            if (_exitSignal.IsSet || Pid <= 0)
                return;

            _ = NativeKill(Pid, SIGKILL);
        }
    }

    public void Resize(int cols, int rows)
    {
        if (!TryEnterFdUser(out var masterFd, out _))
            return;

        try
        {
            var winSize = new WinSize
            {
                Row = (ushort)Math.Clamp(rows, 1, 500),
                Col = (ushort)Math.Clamp(cols, 2, 500),
                XPixel = 0,
                YPixel = 0
            };
            _ = NativeIoctlWinSize(masterFd, TIOCSWINSZ, ref winSize);
        }
        finally
        {
            ExitFdUser();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _disposing = true;
        _readerDisposed = true;
        SignalWake();

        // 等待正在执行 poll/read/write 的线程在毫秒内退出后再关闭底层 fd，避免 fd 复用竞态。
        _fdIdleSignal.Wait(TimeSpan.FromMilliseconds(500));

        int masterFd;
        int wakeReadFd;
        int wakeWriteFd;
        lock (_fdStateLock)
        {
            masterFd = _masterFd;
            wakeReadFd = _wakeReadFd;
            wakeWriteFd = _wakeWriteFd;
            _masterFd = -1;
            _wakeReadFd = -1;
            _wakeWriteFd = -1;
        }

        if (masterFd >= 0) _ = NativeClose(masterFd);
        if (wakeReadFd >= 0) _ = NativeClose(wakeReadFd);
        if (wakeWriteFd >= 0) _ = NativeClose(wakeWriteFd);
    }

    internal void MarkReaderDisposed()
    {
        _readerDisposed = true;
        SignalWake();
    }

    internal void SignalWake()
    {
        var fd = Volatile.Read(ref _wakeWriteFd);
        if (fd < 0)
            return;

        byte[] signal = [1];
        _ = NativeWrite(fd, signal, 1);
    }

    internal int ReadMaster(Span<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.IsEmpty || _disposing || _readerDisposed)
            return 0;

        cancellationToken.ThrowIfCancellationRequested();

        if (!TryEnterFdUser(out var masterFd, out var wakeReadFd))
            return 0;

        using var reg = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => ((LinuxPtyConnection)state!).SignalWake(), this)
            : default;

        try
        {
            while (true)
            {
                if (_disposing || _readerDisposed)
                    return 0;

                cancellationToken.ThrowIfCancellationRequested();

                var readResult = TryReadOnce(masterFd, buffer, out var errno);
                if (readResult > 0)
                    return readResult;

                if (readResult == 0)
                    return 0;

                if (errno == EIO)
                    return 0;

                if (errno != EAGAIN && errno != EINTR)
                    throw new IOException($"PTY master read failed with errno {errno}.");

                var pollFds = new PollFd[2];
                pollFds[0] = new PollFd { Fd = masterFd, Events = POLLIN };
                pollFds[1] = new PollFd { Fd = wakeReadFd, Events = POLLIN };

                var pollRc = NativePoll(pollFds, 2, -1);
                if (pollRc < 0)
                {
                    var pollErr = Marshal.GetLastPInvokeError();
                    if (pollErr == EINTR)
                        continue;

                    throw new IOException($"PTY poll failed with errno {pollErr}.");
                }

                if ((pollFds[1].Revents & POLLIN) != 0)
                {
                    DrainWakePipe(wakeReadFd);
                    if (_disposing || _readerDisposed)
                        return 0;
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var revents = pollFds[0].Revents;
                if ((revents & POLLIN) != 0)
                {
                    // 先读尽内核缓冲，避免进程快速退出同时置位 POLLIN|POLLHUP 时丢失末尾输出。
                    var afterPoll = TryReadOnce(masterFd, buffer, out var afterErr);
                    if (afterPoll > 0)
                        return afterPoll;
                    if (afterPoll == 0 || afterErr == EIO)
                        return 0;
                    if (afterErr == EAGAIN || afterErr == EINTR)
                    {
                        if ((revents & (POLLHUP | POLLERR | POLLNVAL)) != 0)
                            return 0;
                        continue;
                    }

                    throw new IOException($"PTY master read failed with errno {afterErr}.");
                }

                if ((revents & (POLLHUP | POLLERR | POLLNVAL)) != 0)
                    return 0;
            }
        }
        finally
        {
            ExitFdUser();
        }
    }

    internal void WriteMaster(ReadOnlySpan<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.IsEmpty)
            return;

        if (_disposing)
            throw new ObjectDisposedException(nameof(LinuxPtyConnection));

        cancellationToken.ThrowIfCancellationRequested();

        if (!TryEnterFdUser(out var masterFd, out var wakeReadFd))
            throw new ObjectDisposedException(nameof(LinuxPtyConnection));

        using var reg = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => ((LinuxPtyConnection)state!).SignalWake(), this)
            : default;

        try
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                if (_disposing)
                    throw new IOException("PTY master closed during write.");

                cancellationToken.ThrowIfCancellationRequested();

                var written = TryWriteOnce(masterFd, buffer[offset..], out var errno);
                if (written > 0)
                {
                    offset += written;
                    continue;
                }

                if (errno == EINTR)
                    continue;

                if (errno != EAGAIN)
                    throw new IOException($"PTY master write failed with errno {errno}.");

                var pollFds = new PollFd[2];
                pollFds[0] = new PollFd { Fd = masterFd, Events = POLLOUT };
                pollFds[1] = new PollFd { Fd = wakeReadFd, Events = POLLIN };

                var pollRc = NativePoll(pollFds, 2, -1);
                if (pollRc < 0)
                {
                    var pollErr = Marshal.GetLastPInvokeError();
                    if (pollErr == EINTR)
                        continue;
                    throw new IOException($"PTY write poll failed with errno {pollErr}.");
                }

                if ((pollFds[1].Revents & POLLIN) != 0)
                {
                    DrainWakePipe(wakeReadFd);
                    if (_disposing)
                        throw new IOException("PTY master closed during write.");
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if ((pollFds[0].Revents & (POLLERR | POLLHUP | POLLNVAL)) != 0)
                    throw new IOException("PTY master closed while waiting to write.");
            }
        }
        finally
        {
            ExitFdUser();
        }
    }

    private void ReapChildLoop()
    {
        var exitCode = -1;
        while (true)
        {
            var rc = NativeWaitPid(Pid, out var status, 0);
            if (rc < 0)
            {
                var err = Marshal.GetLastPInvokeError();
                if (err == EINTR)
                    continue;
                break;
            }

            if (rc == Pid)
            {
                exitCode = DecodeWaitStatus(status);
                break;
            }
        }

        lock (_killLock)
        {
            Volatile.Write(ref _exitCode, exitCode);
            _exitSignal.Set();
        }

        try
        {
            ProcessExited?.Invoke(this, exitCode);
        }
        catch
        {
            // 事件回调异常不得击穿后台回收线程。
        }
    }

    private static int DecodeWaitStatus(int status)
    {
        var sig = status & 0x7f;
        if (sig == 0)
            return (status >> 8) & 0xff;
        if (((sig + 1) >> 1) > 0)
            return 128 + sig;
        return status;
    }

    private bool TryEnterFdUser(out int masterFd, out int wakeReadFd)
    {
        lock (_fdStateLock)
        {
            if (_disposing || _masterFd < 0 || _wakeReadFd < 0)
            {
                masterFd = -1;
                wakeReadFd = -1;
                return false;
            }

            if (_activeFdUsers++ == 0)
                _fdIdleSignal.Reset();

            masterFd = _masterFd;
            wakeReadFd = _wakeReadFd;
            return true;
        }
    }

    private void ExitFdUser()
    {
        lock (_fdStateLock)
        {
            if (--_activeFdUsers == 0)
                _fdIdleSignal.Set();
        }
    }

    private static int TryReadOnce(int fd, Span<byte> buffer, out int errno)
    {
        var rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
        try
        {
            var n = NativeRead(fd, rented, (nuint)buffer.Length);
            if (n >= 0)
            {
                var count = (int)n;
                if (count > 0)
                    rented.AsSpan(0, count).CopyTo(buffer);
                errno = 0;
                return count;
            }

            errno = Marshal.GetLastPInvokeError();
            return -1;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static int TryWriteOnce(int fd, ReadOnlySpan<byte> buffer, out int errno)
    {
        var rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
        try
        {
            buffer.CopyTo(rented);
            var n = NativeWrite(fd, rented, (nuint)buffer.Length);
            if (n >= 0)
            {
                errno = 0;
                return (int)n;
            }

            errno = Marshal.GetLastPInvokeError();
            return -1;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void DrainWakePipe(int wakeReadFd)
    {
        var scratch = new byte[32];
        while (NativeRead(wakeReadFd, scratch, (nuint)scratch.Length) > 0)
        {
        }
    }

    private static List<string> BuildEnvironmentList(IDictionary<string, string>? overrides)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && !string.IsNullOrEmpty(key) && entry.Value is string value)
                merged[key] = value;
        }

        if (overrides != null)
        {
            foreach (var kv in overrides)
            {
                if (!string.IsNullOrEmpty(kv.Key))
                    merged[kv.Key] = kv.Value ?? string.Empty;
            }
        }

        var list = new List<string>(merged.Count);
        foreach (var kv in merged)
            list.Add($"{kv.Key}={kv.Value}");
        return list;
    }

    private static IntPtr AllocZeroed(int bytes)
    {
        var ptr = Marshal.AllocHGlobal(bytes);
        Marshal.Copy(new byte[bytes], 0, ptr, bytes);
        return ptr;
    }

    private static IntPtr AllocUtf8(string value, List<IntPtr> tracker)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        var ptr = Marshal.AllocHGlobal(utf8.Length + 1);
        Marshal.Copy(utf8, 0, ptr, utf8.Length);
        Marshal.WriteByte(ptr, utf8.Length, 0);
        tracker.Add(ptr);
        return ptr;
    }

    private static IntPtr AllocStringArray(IReadOnlyList<string> items, List<IntPtr> tracker)
    {
        var arrayPtr = Marshal.AllocHGlobal(IntPtr.Size * (items.Count + 1));
        for (var i = 0; i < items.Count; i++)
        {
            var itemPtr = AllocUtf8(items[i], tracker);
            Marshal.WriteIntPtr(arrayPtr, i * IntPtr.Size, itemPtr);
        }

        Marshal.WriteIntPtr(arrayPtr, items.Count * IntPtr.Size, IntPtr.Zero);
        return arrayPtr;
    }

    private static void FreeIfNonZero(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
            Marshal.FreeHGlobal(ptr);
    }

    private static void ThrowPosix(string operation)
    {
        var errno = Marshal.GetLastPInvokeError();
        throw new IOException($"{operation} failed with errno {errno}.");
    }

    private static void ThrowIfError(int rc, string operation)
    {
        if (rc != 0)
            throw new IOException($"{operation} failed with error {rc}.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize
    {
        public ushort Row;
        public ushort Col;
        public ushort XPixel;
        public ushort YPixel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int NativeOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags);

    [DllImport("libc", EntryPoint = "grantpt", SetLastError = true)]
    private static extern int NativeGrantPt(int fd);

    [DllImport("libc", EntryPoint = "unlockpt", SetLastError = true)]
    private static extern int NativeUnlockPt(int fd);

    [DllImport("libc", EntryPoint = "ptsname_r", SetLastError = true)]
    private static extern int NativePtsNameR(int fd, [Out] byte[] buf, nuint buflen);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int NativeIoctlWinSize(int fd, nuint request, ref WinSize winSize);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int NativeFcntlGet(int fd, int cmd);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int NativeFcntlSet(int fd, int cmd, int arg);

    [DllImport("libc", EntryPoint = "pipe2", SetLastError = true)]
    private static extern int NativePipe2([Out] int[] pipefd, int flags);

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int NativePoll([In, Out] PollFd[] fds, nuint nfds, int timeout);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint NativeRead(int fd, [Out] byte[] buf, nuint count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint NativeWrite(int fd, [In] byte[] buf, nuint count);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int NativeClose(int fd);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int NativeKill(int pid, int sig);

    [DllImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    private static extern int NativeWaitPid(int pid, out int status, int options);

    [DllImport("libc", EntryPoint = "sigemptyset", SetLastError = true)]
    private static extern int NativeSigEmptySet(IntPtr set);

    [DllImport("libc", EntryPoint = "sigaddset", SetLastError = true)]
    private static extern int NativeSigAddSet(IntPtr set, int signum);

    [DllImport("libc", EntryPoint = "posix_spawnattr_init")]
    private static extern int NativeSpawnAttrInit(IntPtr attr);

    [DllImport("libc", EntryPoint = "posix_spawnattr_destroy")]
    private static extern int NativeSpawnAttrDestroy(IntPtr attr);

    [DllImport("libc", EntryPoint = "posix_spawnattr_setflags")]
    private static extern int NativeSpawnAttrSetFlags(IntPtr attr, short flags);

    [DllImport("libc", EntryPoint = "posix_spawnattr_setsigmask")]
    private static extern int NativeSpawnAttrSetSigMask(IntPtr attr, IntPtr sigmask);

    [DllImport("libc", EntryPoint = "posix_spawnattr_setsigdefault")]
    private static extern int NativeSpawnAttrSetSigDefault(IntPtr attr, IntPtr sigdefault);

    [DllImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
    private static extern int NativeFileActionsInit(IntPtr fileActions);

    [DllImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
    private static extern int NativeFileActionsDestroy(IntPtr fileActions);

    [DllImport("libc", EntryPoint = "posix_spawn_file_actions_addclose")]
    private static extern int NativeFileActionsAddClose(IntPtr fileActions, int fd);

    [DllImport("libc", EntryPoint = "posix_spawn_file_actions_addopen")]
    private static extern int NativeFileActionsAddOpen(IntPtr fileActions, int fd, IntPtr path, int oflag, uint mode);

    [DllImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
    private static extern int NativeFileActionsAddDup2(IntPtr fileActions, int fd, int newfd);

    [DllImport("libc", EntryPoint = "posix_spawnp")]
    private static extern int NativePosixSpawnP(
        out int pid,
        IntPtr file,
        IntPtr fileActions,
        IntPtr attrp,
        IntPtr argv,
        IntPtr envp);

    private sealed class LinuxPtyReadStream(LinuxPtyConnection owner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
            => owner.ReadMaster(buffer.AsSpan(offset, count), CancellationToken.None);

        public override int Read(Span<byte> buffer)
            => owner.ReadMaster(buffer, CancellationToken.None);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.Run(() => owner.ReadMaster(buffer.AsSpan(offset, count), cancellationToken), CancellationToken.None);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Task.Run(() => owner.ReadMaster(buffer.Span, cancellationToken), CancellationToken.None));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            owner.MarkReaderDisposed();
            base.Dispose(disposing);
        }
    }

    private sealed class LinuxPtyWriteStream(LinuxPtyConnection owner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => owner.WriteMaster(buffer.AsSpan(offset, count), CancellationToken.None);

        public override void Write(ReadOnlySpan<byte> buffer)
            => owner.WriteMaster(buffer, CancellationToken.None);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.Run(() => owner.WriteMaster(buffer.AsSpan(offset, count), cancellationToken), CancellationToken.None);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Task.Run(() => owner.WriteMaster(buffer.Span, cancellationToken), CancellationToken.None));
    }
}
