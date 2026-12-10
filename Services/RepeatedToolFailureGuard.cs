using System;
using System.Collections.Concurrent;

namespace Athena.UI.Services;

/// <summary>
/// 重复失败熔断器。
///
/// 模型拿到一个它读不懂的失败时，最常见的反应是把同一个调用原样重发。参数一字未改，
/// 结果必然一模一样，于是一轮轮空转——实测一次 create_directory
/// 的误报失败烧掉了 30 多轮模型调用。
///
/// 工具循环不设轮数上限；这里阻止重复执行同一个失败调用，并告诉模型该换路子。
/// 只统计失败：重复成功是正常的（幂等工具、分批写入），一旦成功就清零，
/// 免得早先的偶发失败在后面误伤同一个调用。
///
/// 并发批次里可能同时跑到同一个键，因此内部用并发字典。
/// </summary>
public sealed class RepeatedToolFailureGuard
{
    private readonly ConcurrentDictionary<string, int> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ToolErrorStreak> _toolErrorStreaks = new(StringComparer.Ordinal);
    private readonly int _limit;

    public RepeatedToolFailureGuard(int limit = 3)
    {
        _limit = Math.Max(1, limit);
    }

    /// <summary>该调用是否已连续失败到上限、不应再执行（含同参数重复或同工具连续相同底层错误）。</summary>
    public bool ShouldBlock(string functionName, string? argumentsJson)
        => FailureCount(functionName, argumentsJson) >= _limit
           || GetToolErrorStreak(functionName).Count >= _limit;

    public int FailureCount(string functionName, string? argumentsJson)
        => _failures.TryGetValue(BuildKey(functionName, argumentsJson), out var count) ? count : 0;

    /// <summary>返回实际触发熔断的连续失败次数（精确同参计数与同工具错误连击取较大值），供日志准确汇报。</summary>
    public int GetBlockingFailureCount(string functionName, string? argumentsJson)
        => Math.Max(FailureCount(functionName, argumentsJson), GetToolErrorStreak(functionName).Count);

    /// <summary>记录一次真实执行的结果。被 <see cref="ShouldBlock"/> 拦下的调用不得调用此方法。</summary>
    public void Record(string functionName, string? argumentsJson, bool succeeded, string? errorMessage = null)
    {
        var key = BuildKey(functionName, argumentsJson);
        if (succeeded)
        {
            _failures.TryRemove(key, out _);
            _toolErrorStreaks.TryRemove(functionName, out _);
            return;
        }

        _failures.AddOrUpdate(key, 1, static (_, count) => count + 1);

        var normalizedError = NormalizeErrorSignature(errorMessage);
        if (normalizedError.Length > 0 && ShouldTrackToolErrorStreak(functionName, normalizedError))
        {
            _toolErrorStreaks.AddOrUpdate(
                functionName,
                _ => new ToolErrorStreak(normalizedError, 1),
                (_, prev) => string.Equals(prev.ErrorSignature, normalizedError, StringComparison.Ordinal)
                    ? new ToolErrorStreak(normalizedError, prev.Count + 1)
                    : new ToolErrorStreak(normalizedError, 1));
        }
        else
        {
            // 参数/格式/编辑匹配类错误可通过修改参数自救，不能因换文件/改参数仍命中同类错误而永久封杀该工具；
            // 同参数一字未改的重试仍由上方 _failures 精确拦截。
            _toolErrorStreaks.TryRemove(functionName, out _);
        }
    }

    /// <summary>
    /// 跨参数工具级连击熔断只面向供应商/网络/运行时/配置等“改参数也修不好”的底层故障，
    /// 不得误伤本地文件编辑或参数 Schema 校验这类改参即可恢复的错误。
    /// </summary>
    private static bool ShouldTrackToolErrorStreak(string functionName, string normalizedError)
    {
        if (normalizedError.StartsWith("Arguments do not match the tool schema:", StringComparison.OrdinalIgnoreCase)
            || normalizedError.StartsWith("Invalid JSON arguments:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(functionName, "modify_system_file", StringComparison.OrdinalIgnoreCase)
            && !normalizedError.StartsWith("Security blocked:", StringComparison.OrdinalIgnoreCase)
            && !normalizedError.StartsWith("Operation denied:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>给模型的说明：说清没有执行、为什么重试没用、以及有哪些出路。</summary>
    public string BuildBlockedMessage(string functionName, string? argumentsJson)
    {
        var exactCount = FailureCount(functionName, argumentsJson);
        if (exactCount >= _limit)
        {
            return $"Not executed: '{functionName}' already failed {exactCount} times with exactly these arguments. "
                + "An identical call cannot produce a different result. Re-read the earlier error message, then do one of: "
                + "change the arguments, use a different tool, accept that the goal is already satisfied and move on, "
                + "or stop and tell the user what is blocking you.";
        }

        var streak = GetToolErrorStreak(functionName);
        return $"Not executed: '{functionName}' already failed {streak.Count} consecutive times with the same underlying error ({streak.ErrorSignature}). "
            + "Changing URLs or arguments will not resolve a repeated provider, model, runtime, or configuration error. "
            + "Stop calling this tool and explain the exact error and what the user can check or adjust.";
    }

    private ToolErrorStreak GetToolErrorStreak(string functionName)
        => _toolErrorStreaks.TryGetValue(functionName, out var streak) ? streak : default;

    // 用 NUL 作分隔符：工具名与参数 JSON 都不可能包含它，因此不同调用不会撞键。
    private static string BuildKey(string functionName, string? argumentsJson)
        => functionName + '\0' + (argumentsJson ?? string.Empty);

    private static string NormalizeErrorSignature(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return string.Empty;
        var trimmed = message.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return trimmed.Length <= 180 ? trimmed : trimmed[..180];
    }

    private readonly record struct ToolErrorStreak(string ErrorSignature, int Count);
}
