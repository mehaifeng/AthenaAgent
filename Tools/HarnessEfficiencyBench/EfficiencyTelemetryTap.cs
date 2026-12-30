using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Athena.UI.Models;
using Serilog.Core;
using Serilog.Events;

namespace Athena.HarnessEfficiencyBench;

/// <summary>
/// Process-wide lightweight Serilog sink that routes structured log lines into the currently active
/// serial benchmark turn scope without touching disk logs or altering production services.
/// </summary>
public sealed class EfficiencyLogTapSink : ILogEventSink
{
    public static EfficiencyLogTapSink Instance { get; } = new();

    private readonly object _gate = new();
    private TurnTelemetryTap? _activeTap;

    public IDisposable Attach(TurnTelemetryTap tap)
    {
        lock (_gate) _activeTap = tap;
        return new DetachHandle(this, tap);
    }

    public void Emit(LogEvent logEvent)
    {
        TurnTelemetryTap? tap;
        lock (_gate) tap = _activeTap;
        if (tap == null) return;

        tap.ObserveLogEvent(logEvent);
    }

    private void Detach(TurnTelemetryTap tap)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeTap, tap))
                _activeTap = null;
        }
    }

    private sealed class DetachHandle(EfficiencyLogTapSink sink, TurnTelemetryTap tap) : IDisposable
    {
        public void Dispose() => sink.Detach(tap);
    }
}

/// <summary>
/// Per-turn telemetry collector merging:
/// 1) <see cref="ExecutionTimelineSnapshot"/> microsecond spans (same collector for Glaux, Ergasterion &amp; Peripatos),
/// 2) Live Serilog events (exact reasoning tokens, earlyLaunched, tool arguments, Layer-1 clearing, truncation),
/// 3) Stream callbacks (TTFRT / TTFVT / visible chars).
/// </summary>
public sealed partial class TurnTelemetryTap
{
    private readonly object _gate = new();
    private readonly Stopwatch _wallClock = Stopwatch.StartNew();
    private double? _ttfrtMs;
    private double? _ttfvtMs;

    private int _currentRound;
    private long _logInputTokens;
    private long _logCachedTokens;
    private long _logOutputTokens;
    private long _logReasoningTokens;
    private int _earlyLaunchedTotal;
    private int _clearingEvents;
    private int _compactionEvents;
    private int _truncatedToolOutputs;
    private int _searchTruncatedEvents;
    private int _broadScanCount;
    private int _toolFailures;
    private bool _sawSearchTruncatedThenShell;
    private bool _lastEventWasSearchTruncated;

    private readonly List<(string ToolName, string Args, string NormalizedKey, bool Early)> _toolInvocations = [];

    [GeneratedRegex(@"Usage\s+""?\S+""?:\s+input\s+(\d+)\s+\(cached\s+(\d+)\),\s+output\s+(\d+)\s+\(reasoning\s+(\d+)\),\s+total\s+(\d+)\s+tokens\s+\(iteration\s+(\d+)\)", RegexOptions.Compiled)]
    private static partial Regex UsageRegex();

    [GeneratedRegex(@"Detected\s+(\d+)\s+tool call\(s\)\s+\(earlyLaunched=(\d+)\)", RegexOptions.Compiled)]
    private static partial Regex DetectedToolsRegex();

