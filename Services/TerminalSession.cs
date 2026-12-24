using Athena.UI.Services.Shell;
using Porta.Pty;
using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services;

public sealed class TerminalOutputEventArgs(byte[] data) : EventArgs
{
    public byte[] Data { get; } = data;
}

public sealed class TerminalSession : IAsyncDisposable
{
    private const int InitialColumns = 100;
    private const int InitialRows = 24;
    private static readonly TimeSpan ReaderShutdownTimeout = TimeSpan.FromSeconds(2);

    private readonly ITerminalPtyConnection _connection;
    private readonly CancellationTokenSource _readCancellation = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ILogger _logger;
    private readonly Task _readTask;
    private bool _disposed;
    private bool _exitRaised;

    private TerminalSession(
        string id,
        string scopeKey,
        string name,
        string shellName,
        string workingDirectory,
        ITerminalPtyConnection connection,
        ILogger logger)
    {
        Id = id;
        ScopeKey = scopeKey;
        Name = name;
        ShellName = shellName;
        WorkingDirectory = workingDirectory;
        _connection = connection;
        _logger = logger.ForContext<TerminalSession>()
            .ForContext("TerminalId", id)
            .ForContext("TerminalScope", scopeKey);
        _connection.ProcessExited += OnProcessExited;
        _readTask = ReadOutputAsync(_readCancellation.Token);
    }

    public event EventHandler<TerminalOutputEventArgs>? OutputReceived;

    public event EventHandler? Exited;

    public string Id { get; }

    public string ScopeKey { get; }

    public string Name { get; }

    public string ShellName { get; }

    public string WorkingDirectory { get; }

    public int ProcessId => _connection.Pid;

    public bool IsRunning { get; private set; } = true;

