using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;

namespace Athena.UI.Services.Shell;

/// <summary>
/// 线程安全、纯内存、有界容量的实时命令任务流中枢：
/// - 单条任务保留最近 256 KiB 清洗后可读输出（剥离 ANSI 控制序列与原地 <c>\r</c> 覆盖行）；
/// - 最多保留 64 条历史/活动任务（运行中与已挂载右侧监视器的任务永不被淘汰）；
/// - 内联尾行事件按 250ms 节流分发，防止高频输出刷爆 UI 线程。
/// </summary>
public sealed class LiveTaskStreamService : ILiveTaskStreamService
{
    public const int MaxRetainedRuns = 64;
    public const int MaxBufferChars = 256 * 1024;
    public const int TailPreviewMaxLines = 2;
    public const int TailPreviewMaxCharsPerLine = 160;
    private static readonly TimeSpan TailThrottleInterval = TimeSpan.FromMilliseconds(250);

    private readonly ConcurrentDictionary<string, RunEntry> _runs = new(StringComparer.Ordinal);
    private readonly object _pruneLock = new();

    public event EventHandler<LiveTaskChunkEvent>? ChunkAppended;
    public event EventHandler<LiveTaskTailUpdate>? TailUpdated;

    public LiveTaskRunSnapshot StartRun(
        string conversationId,
        string command,
        string workingDirectory,
        string? toolCallId = null,
        string? preferredRunId = null,
        bool isDaemon = false)
    {
        var convId = string.IsNullOrWhiteSpace(conversationId) ? "default" : conversationId.Trim();
        var runId = string.IsNullOrWhiteSpace(preferredRunId)
            ? $"run_{Guid.NewGuid():N}"[..16]
            : preferredRunId.Trim();
        var title = TerminalCommandTitleParser.ExtractTitle(command);
        var now = DateTimeOffset.UtcNow;

        var entry = new RunEntry(
            runId,
            convId,
            string.IsNullOrWhiteSpace(toolCallId) ? null : toolCallId.Trim(),
            title,
            command ?? string.Empty,
            workingDirectory ?? string.Empty,
            now,
            isDaemon);

        _runs[runId] = entry;
        PruneIfNeeded();

        var snapshot = entry.ToSnapshot();
        RaiseTailUpdated(entry.ToTailUpdate(snapshot));
        return snapshot;
    }

    public void AppendOutput(string runId, string rawChunk)
    {
        if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrEmpty(rawChunk)) return;
        if (!_runs.TryGetValue(runId.Trim(), out var entry)) return;

        var cleaned = SanitizeTerminalChunk(rawChunk);
        if (string.IsNullOrEmpty(cleaned)) return;

        LiveTaskRunSnapshot snapshot;
        bool shouldEmitTail;
        lock (entry.Sync)
        {
            entry.AppendCleanedUnsafe(cleaned);
            snapshot = entry.ToSnapshotUnsafe();
            var now = DateTimeOffset.UtcNow;
            shouldEmitTail = (now - entry.LastTailEmitUtc) >= TailThrottleInterval;
            if (shouldEmitTail)
                entry.LastTailEmitUtc = now;
        }

