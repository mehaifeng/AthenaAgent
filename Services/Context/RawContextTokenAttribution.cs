using Athena.UI.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Athena.UI.Services.Context;

/// <summary>
/// 原始上下文视图中单条消息对应的 API 实测 Token 展示信息。
/// 所有数值均严格源自供应商回报的 <see cref="ContextAnchorRecord"/>，绝不进行本地字符估算。
/// </summary>
public readonly record struct RawContextTokenBadge(
    long ReportedTokens,
    string DisplayText,
    string Tooltip);

/// <summary>
/// 将会话已保存的 API 实测用量锚点（<see cref="ContextAnchorRecord"/>）映射到
/// <see cref="ConversationContext.Messages"/> 的逐条索引，供「原始上下文」视图展示真实 Token 数。
/// </summary>
public static class RawContextTokenAttribution
{
    public static IReadOnlyDictionary<int, RawContextTokenBadge> Resolve(
        IReadOnlyList<ContextMessage> contextMessages,
        IReadOnlyList<ContextAnchorRecord>? anchors,
        Func<string, string, string>? localize = null)
    {
        var result = new Dictionary<int, RawContextTokenBadge>();
        if (contextMessages == null || contextMessages.Count == 0 || anchors == null || anchors.Count == 0)
        {
            return result;
        }

        string L(string key, string fallback) => localize?.Invoke(key, fallback) ?? fallback;

        // 1. 仅保留前缀长度合法且消息 ID 摘要逐条匹配当前上下文的权威锚点；同前缀取最新观测。
        var validByPrefix = new Dictionary<int, ContextAnchorRecord>();
        foreach (var anchor in anchors)
        {
            if (anchor.PrefixMessageCount <= 0
                || anchor.PrefixMessageCount > contextMessages.Count
                || anchor.InputTokens <= 0)
            {
                continue;
            }

            if (!string.Equals(
                    ContextAnchorLedger.ComputePrefixDigest(contextMessages, anchor.PrefixMessageCount),
                    anchor.PrefixDigest,
                    StringComparison.Ordinal))
            {
                continue;
            }

            if (!validByPrefix.TryGetValue(anchor.PrefixMessageCount, out var existing)
                || anchor.ObservedAtUtc > existing.ObservedAtUtc
                || (anchor.ObservedAtUtc == existing.ObservedAtUtc && anchor.Revision >= existing.Revision))
            {
                validByPrefix[anchor.PrefixMessageCount] = anchor;
            }
        }

        if (validByPrefix.Count == 0)
        {
            return result;
        }

        var ordered = validByPrefix.Values
            .OrderBy(a => a.PrefixMessageCount)
            .ToList();

        // 2. 每次请求紧随前缀之后产出的助手消息：OutputTokens 即该条助手回复的精确 API 返回值。
        foreach (var anchor in ordered)
        {
            var assistantIndex = anchor.PrefixMessageCount;
            if (anchor.OutputTokens > 0
                && assistantIndex < contextMessages.Count
                && string.Equals(contextMessages[assistantIndex].Role, "assistant", StringComparison.Ordinal))
            {
                var label = string.Format(
                    CultureInfo.CurrentCulture,
                    L("ContextInspector.Raw.TokenOutput", "Output {0:N0} tokens"),
                    anchor.OutputTokens);
                var tooltip = string.Format(
                    CultureInfo.CurrentCulture,
                    L("ContextInspector.Raw.TokenOutputTooltip", "API-reported output for this assistant message: {0:N0} tokens"),
                    anchor.OutputTokens);
                result[assistantIndex] = new RawContextTokenBadge(anchor.OutputTokens, label, tooltip);
            }
        }

        // 3. 每次请求前缀的边界消息（通常为触发该轮请求的 user 或 tool 消息）：
        //    当与前一个同 regime（相同 ProfileKey + FixedOverheadFingerprint）锚点相邻时，
        //    InputTokens 差值即为精确的 API 新增输入量；否则展示该轮 API 返回的累计输入量。
        ContextAnchorRecord? previousAnchor = null;
        foreach (var anchor in ordered)
        {
            var boundaryIndex = anchor.PrefixMessageCount - 1;
            var cachedSuffix = anchor.CachedInputTokens > 0
                ? string.Format(
                    CultureInfo.CurrentCulture,
                    L("ContextInspector.Raw.TokenCachedSuffix", "; cached {0:N0} tokens"),
                    anchor.CachedInputTokens)
                : string.Empty;

            if (!result.ContainsKey(boundaryIndex))
            {
                var sameRegime = previousAnchor != null
                                 && string.Equals(previousAnchor.ProfileKey, anchor.ProfileKey, StringComparison.Ordinal)
                                 && string.Equals(previousAnchor.FixedOverheadFingerprint, anchor.FixedOverheadFingerprint, StringComparison.Ordinal);

                if (sameRegime && previousAnchor != null && anchor.InputTokens > previousAnchor.InputTokens)
                {
                    var delta = anchor.InputTokens - previousAnchor.InputTokens;
                    var stepMessages = anchor.PrefixMessageCount - previousAnchor.PrefixMessageCount;
                    if (stepMessages == 1)
                    {
                        var label = string.Format(
                            CultureInfo.CurrentCulture,
                            L("ContextInspector.Raw.TokenInputDeltaSingle", "+{0:N0} tokens (total {1:N0})"),
                            delta,
                            anchor.InputTokens);
                        var tooltip = string.Format(
                            CultureInfo.CurrentCulture,
                            L("ContextInspector.Raw.TokenInputDeltaSingleTooltip", "API-reported input for this message: +{0:N0} tokens; cumulative request input: {1:N0} tokens"),
                            delta,
                            anchor.InputTokens) + cachedSuffix;
                        result[boundaryIndex] = new RawContextTokenBadge(delta, label, tooltip);
                    }
                    else
                    {
                        var label = string.Format(
                            CultureInfo.CurrentCulture,
                            L("ContextInspector.Raw.TokenInputDeltaGroup", "+{0:N0} this round · {1:N0} total tokens"),
                            delta,
                            anchor.InputTokens);
                        var tooltip = string.Format(
                            CultureInfo.CurrentCulture,
                            L("ContextInspector.Raw.TokenInputDeltaGroupTooltip", "API-reported input growth since the previous request: +{0:N0} tokens (includes prior reply and new messages); cumulative request input: {1:N0} tokens"),
                            delta,
                            anchor.InputTokens) + cachedSuffix;
                        result[boundaryIndex] = new RawContextTokenBadge(delta, label, tooltip);
                    }
                }
                else
                {
                    var label = string.Format(
                        CultureInfo.CurrentCulture,
                        L("ContextInspector.Raw.TokenInputCumulative", "Input {0:N0} tokens"),
                        anchor.InputTokens);
                    var tooltip = string.Format(
                        CultureInfo.CurrentCulture,
                        L("ContextInspector.Raw.TokenInputCumulativeTooltip", "API-reported total request input through this message: {0:N0} tokens (includes system prompt and tool declarations)"),
                        anchor.InputTokens) + cachedSuffix;
                    result[boundaryIndex] = new RawContextTokenBadge(anchor.InputTokens, label, tooltip);
                }
            }

            previousAnchor = anchor;
        }

        return result;
    }
}