    [GeneratedRegex(@"Executing tool(?:\s*""?\s*\((streaming early)\)""?|"""")?:\s+""?([^\s""]+)""?\s+\|\s+args:\s+(.*)$", RegexOptions.Compiled)]
    private static partial Regex ExecutingToolRegex();

    [GeneratedRegex(@"Function\s+""?([^\s""]+)""?\s+execution status:\s+false", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex ToolFailureRegex();

    [GeneratedRegex(@"ContextBudgetDecision\s+RequestId=""?\S+""?\s+Iteration=(\d+)", RegexOptions.Compiled)]
    private static partial Regex IterationRegex();

    public void MarkReasoningDelta()
    {
        lock (_gate)
        {
            _ttfrtMs ??= _wallClock.Elapsed.TotalMilliseconds;
        }
    }

    public void MarkVisibleTextDelta(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_gate)
        {
            _ttfvtMs ??= _wallClock.Elapsed.TotalMilliseconds;
        }
    }

    public void ObserveLogEvent(LogEvent logEvent)
    {
        var template = logEvent.MessageTemplate.Text;
        if (template.StartsWith("Executing tool{Mode}:", StringComparison.Ordinal))
        {
            var mode = GetStringProp(logEvent, "Mode");
            var name = GetStringProp(logEvent, "Name");
            var args = GetStringProp(logEvent, "Args");
            if (!string.IsNullOrWhiteSpace(name))
            {
                lock (_gate)
                {
                    RecordToolInvocation(name, args, mode.Contains("early", StringComparison.OrdinalIgnoreCase));
                }
                return;
            }
        }
        else if (template.StartsWith("Function {FunctionName} execution status:", StringComparison.Ordinal))
        {
            if (logEvent.Properties.TryGetValue("Success", out var sv)
                && sv is ScalarValue { Value: false })
            {
                lock (_gate) _toolFailures++;
            }
            return;
        }
        else if (template.StartsWith("FileSystem SearchInDirectory finished:", StringComparison.Ordinal))
        {
            if (logEvent.Properties.TryGetValue("Truncated", out var tv)
                && tv is ScalarValue { Value: true })
            {
                lock (_gate)
                {
                    _searchTruncatedEvents++;
                    _lastEventWasSearchTruncated = true;
                }
            }
            return;
        }

        ObserveLogLine(logEvent.RenderMessage());
    }

    private static string GetStringProp(LogEvent logEvent, string key)
        => logEvent.Properties.TryGetValue(key, out var val) && val is ScalarValue { Value: string s } ? s : string.Empty;

    private void RecordToolInvocation(string toolName, string args, bool isEarly)
    {
        var effectiveTool = UnwrapInvokeToolName(toolName, args, out var effectiveArgs);
        var normKey = NormalizeToolKey(effectiveTool, effectiveArgs);
        _toolInvocations.Add((effectiveTool, effectiveArgs, normKey, isEarly));

        if (string.Equals(effectiveTool, "execute_terminal_command", StringComparison.OrdinalIgnoreCase))
        {
            if (_lastEventWasSearchTruncated)
                _sawSearchTruncatedThenShell = true;
            if (IsBroadShellScan(effectiveArgs))
                _broadScanCount++;
        }
        _lastEventWasSearchTruncated = false;
    }

    public void ObserveLogLine(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        lock (_gate)
        {
            var mIter = IterationRegex().Match(line);
            if (mIter.Success)
            {
                _currentRound = int.Parse(mIter.Groups[1].Value);
                return;
            }

            var mUsage = UsageRegex().Match(line);
            if (mUsage.Success)
            {
                _logInputTokens += long.Parse(mUsage.Groups[1].Value);
                _logCachedTokens += long.Parse(mUsage.Groups[2].Value);
                _logOutputTokens += long.Parse(mUsage.Groups[3].Value);
                _logReasoningTokens += long.Parse(mUsage.Groups[4].Value);
                return;
            }

            var mDet = DetectedToolsRegex().Match(line);
            if (mDet.Success)
            {
                _earlyLaunchedTotal += int.Parse(mDet.Groups[2].Value);
                return;
            }

            var mExec = ExecutingToolRegex().Match(line);
            if (mExec.Success)
            {
                var isEarly = !string.IsNullOrEmpty(mExec.Groups[1].Value);
                var toolName = mExec.Groups[2].Value;
                var args = mExec.Groups[3].Value;
                RecordToolInvocation(toolName, args, isEarly);
                return;
            }

            if (ToolFailureRegex().IsMatch(line))
            {
                _toolFailures++;
                return;
            }

            if (line.Contains("ToolResultsCleared", StringComparison.Ordinal))
            {
                _clearingEvents++;
                return;
            }

            if (line.Contains("CompressionCommitted", StringComparison.Ordinal)
                || line.Contains("Layer-2 compression completed", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Glaux chapter sealed", StringComparison.OrdinalIgnoreCase))
            {
                _compactionEvents++;
                return;
            }

            if (line.Contains("exceeded the context budget and was compressed", StringComparison.Ordinal))
            {
                _truncatedToolOutputs++;
                return;
            }

            if (line.Contains("FileSystem SearchInDirectory finished:", StringComparison.Ordinal)
                && line.Contains("Truncated=true", StringComparison.OrdinalIgnoreCase))
            {
                _searchTruncatedEvents++;
                _lastEventWasSearchTruncated = true;
            }
        }
    }

    public EfficiencyTurnTelemetry BuildTelemetry(
        int turnIndex,
        string userPrompt,
        string replyText,
        bool succeeded,
        bool timedOut,
        string? error,
        ExecutionTimelineSnapshot? timeline,
        int softRoundBudget,
        string? expectedPreferredTool,
        bool factPassed,
        List<string> factChecks,
        double? fallbackWallMs = null)
    {
        lock (_gate)
        {
            var wallMs = fallbackWallMs ?? _wallClock.Elapsed.TotalMilliseconds;
            var spans = timeline?.Spans ?? [];

            double prepMs = 0;
            double llmTotalMs = 0;
            double maxRoundLlmMs = 0;
            double toolTotalMs = 0;
            double? timelineFirstTextMs = null;
            int timelineRounds = 0;
            int timelineToolCalls = 0;
            long tlInput = 0, tlCached = 0, tlOutput = 0;
            int slowToolsOver5s = 0;

            foreach (var s in spans)
            {
                var durMs = s.EndUs.HasValue ? Math.Max(0, (s.EndUs.Value - s.StartUs) / 1000.0) : 0;
                switch (s.Kind)
                {
                    case ExecutionTimelineKind.Preparation:
                        prepMs += durMs;
                        break;
                    case ExecutionTimelineKind.ModelRequest:
                        timelineRounds++;
                        llmTotalMs += durMs;
                        if (durMs > maxRoundLlmMs) maxRoundLlmMs = durMs;
                        if (s.FirstTextUs.HasValue && timelineFirstTextMs == null)
                            timelineFirstTextMs = s.FirstTextUs.Value / 1000.0;
                        tlInput += s.InputTokens ?? 0;
                        tlCached += s.CachedInputTokens ?? 0;
                        tlOutput += s.OutputTokens ?? 0;
                        break;
                    case ExecutionTimelineKind.ToolCall:
                        timelineToolCalls++;
                        toolTotalMs += durMs;
                        if (durMs >= 5000) slowToolsOver5s++;
                        break;
                    case ExecutionTimelineKind.Compression:
                        if (_compactionEvents == 0) _compactionEvents++;
                        break;
                }
            }

            var rounds = Math.Max(timelineRounds, _currentRound);
            var inputTokens = _logInputTokens > 0 ? _logInputTokens : tlInput;
            var cachedTokens = _logCachedTokens > 0 ? _logCachedTokens : tlCached;
            var outputTokens = _logOutputTokens > 0 ? _logOutputTokens : tlOutput;
            var reasoningTokens = _logReasoningTokens;

            var toolSeq = _toolInvocations.Select(t => t.ToolName).ToList();
            var toolTotal = Math.Max(toolSeq.Count, timelineToolCalls);
            var shellCount = toolSeq.Count(n => string.Equals(n, "execute_terminal_command", StringComparison.OrdinalIgnoreCase));
            var deferredDiscovery = toolSeq.Count(n =>
                string.Equals(n, "search_tools", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "get_tool_schema", StringComparison.OrdinalIgnoreCase));

            var redundantCount = CountRedundantToolCalls(_toolInvocations.Select(t => t.NormalizedKey).ToList());
            var ttfvtMs = _ttfvtMs ?? timelineFirstTextMs;
            var silentWaitRatio = wallMs > 0
                ? Math.Round(Math.Clamp((ttfvtMs ?? wallMs) / wallMs, 0.0, 1.0), 3)
                : 0.0;

            var cacheHitPct = inputTokens > 0 ? Math.Round(100.0 * cachedTokens / inputTokens, 1) : 0.0;
            var reasoningRatioPct = outputTokens > 0 ? Math.Round(100.0 * reasoningTokens / outputTokens, 1) : 0.0;
            var outputTps = llmTotalMs > 10 ? Math.Round(outputTokens / (llmTotalMs / 1000.0), 1) : 0.0;
            var broadTotal = _broadScanCount + slowToolsOver5s;

            var tags = DiagnoseTurn(
                turnIndex,
                rounds,
                softRoundBudget,
                toolTotal,
                shellCount,
                _earlyLaunchedTotal,
                redundantCount,
                broadTotal,
                _sawSearchTruncatedThenShell,
                expectedPreferredTool,
                toolSeq,
                reasoningTokens,
                reasoningRatioPct,
                cacheHitPct,
                ttfvtMs,
                silentWaitRatio,
                timedOut);

            var preview = (replyText ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (preview.Length > 180) preview = preview[..180] + "…";

            return new EfficiencyTurnTelemetry(
                TurnIndex: turnIndex,
                UserPrompt: userPrompt,
                Succeeded: succeeded,
                TimedOut: timedOut,
                Error: error,
                WallMs: Math.Round(wallMs, 1),
                PrepMs: Math.Round(prepMs, 1),
                LlmTotalMs: Math.Round(llmTotalMs, 1),
                ToolTotalMs: Math.Round(toolTotalMs, 1),
                TtfrtMs: _ttfrtMs.HasValue ? Math.Round(_ttfrtMs.Value, 1) : null,
                TtfvtMs: ttfvtMs.HasValue ? Math.Round(ttfvtMs.Value, 1) : null,
                SilentWaitRatio: silentWaitRatio,
                MaxRoundLlmMs: Math.Round(maxRoundLlmMs, 1),
                LlmRounds: rounds,
                ToolCallsTotal: toolTotal,
                EarlyLaunchedCount: _earlyLaunchedTotal,
                ShellToolCount: shellCount,
                RedundantToolCalls: redundantCount,
                DeferredDiscoveryCalls: deferredDiscovery,
                ToolFailures: _toolFailures,
                ClearingEvents: _clearingEvents,
                CompactionEvents: _compactionEvents,
                TruncatedToolOutputs: _truncatedToolOutputs,
                SearchTruncatedEvents: _searchTruncatedEvents,
                BroadScanCount: broadTotal,
                InputTokens: inputTokens,
                CachedTokens: cachedTokens,
                OutputTokens: outputTokens,
                ReasoningTokens: reasoningTokens,
                VisibleReplyChars: replyText?.Length ?? 0,
                OutputTps: outputTps,
                CacheHitPct: cacheHitPct,
                ReasoningRatioPct: reasoningRatioPct,
                FactPassed: factPassed,
                FactChecks: factChecks,
                DiagnosticTags: tags,
                ToolSequence: toolSeq,
                ReplyPreview: preview);
        }
    }

    internal static List<string> DiagnoseTurn(
        int turnIndex,
        int rounds,
        int softRoundBudget,
        int toolTotal,
        int shellCount,
        int earlyLaunched,
        int redundantCount,
        int broadScanCount,
        bool sawSearchTruncatedThenShell,
        string? expectedPreferredTool,
        IReadOnlyList<string> toolSeq,
        long reasoningTokens,
        double reasoningRatioPct,
        double cacheHitPct,
        double? ttfvtMs,
        double silentWaitRatio,
        bool timedOut)
    {
        var tags = new List<string>();
        if (timedOut) tags.Add("TURN_TIMEOUT");
        if (softRoundBudget > 0 && rounds > softRoundBudget) tags.Add("SPIRAL_HIGH_ROUNDS");
        if (redundantCount >= 2) tags.Add("REDUNDANT_TOOL_LOOP");
        if (broadScanCount > 0) tags.Add("BROAD_FS_SCAN");
        if (sawSearchTruncatedThenShell) tags.Add("SEARCH_TRUNCATED_TO_SHELL");
        if (!string.IsNullOrEmpty(expectedPreferredTool))
        {
            var usedPreferred = toolSeq.Any(t => string.Equals(t, expectedPreferredTool, StringComparison.OrdinalIgnoreCase));
            var shellBeforePreferred = toolSeq.TakeWhile(t => !string.Equals(t, expectedPreferredTool, StringComparison.OrdinalIgnoreCase))
                .Count(t => string.Equals(t, "execute_terminal_command", StringComparison.OrdinalIgnoreCase));
            if ((!usedPreferred && shellCount >= 2) || shellBeforePreferred >= 3)
                tags.Add("DEFERRED_TOOL_BYPASSED");
        }
        if ((reasoningRatioPct >= 75.0 && reasoningTokens >= 1500) || (toolTotal == 0 && reasoningTokens >= 100 && softRoundBudget <= 1))
            tags.Add("REASONING_BLOAT");
        if (toolTotal >= 4 && shellCount * 100 / toolTotal >= 60 && earlyLaunched == 0)
            tags.Add("SERIAL_SHELL_BOTTLENECK");
        if (turnIndex >= 2 && cacheHitPct < 60.0)
            tags.Add("CACHE_DROP");
        if (ttfvtMs.HasValue && ttfvtMs.Value >= 15_000 && silentWaitRatio >= 0.75)
            tags.Add("LONG_SILENT_WAIT");
        return tags;
    }

    internal static int CountRedundantToolCalls(IReadOnlyList<string> normalizedKeys)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dup = 0;
        foreach (var key in normalizedKeys)
        {
            if (string.IsNullOrEmpty(key)) continue;
            if (!seen.Add(key)) dup++;
        }
        return dup;
    }

    internal static string UnwrapInvokeToolName(string toolName, string argsJson, out string effectiveArgs)
    {
        effectiveArgs = argsJson;
        if (!string.Equals(toolName, "invoke_tool", StringComparison.OrdinalIgnoreCase))
            return toolName;
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                string? target = null;
                foreach (var k in new[] { "tool_name", "name", "toolName" })
                {
                    if (doc.RootElement.TryGetProperty(k, out var prop) && prop.ValueKind == JsonValueKind.String)
                    {
                        target = prop.GetString();
                        break;
                    }
                }
                if (!string.IsNullOrWhiteSpace(target))
                {
                    if (doc.RootElement.TryGetProperty("arguments", out var inner))
                        effectiveArgs = inner.GetRawText();
                    return target;
                }
            }
        }
        catch
        {
            // Keep original when log preview is truncated.
        }
        return toolName;
    }

    internal static string NormalizeToolKey(string toolName, string args)
    {
        var clean = Regex.Replace(args ?? string.Empty, @"\s+", " ").Trim();
        // Normalize trivial pipe/head/cut suffixes so repeated grep variants on the same target are caught.
        clean = Regex.Replace(clean, @"\|\s*(head|tail|cut)\b[^""}]*", "", RegexOptions.IgnoreCase);
        if (clean.Length > 120) clean = clean[..120];
        return $"{toolName}:{clean}";
    }

    internal static bool IsBroadShellScan(string args)
    {
        if (string.IsNullOrWhiteSpace(args)) return false;
        return Regex.IsMatch(args, @"\bfind\s+/\s", RegexOptions.IgnoreCase)
               || Regex.IsMatch(args, @"\bfind\s+/\s*-name", RegexOptions.IgnoreCase)
               || (args.Contains("grep -r", StringComparison.OrdinalIgnoreCase)
                   && args.Contains(" .", StringComparison.Ordinal)
                   && !args.Contains("--exclude-dir", StringComparison.OrdinalIgnoreCase));
    }
}