    public static async Task<TerminalSession> StartAsync(
        string scopeKey,
        string name,
        string workingDirectory,
        ILogger logger,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environmentOverrides = null,
        (string Executable, string[] Arguments, string DisplayName)? shellOverride = null)
    {
        var shell = shellOverride is { } custom
            ? new ShellLaunchInfo(custom.Executable, custom.Arguments, custom.DisplayName)
            : ResolveShell();
        var env = new Dictionary<string, string>
        {
            ["TERM"] = "xterm-256color",
            ["COLORTERM"] = "truecolor"
        };
        if (environmentOverrides != null)
        {
            foreach (var kv in environmentOverrides)
                env[kv.Key] = kv.Value;
        }

        ITerminalPtyConnection connection;
        if (OperatingSystem.IsLinux())
        {
            connection = await LinuxPtyConnection.SpawnAsync(
                shell.Executable,
                shell.Arguments,
                workingDirectory,
                env,
                InitialColumns,
                InitialRows,
                cancellationToken);
        }
        else
        {
            var options = new PtyOptions
            {
                Name = name,
                Cols = InitialColumns,
                Rows = InitialRows,
                Cwd = workingDirectory,
                App = shell.Executable,
                CommandLine = shell.Arguments,
                Environment = env
            };

            connection = new PortaPtyConnectionAdapter(await PtyProvider.SpawnAsync(options, cancellationToken));
        }

        return new TerminalSession(
            Guid.NewGuid().ToString("N"),
            scopeKey,
            name,
            shell.DisplayName,
            workingDirectory,
            connection,
            logger);
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (_disposed || !IsRunning || data.IsEmpty) return;

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _connection.WriterStream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            await _connection.WriterStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _logger.Debug(ex, "Terminal input stream closed");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Resize(int columns, int rows)
    {
        if (_disposed || !IsRunning) return;
        try
        {
            _connection.Resize(Math.Clamp(columns, 2, 500), Math.Clamp(rows, 1, 200));
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Terminal resize failed");
        }
    }

    /// <summary>
    /// 优雅关闭空闲持久 Shell：先发送 shell 退出命令并等待自然退出，让已脱离的后台子进程
    /// （nohup / setsid / daemonize）过继给系统继续存活；超时未退才仅终止 shell 进程自身。
    /// </summary>
    public async ValueTask CloseGracefullyAsync(string exitCommand, TimeSpan? graceTimeout = null)
    {
        if (_disposed) return;

        if (IsRunning && !string.IsNullOrEmpty(exitCommand))
        {
            var exitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnGracefulExit(object? _, EventArgs __) => exitTcs.TrySetResult();
            Exited += OnGracefulExit;
            try
            {
                if (!IsRunning)
                {
                    exitTcs.TrySetResult();
                }
                else
                {
                    await WriteAsync(System.Text.Encoding.UTF8.GetBytes(exitCommand), CancellationToken.None).ConfigureAwait(false);
                    await Task.WhenAny(exitTcs.Task, Task.Delay(graceTimeout ?? TimeSpan.FromMilliseconds(800))).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Graceful terminal exit write failed");
            }
            finally
            {
                Exited -= OnGracefulExit;
            }
        }

        await DisposeCoreAsync(terminateProcessTree: false).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => DisposeCoreAsync(terminateProcessTree: true);

    private async ValueTask DisposeCoreAsync(bool terminateProcessTree)
    {
        if (_disposed) return;
        _disposed = true;
        _connection.ProcessExited -= OnProcessExited;
        _readCancellation.Cancel();

        if (IsRunning)
        {
            try
            {
                var pid = _connection.Pid;
                if (pid > 0)
                {
                    using var proc = Process.GetProcessById(pid);
                    if (!proc.HasExited)
                    {
                        // 仅在强制中断/超时/非守护任务强停时清剿整棵进程树；
                        // 优雅关闭超时兜底时只杀 shell 自身，不连坐已脱离的后台服务。
                        proc.Kill(entireProcessTree: terminateProcessTree);
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _logger.Debug(ex, "Terminal process termination skipped (already exited or inaccessible)");
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Terminal process termination failed");
            }

            try
            {
                _connection.Kill();
                _connection.WaitForExit(1500);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Terminal connection termination failed");
            }
        }

        IsRunning = false;
        try
        {
            _connection.ReaderStream.Dispose();
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Terminal output stream disposal failed");
        }
        _connection.Dispose();

        var readerCompleted = await Task.WhenAny(
                _readTask,
                Task.Delay(ReaderShutdownTimeout))
            .ConfigureAwait(false) == _readTask;
        if (readerCompleted)
        {
            try
            {
                await _readTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            _readCancellation.Dispose();
        }
        else
        {
            // Porta.Pty 1.0.7 can leave a native macOS read pending after both
            // cancellation and connection disposal. The process and native
            // connection are already closed, so never let UI shutdown wait
            // without a bound; release the CTS if the pending read later exits.
            _logger.Warning(
                "Terminal output reader did not stop within {TimeoutMs} ms after connection disposal: {TerminalName}",
                ReaderShutdownTimeout.TotalMilliseconds,
                Name);
            _ = DisposeReadCancellationWhenReaderCompletesAsync();
        }

        _writeGate.Dispose();
    }

    private async Task DisposeReadCancellationWhenReaderCompletesAsync()
    {
        try
        {
            await _readTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _readCancellation.Dispose();
        }
    }

    private async Task ReadOutputAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var count = await _connection.ReaderStream.ReadAsync(buffer, cancellationToken);
                if (count <= 0) break;
                var copy = new byte[count];
                Buffer.BlockCopy(buffer, 0, copy, 0, count);
                OutputReceived?.Invoke(this, new TerminalOutputEventArgs(copy));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _logger.Debug(ex, "Terminal output stream closed");
        }
    }

    private void OnProcessExited(object? sender, int exitCode)
    {
        IsRunning = false;
        _logger.Information(
            "Terminal exited: {TerminalName}, PID={ProcessId}, ExitCode={ExitCode}",
            Name,
            ProcessId,
            exitCode);
        RaiseExitedOnce();
    }

    private void RaiseExitedOnce()
    {
        if (_exitRaised) return;
        _exitRaised = true;
        Exited?.Invoke(this, EventArgs.Empty);
    }

    private static ShellLaunchInfo ResolveShell()
    {
        if (OperatingSystem.IsWindows())
        {
            var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var windowsPowerShell = Path.Combine(
                systemDirectory,
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            return new ShellLaunchInfo(
                File.Exists(windowsPowerShell) ? windowsPowerShell : "powershell.exe",
                [],
                "PS");
        }

        var configuredShell = Environment.GetEnvironmentVariable("SHELL");
        if (!string.IsNullOrWhiteSpace(configuredShell) && File.Exists(configuredShell))
        {
            return new ShellLaunchInfo(
                configuredShell,
                ["-l"],
                Path.GetFileName(configuredShell));
        }

        if (OperatingSystem.IsMacOS())
            return new ShellLaunchInfo("/bin/zsh", ["-l"], "zsh");

        return new ShellLaunchInfo("/bin/bash", ["-l"], "bash");
    }

    private sealed record ShellLaunchInfo(
        string Executable,
        string[] Arguments,
        string DisplayName);

    private sealed class PortaPtyConnectionAdapter : ITerminalPtyConnection
    {
        private readonly IPtyConnection _inner;

        public PortaPtyConnectionAdapter(IPtyConnection inner)
        {
            _inner = inner;
            _inner.ProcessExited += OnInnerExited;
        }

        public event EventHandler<int>? ProcessExited;

        public Stream ReaderStream => _inner.ReaderStream;
        public Stream WriterStream => _inner.WriterStream;
        public int Pid => _inner.Pid;
        public int ExitCode => _inner.ExitCode;

        public bool WaitForExit(int milliseconds) => _inner.WaitForExit(milliseconds);
        public void Kill() => _inner.Kill();
        public void Resize(int cols, int rows) => _inner.Resize(cols, rows);

        public void Dispose()
        {
            _inner.ProcessExited -= OnInnerExited;
            _inner.Dispose();
        }

        private void OnInnerExited(object? sender, PtyExitedEventArgs e)
            => ProcessExited?.Invoke(this, e.ExitCode);
    }
}