        RaiseChunkAppended(new LiveTaskChunkEvent(entry.RunId, entry.ConversationId, cleaned, snapshot));
        if (shouldEmitTail)
            RaiseTailUpdated(entry.ToTailUpdate(snapshot));
    }

    public void AttachJob(string runId, string jobId, bool isDaemon = false)
    {
        if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(jobId)) return;
        if (!_runs.TryGetValue(runId.Trim(), out var entry)) return;

        LiveTaskRunSnapshot snapshot;
        lock (entry.Sync)
        {
            entry.JobId = jobId.Trim();
            if (isDaemon) entry.IsDaemon = true;
            snapshot = entry.ToSnapshotUnsafe();
        }
        RaiseTailUpdated(entry.ToTailUpdate(snapshot));
    }

    public void UpdateWorkingDirectory(string runId, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(workingDirectory)) return;
        if (!_runs.TryGetValue(runId.Trim(), out var entry)) return;

        lock (entry.Sync)
        {
            entry.WorkingDirectory = workingDirectory.Trim();
        }
    }

    public LiveTaskRunSnapshot? CompleteRun(
        string runId,
        LiveTaskRunState terminalState,
        int? exitCode,
        string? workingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(runId)) return null;
        if (!_runs.TryGetValue(runId.Trim(), out var entry)) return null;

        LiveTaskRunSnapshot snapshot;
        lock (entry.Sync)
        {
            if (entry.State != LiveTaskRunState.Running)
                return entry.ToSnapshotUnsafe();

            entry.State = terminalState == LiveTaskRunState.Running ? LiveTaskRunState.Succeeded : terminalState;
            entry.ExitCode = exitCode;
            if (!string.IsNullOrWhiteSpace(workingDirectory))
                entry.WorkingDirectory = workingDirectory.Trim();
            entry.FinishedAtUtc = DateTimeOffset.UtcNow;
            entry.LastTailEmitUtc = entry.FinishedAtUtc.Value;
            snapshot = entry.ToSnapshotUnsafe();
        }

        RaiseTailUpdated(entry.ToTailUpdate(snapshot));
        PruneIfNeeded();
        return snapshot;
    }

    public LiveTaskRunSnapshot? GetRun(string? runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return null;
        return _runs.TryGetValue(runId.Trim(), out var entry) ? entry.ToSnapshot() : null;
    }

    public LiveTaskRunSnapshot? GetRunByJobId(string? jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return null;
        var key = jobId.Trim();
        foreach (var entry in _runs.Values)
        {
            if (string.Equals(entry.JobId, key, StringComparison.Ordinal))
                return entry.ToSnapshot();
        }
        return null;
    }

    public LiveTaskRunSnapshot? GetRunByToolCallId(string? toolCallId)
    {
        if (string.IsNullOrWhiteSpace(toolCallId)) return null;
        var key = toolCallId.Trim();
        foreach (var entry in _runs.Values)
        {
            if (string.Equals(entry.ToolCallId, key, StringComparison.Ordinal))
                return entry.ToSnapshot();
        }
        return null;
    }

    public string GetBufferedOutput(string? runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return string.Empty;
        if (!_runs.TryGetValue(runId.Trim(), out var entry)) return string.Empty;
        lock (entry.Sync) return entry.Buffer.ToString();
    }

    public IReadOnlyList<LiveTaskRunSnapshot> ListRuns(string? conversationId = null)
    {
        IEnumerable<RunEntry> src = _runs.Values;
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            var norm = conversationId.Trim();
            src = src.Where(r => string.Equals(r.ConversationId, norm, StringComparison.Ordinal));
        }

        return src
            .OrderByDescending(r => r.StartedAtUtc)
            .Select(r => r.ToSnapshot())
            .ToArray();
    }

    public IDisposable PinForMonitor(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId) || !_runs.TryGetValue(runId.Trim(), out var entry))
            return NullDisposable.Instance;

        Interlocked.Increment(ref entry.MonitorPinCount);
        return new UnpinHandle(this, entry);
    }

    /// <summary>剥离 ANSI 控制序列、统一换行，并过滤纯盲文加载微动符号（如 gh CLI 的 ⣾⣽⣻...）。</summary>
    internal static string SanitizeTerminalChunk(string rawChunk)
    {
        var stripped = ShellCommandFraming.StripAnsi(rawChunk);
        if (stripped.Length == 0) return string.Empty;

        var normalized = stripped.Replace("\r\n", "\n", StringComparison.Ordinal);
        // 若分片含孤立 \r（终端原地进度覆盖），仅保留每次回车后的最新片段，避免进度条刷出大量重复垃圾。
        if (normalized.IndexOf('\r') >= 0)
        {
            var sb = new StringBuilder(normalized.Length);
            var lines = normalized.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) sb.Append('\n');
                var line = lines[i];
                var lastCr = line.LastIndexOf('\r');
                sb.Append(lastCr >= 0 ? line[(lastCr + 1)..] : line);
            }
            normalized = sb.ToString();
        }

        return normalized;
    }

    private void PruneIfNeeded()
    {
        if (_runs.Count <= MaxRetainedRuns) return;
        lock (_pruneLock)
        {
            if (_runs.Count <= MaxRetainedRuns) return;
            var evictable = _runs.Values
                .Where(r => r.State != LiveTaskRunState.Running && Volatile.Read(ref r.MonitorPinCount) <= 0)
                .OrderBy(r => r.FinishedAtUtc ?? r.StartedAtUtc)
                .ToList();
            var toRemove = _runs.Count - MaxRetainedRuns;
            for (var i = 0; i < evictable.Count && toRemove > 0; i++)
            {
                if (_runs.TryRemove(evictable[i].RunId, out _))
                    toRemove--;
            }
        }
    }

    private void RaiseChunkAppended(LiveTaskChunkEvent ev)
    {
        try { ChunkAppended?.Invoke(this, ev); }
        catch { /* 订阅者异常不得影响底层 PTY 泵送 */ }
    }

    private void RaiseTailUpdated(LiveTaskTailUpdate ev)
    {
        try { TailUpdated?.Invoke(this, ev); }
        catch { /* 订阅者异常不得影响底层 PTY 泵送 */ }
    }

    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class UnpinHandle(LiveTaskStreamService owner, RunEntry entry) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Interlocked.Decrement(ref entry.MonitorPinCount);
            owner.PruneIfNeeded();
        }
    }

    private sealed class RunEntry
    {
        public readonly object Sync = new();
        public readonly StringBuilder Buffer = new();
        public string RunId { get; }
        public string ConversationId { get; }
        public string? ToolCallId { get; }
        public string? JobId { get; set; }
        public string DisplayTitle { get; }
        public string Command { get; }
        public string WorkingDirectory { get; set; }
        public LiveTaskRunState State { get; set; } = LiveTaskRunState.Running;
        public int? ExitCode { get; set; }
        public DateTimeOffset StartedAtUtc { get; }
        public DateTimeOffset LastOutputAtUtc { get; set; }
        public DateTimeOffset? FinishedAtUtc { get; set; }
        public DateTimeOffset LastTailEmitUtc { get; set; } = DateTimeOffset.MinValue;
        public int TotalLines { get; set; }
        public bool OutputTruncated { get; set; }
        public bool IsDaemon { get; set; }
        public int MonitorPinCount;

        public RunEntry(
            string runId,
            string conversationId,
            string? toolCallId,
            string displayTitle,
            string command,
            string workingDirectory,
            DateTimeOffset startedAtUtc,
            bool isDaemon)
        {
            RunId = runId;
            ConversationId = conversationId;
            ToolCallId = toolCallId;
            DisplayTitle = displayTitle;
            Command = command;
            WorkingDirectory = workingDirectory;
            StartedAtUtc = startedAtUtc;
            LastOutputAtUtc = startedAtUtc;
            IsDaemon = isDaemon;
        }

        public void AppendCleanedUnsafe(string cleaned)
        {
            Buffer.Append(cleaned);
            for (var i = 0; i < cleaned.Length; i++)
            {
                if (cleaned[i] == '\n') TotalLines++;
            }
            if (Buffer.Length > MaxBufferChars)
            {
                Buffer.Remove(0, Buffer.Length - MaxBufferChars);
                OutputTruncated = true;
            }
            LastOutputAtUtc = DateTimeOffset.UtcNow;
        }

        public LiveTaskRunSnapshot ToSnapshot()
        {
            lock (Sync) return ToSnapshotUnsafe();
        }

        public LiveTaskRunSnapshot ToSnapshotUnsafe() => new(
            RunId: RunId,
            ConversationId: ConversationId,
            ToolCallId: ToolCallId,
            JobId: JobId,
            DisplayTitle: DisplayTitle,
            Command: Command,
            WorkingDirectory: WorkingDirectory,
            State: State,
            ExitCode: ExitCode,
            StartedAtUtc: StartedAtUtc,
            LastOutputAtUtc: LastOutputAtUtc,
            FinishedAtUtc: FinishedAtUtc,
            TailPreview: ExtractTailPreviewUnsafe(),
            TotalLines: Math.Max(TotalLines, Buffer.Length > 0 ? 1 : 0),
            BufferedChars: Buffer.Length,
            OutputTruncated: OutputTruncated,
            IsDaemon: IsDaemon);

        public LiveTaskTailUpdate ToTailUpdate(LiveTaskRunSnapshot snapshot) => new(
            RunId: snapshot.RunId,
            ConversationId: snapshot.ConversationId,
            ToolCallId: snapshot.ToolCallId,
            JobId: snapshot.JobId,
            DisplayTitle: snapshot.DisplayTitle,
            TailPreview: snapshot.TailPreview,
            State: snapshot.State,
            ExitCode: snapshot.ExitCode,
            StartedAtUtc: snapshot.StartedAtUtc,
            LastOutputAtUtc: snapshot.LastOutputAtUtc,
            FinishedAtUtc: snapshot.FinishedAtUtc);

        private string ExtractTailPreviewUnsafe()
        {
            if (Buffer.Length == 0) return string.Empty;
            // 仅扫描缓冲末尾 4 KiB，保证 O(1) 提取。
            var windowLen = Math.Min(Buffer.Length, 4096);
            var tailText = Buffer.ToString(Buffer.Length - windowLen, windowLen);
            var lines = tailText.Split('\n');
            var picked = new List<string>(TailPreviewMaxLines);
            for (var i = lines.Length - 1; i >= 0 && picked.Count < TailPreviewMaxLines; i--)
            {
                var line = lines[i].Trim();
                if (line.Length == 0 || IsPureSpinnerLine(line)) continue;
                if (line.Length > TailPreviewMaxCharsPerLine)
                    line = line[..(TailPreviewMaxCharsPerLine - 1)] + "…";
                picked.Add(line);
            }
            if (picked.Count == 0) return string.Empty;
            picked.Reverse();
            return string.Join('\n', picked);
        }

        private static bool IsPureSpinnerLine(string line)
        {
            for (var i = 0; i < line.Length; i++)
            {
                var ch = line[i];
                // 盲文旋转字符 U+2800..U+28FF（gh CLI / ora / spinner）或常见 ASCII 旋转符
                if ((ch >= '\u2800' && ch <= '\u28FF') || ch is '|' or '/' or '-' or '\\' or ' ')
                    continue;
                return false;
            }
            return true;
        }
    }
}
