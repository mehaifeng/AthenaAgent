using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Athena.UI.Services;

/// <summary>
/// 状态感知的重复失败卡死检测器（完整替代旧两表启发式熔断器）。
///
/// 解决两类真实问题：
/// 1. 防止模型原地空转：在环境状态未发生任何变化时，连续多次原样重发同一失败调用会被立即熔断；
/// 2. 绝不误杀正常调试迭代：
///    - 任何成功的写文件/改文件/执行变更命令都会推进状态纪元，自动清空非永久性的同参失败计数，
///      支持“改代码 → 重跑同一条 pytest / 编译命令”多轮迭代；
///    - 跨参数工具级连击熔断仅面向改参无法恢复的基础设施/权限/配置故障，绝不对
///      <c>command_nonzero_exit</c>、<c>command_timeout</c>、<c>schema_invalid</c> 或文件编辑匹配失败
///      这类可通过改代码/改参数自救的正常业务结果封杀整个工具。
/// </summary>
public sealed class RepeatedToolFailureGuard
{
    private readonly ConcurrentDictionary<string, int> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ToolErrorStreak> _toolErrorStreaks = new(StringComparer.Ordinal);
    private readonly int _limit;
    private long _stateEpoch;

    public RepeatedToolFailureGuard(int limit = 3)
    {
        _limit = Math.Max(1, limit);
    }

    /// <summary>该调用是否已连续失败到上限、不应再执行（含无进展同参重复或同工具连续不可自救底层故障）。</summary>
    public bool ShouldBlock(string functionName, string? argumentsJson)
        => FailureCount(functionName, argumentsJson) >= _limit
           || GetToolErrorStreak(functionName).Count >= _limit;

    public int FailureCount(string functionName, string? argumentsJson)
        => _failures.TryGetValue(BuildKey(Volatile.Read(ref _stateEpoch), functionName, argumentsJson), out var count)
            ? count
            : 0;

    /// <summary>返回实际触发熔断的连续失败次数（精确同参计数与同工具错误连击取较大值），供日志准确汇报。</summary>
    public int GetBlockingFailureCount(string functionName, string? argumentsJson)
        => Math.Max(FailureCount(functionName, argumentsJson), GetToolErrorStreak(functionName).Count);

    /// <summary>
    /// 记录一次真实执行的结果。被 <see cref="ShouldBlock"/> 拦下的调用不得调用此方法。
    /// 当 <paramref name="mutatedEnvironment"/> 为 <c>true</c> 时，表示外部工作区或进程环境可能已变化，
    /// 会推进状态纪元以允许重新执行先前失败的验证/构建命令。
    /// </summary>
    public void Record(
        string functionName,
        string? argumentsJson,
        bool succeeded,
        string? errorMessage = null,
        string? errorCode = null,
        bool mutatedEnvironment = false)
    {
        var epoch = Volatile.Read(ref _stateEpoch);
        var key = BuildKey(epoch, functionName, argumentsJson);

        if (succeeded)
        {
            _failures.TryRemove(key, out _);
            _toolErrorStreaks.TryRemove(functionName, out _);
            if (mutatedEnvironment)
            {
                AdvanceStateEpoch();
            }
            return;
        }

        _failures.AddOrUpdate(key, 1, static (_, count) => count + 1);

        var normalizedError = NormalizeErrorSignature(errorMessage);
        if (normalizedError.Length > 0 && ShouldTrackToolErrorStreak(errorCode, normalizedError))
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
            // 可通过修改代码或参数自救的错误（非零退出码、超时、schema 校验、文件编辑未命中等）
            // 绝不累积跨参数封杀计数，避免把终端/编辑等通用核心工具永久锁死。
            _toolErrorStreaks.TryRemove(functionName, out _);
        }

        if (mutatedEnvironment)
        {
            // 即使一条有副作用命令返回非零退出码（例如中途写入了部分状态），
            // 也不清除它自身的同参计数，避免原地重复同一条失败写命令绕过熔断；
            // 仅由成功的环境变更操作推进状态纪元。
        }
    }

    private void AdvanceStateEpoch()
    {
        Interlocked.Increment(ref _stateEpoch);
        _failures.Clear();
    }

    /// <summary>
    /// 跨参数工具级连击熔断只面向供应商/网络/运行时/配置/策略拒绝等“改参数也修不好”的底层故障。
    /// 任何由外部代码或入参本身导致的正常业务失败（非零退出码、超时、schema 校验、文件未找到或编辑不匹配）
    /// 都不得触发跨参数封杀。
    /// </summary>
    private static bool ShouldTrackToolErrorStreak(string? errorCode, string normalizedError)
    {
        if (errorCode is "command_nonzero_exit" or "command_timeout" or "schema_invalid" or "tool_skipped_by_steer")
        {
            return false;
        }

        if (normalizedError.StartsWith("Arguments do not match the tool schema:", StringComparison.OrdinalIgnoreCase)
            || normalizedError.StartsWith("Invalid JSON arguments:", StringComparison.OrdinalIgnoreCase)
            || normalizedError.StartsWith("Tool arguments must be a JSON object", StringComparison.OrdinalIgnoreCase)
            || normalizedError.StartsWith("命令执行失败 (ExitCode:", StringComparison.OrdinalIgnoreCase)
            || normalizedError.StartsWith("命令执行超时", StringComparison.OrdinalIgnoreCase)
            || normalizedError.StartsWith("未找到", StringComparison.OrdinalIgnoreCase)
            || normalizedError.StartsWith("Error: file not found", StringComparison.OrdinalIgnoreCase)
            || normalizedError.Contains("not found in file", StringComparison.OrdinalIgnoreCase)
            || normalizedError.Contains("SEARCH", StringComparison.OrdinalIgnoreCase)
            || normalizedError.Contains("匹配", StringComparison.OrdinalIgnoreCase))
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
            return $"Not executed: '{functionName}' already failed {exactCount} times with exactly these arguments without any intervening state change. "
                + "An identical call cannot produce a different result. Re-read the earlier error message, then do one of: "
                + "modify the code/files or arguments first, use a different tool, accept that the goal is already satisfied and move on, "
                + "or stop and tell the user what is blocking you.";
        }

        var streak = GetToolErrorStreak(functionName);
        return $"Not executed: '{functionName}' already failed {streak.Count} consecutive times with the same underlying error ({streak.ErrorSignature}). "
            + "Changing URLs or arguments will not resolve a repeated provider, model, runtime, or configuration error. "
            + "Stop calling this tool and explain the exact error and what the user can check or adjust.";
    }

    private ToolErrorStreak GetToolErrorStreak(string functionName)
        => _toolErrorStreaks.TryGetValue(functionName, out var streak) ? streak : default;

    // 用 NUL 作分隔符：纪元、工具名与参数 JSON 之间不会撞键。
    private static string BuildKey(long epoch, string functionName, string? argumentsJson)
        => epoch.ToString(System.Globalization.CultureInfo.InvariantCulture) + '\0' + functionName + '\0' + (argumentsJson ?? string.Empty);

    private static string NormalizeErrorSignature(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return string.Empty;
        var trimmed = message.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return trimmed.Length <= 180 ? trimmed : trimmed[..180];
    }

    private readonly record struct ToolErrorStreak(string ErrorSignature, int Count);
}
