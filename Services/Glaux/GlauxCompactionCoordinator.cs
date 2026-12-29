using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 永续单对话专属压缩协调器：
/// 1) Layer-1 零成本清理热尾之外的旧工具载荷；
/// 2) Layer-2 滑动热尾封存：始终完整保留最近 <c>SlidingTailRounds</c> 轮对话（绝不拆散 tool_calls 与 tool 结果配对），
///    仅把更早的消息封存为不可变冷章节（Chapter），将滚动工作摘要控制在有界长度内；
/// 3) 封存后立即驱动 <see cref="IGlauxMemoryIndexService"/> 索引原文，确保摘要轻装而原话永不丢失。
/// </summary>
public sealed class GlauxCompactionCoordinator : IGlauxCompactionCoordinator
{
    private const int MaxRollingSummaryChars = 9_000;

    private readonly IGlauxThreadStore _threadStore;
    private readonly IGlauxMemoryIndexService _memoryIndex;
    private readonly IConfigService _configService;
    private readonly ILogger _logger;

    public GlauxCompactionCoordinator(
        IGlauxThreadStore threadStore,
        IGlauxMemoryIndexService memoryIndex,
        IConfigService configService,
        ILogger logger)
    {
        _threadStore = threadStore ?? throw new ArgumentNullException(nameof(threadStore));
        _memoryIndex = memoryIndex ?? throw new ArgumentNullException(nameof(memoryIndex));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _logger = logger.ForContext<GlauxCompactionCoordinator>();
    }

    public async Task<int> ClearOldToolResultsAsync(
        int keepRecentRounds,
        int minToolResultChars = 1500,
        CancellationToken cancellationToken = default)
    {
        var active = await _threadStore.GetActiveContextMessagesAsync(cancellationToken).ConfigureAwait(false);
        if (active.Count == 0) return 0;

        var tailStartIdx = ComputeSafeTailStartIndex(active, Math.Max(1, keepRecentRounds));
        if (tailStartIdx <= 0) return 0;

        var toClear = new List<string>();
        for (var i = 0; i < tailStartIdx; i++)
        {
            var m = active[i];
            if (m.IsClearedToolResult) continue;
            if ((m.Kind == GlauxMessageKind.Tool || string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase))
                && (m.Content?.Length ?? 0) >= minToolResultChars)
            {
                toClear.Add(m.Id);
            }
        }

        if (toClear.Count > 0)
        {
            await _threadStore.MarkToolResultsClearedAsync(toClear, cancellationToken).ConfigureAwait(false);
            _logger.Information("Glaux Layer-1 cleared {Count} old tool results outside hot tail", toClear.Count);
        }
        return toClear.Count;
    }

    public async Task<GlauxCompactionOutcome> CompactIfNeededAsync(
        long preCompressionTokens,
        Func<string?, IReadOnlyList<GlauxMessageRecord>, CancellationToken, Task<string>> summarizeAsync,
        string? focusHint = null,
        int? keepTailRoundsOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(summarizeAsync);
        var active = await _threadStore.GetActiveContextMessagesAsync(cancellationToken).ConfigureAwait(false);
        if (active.Count == 0)
        {
            return new GlauxCompactionOutcome(false, null, 0, 0, 0, null, "No active messages to compact.");
        }

        var keepRounds = keepTailRoundsOverride
            ?? Math.Clamp(_configService.Load().Glaux?.SlidingTailRounds ?? 8, 2, 30);

        var clearedCount = await ClearOldToolResultsAsync(keepRounds, cancellationToken: cancellationToken).ConfigureAwait(false);
        var tailStartIdx = ComputeSafeTailStartIndex(active, keepRounds);
        if (tailStartIdx <= 0)
        {
            return new GlauxCompactionOutcome(
                false, null, 0, active.Count, clearedCount,
                await _threadStore.GetRollingSummaryAsync(cancellationToken).ConfigureAwait(false),
                "Active history fits within the sliding hot tail.");
        }

        var toSeal = active.Take(tailStartIdx).ToList();
        var retainedCount = active.Count - toSeal.Count;
        var existingSummary = await _threadStore.GetRollingSummaryAsync(cancellationToken).ConfigureAwait(false);

        var rawSummary = await summarizeAsync(existingSummary, toSeal, cancellationToken).ConfigureAwait(false);
        var boundedSummary = BoundSummary(rawSummary);
        var chapterId = $"chap-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var chapter = new GlauxChapterRecord(
            ChapterId: chapterId,
            StartSeqId: toSeal[0].SeqId,
            EndSeqId: toSeal[^1].SeqId,
            MessageCount: toSeal.Count,
            CreatedAtUtc: DateTimeOffset.UtcNow,
            Summary: boundedSummary,
            PreCompressionTokens: Math.Max(0, preCompressionTokens),
            FocusHint: string.IsNullOrWhiteSpace(focusHint) ? null : focusHint.Trim());

        await _threadStore.SealChapterAsync(
            chapter,
            toSeal.Select(m => m.SeqId).ToArray(),
            boundedSummary,
            cancellationToken).ConfigureAwait(false);

        // 封存后立即确保原文进入混合回忆索引，保证摘要轻量化但原话随时可查。
        await _memoryIndex.IndexPendingAsync(cancellationToken).ConfigureAwait(false);

        _logger.Information(
            "Glaux compacted {Sealed} messages into chapter {ChapterId}, retaining {Tail} hot-tail messages",
            toSeal.Count, chapterId, retainedCount);

        return new GlauxCompactionOutcome(
            true, chapterId, toSeal.Count, retainedCount, clearedCount, boundedSummary, null);
    }

    /// <summary>
    /// 从尾部向前数 <paramref name="keepRounds"/> 轮（每条非工具的 user 或主动卡片视为一个自然回合边界），
    /// 并确保切点永远不会落在 assistant(tool_calls) 与其后续 tool 结果中间。
    /// </summary>
    internal static int ComputeSafeTailStartIndex(IReadOnlyList<GlauxMessageRecord> active, int keepRounds)
    {
        var boundaryIndices = new List<int>();
        for (var i = 0; i < active.Count; i++)
        {
            var m = active[i];
            if (string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                || m.Kind is GlauxMessageKind.ProactiveCard or GlauxMessageKind.BriefingCard or GlauxMessageKind.SystemEventCard)
            {
                boundaryIndices.Add(i);
            }
        }

        if (boundaryIndices.Count <= keepRounds) return 0;

        var candidate = boundaryIndices[^keepRounds];
        // 防御性校准：如果切点恰好落在 tool 消息上，往前退到最近的合法边界。
        while (candidate > 0
               && (active[candidate].Kind == GlauxMessageKind.Tool
                   || string.Equals(active[candidate].Role, "tool", StringComparison.OrdinalIgnoreCase)))
        {
            candidate--;
        }
        return candidate;
    }

    private static string BoundSummary(string? summary)
    {
        var text = (summary ?? string.Empty).Trim();
        if (text.Length <= MaxRollingSummaryChars) return text;
        return text[..MaxRollingSummaryChars] + "\n…[older details archived verbatim; use glaux_recall_history to retrieve]";
    }
}
