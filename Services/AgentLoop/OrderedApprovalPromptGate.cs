using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services;

/// <summary>
/// 预裁决调用在等待弹窗槽位期间被用户的中途 Steer 跳过时抛出的受控内部信号。
/// 不记为用户取消，不向 UI 弹出过时审批卡片，而是由调度器回填 <c>tool_skipped_by_steer</c>。
/// </summary>
internal sealed class ApprovalSkippedBySteerException : Exception
{
    public ApprovalSkippedBySteerException()
        : base("Tool approval prompt skipped due to pending mid-turn steer.")
    {
    }
}

/// <summary>
/// 单次工具调用的审批与执行并发协调槽位（经 <see cref="ToolApprovalContext"/> 透传，不改 IFunctionRegistry 签名）。
/// 关键防死锁不变式：
/// 1. 审批模型并发槽（adjudication）仅包裹模型评审网络调用，进入弹窗等待前必须释放；
/// 2. 工具执行并发槽（execution）仅包裹实际执行体，审批等待期间绝不持有；
/// 3. 弹窗槽（prompt）严格按提交序号单调等待（slot[i] 仅等 streamReleased 与 slot[i-1]）。
/// </summary>
public interface IApprovalPromptBarrier
{
    /// <summary>当前回合的预执行是否因流截断或上游断流而被主动中止。</summary>
    bool IsStreamAborted { get; }

    /// <summary>获取审批模型并发槽位（Automatic 模式使用）。</summary>
    ValueTask<IDisposable> AcquireAdjudicationSlotAsync(CancellationToken cancellationToken);

    /// <summary>等待流完好且更早序号完成审批检查点后，获取独占人工弹窗槽位。</summary>
    ValueTask<IDisposable> AcquirePromptSlotAsync(CancellationToken cancellationToken);

    /// <summary>获取工具实际 I/O 执行并发槽位。</summary>
    ValueTask<IDisposable> AcquireExecutionSlotAsync(CancellationToken cancellationToken);

    /// <summary>本调用无需弹窗（Allow / Deny / Blocked / Cancelled / 异常）时立即放行后续序号。</summary>
    void MarkNoPromptNeeded();
}

/// <summary>
/// 单轮工具调用的流闸门 + 严格提交序弹窗闸门。
/// 支持在 SSE 流式接收阶段动态扩展槽位（此时总调用数尚未知晓）。
/// </summary>
public sealed class OrderedApprovalPromptGate : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<int, TaskCompletionSource> _slotResolved = new();
    private readonly TaskCompletionSource _streamReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _promptMutex = new(1, 1);
    private readonly SemaphoreSlim _adjudicationGate;
    private readonly SemaphoreSlim _executionGate;
    private readonly Func<int, bool>? _shouldSkipBeforePrompt;
    private volatile bool _streamAborted;
    private int _disposed;

    public OrderedApprovalPromptGate(
        int maxParallel,
        bool startStreamReleased = false,
        Func<int, bool>? shouldSkipBeforePrompt = null)
    {
        var limit = Math.Max(1, maxParallel);
        _adjudicationGate = new SemaphoreSlim(limit, limit);
        _executionGate = new SemaphoreSlim(limit, limit);
        _shouldSkipBeforePrompt = shouldSkipBeforePrompt;
        if (startStreamReleased)
        {
            _streamReleased.TrySetResult();
        }
    }

    public bool IsStreamAborted => _streamAborted;

    /// <summary>标记模型流因截断/断流被放弃；审计日志据此区分「流中止丢弃」与「用户取消」。</summary>
    public void MarkStreamAborted()
    {
        _streamAborted = true;
    }

    /// <summary>模型流正常结束且参数完整后放行人工弹窗闸门。</summary>
    public void ReleaseStreamGate()
    {
        _streamReleased.TrySetResult();
    }

    /// <summary>为序号 <paramref name="index"/> 创建独立协调槽位。</summary>
    public IApprovalPromptBarrier GetSlot(int index)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        lock (_lock)
        {
            _ = GetOrCreateSlotUnsafe(index);
        }
        return new SlotBarrier(this, index);
    }

    /// <summary>确保序号 <paramref name="index"/> 的审批检查点已释放（幂等），防止后续序号永久阻塞。</summary>
    public void EnsureSlotReleased(int index)
    {
        TaskCompletionSource tcs;
        lock (_lock)
        {
            tcs = GetOrCreateSlotUnsafe(index);
        }
        tcs.TrySetResult();
    }

    private TaskCompletionSource GetOrCreateSlotUnsafe(int index)
    {
        if (!_slotResolved.TryGetValue(index, out var tcs))
        {
            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _slotResolved[index] = tcs;
        }
        return tcs;
    }

    private Task GetSlotTask(int slotIndex)
    {
        lock (_lock)
        {
            return GetOrCreateSlotUnsafe(slotIndex).Task;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _streamReleased.TrySetCanceled();
        lock (_lock)
        {
            foreach (var tcs in _slotResolved.Values)
            {
                tcs.TrySetResult();
            }
        }
        _promptMutex.Dispose();
        _adjudicationGate.Dispose();
        _executionGate.Dispose();
    }

    private sealed class SlotBarrier(OrderedApprovalPromptGate owner, int index) : IApprovalPromptBarrier
    {
        public bool IsStreamAborted => owner._streamAborted;

        public async ValueTask<IDisposable> AcquireAdjudicationSlotAsync(CancellationToken cancellationToken)
        {
            await owner._adjudicationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new ReleaseHandle(() =>
            {
                if (Volatile.Read(ref owner._disposed) == 0)
                {
                    owner._adjudicationGate.Release();
                }
            });
        }

        public async ValueTask<IDisposable> AcquirePromptSlotAsync(CancellationToken cancellationToken)
        {
            await owner._streamReleased.Task.WaitAsync(cancellationToken);
            // 必须等待全部更早序号 0..index-1：中间某个序号直接 Allow (MarkNoPromptNeeded) 不代表它之前的序号已裁决完。
            for (var prev = 0; prev < index; prev++)
            {
                await owner.GetSlotTask(prev).WaitAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (owner._shouldSkipBeforePrompt?.Invoke(index) == true)
            {
                owner.EnsureSlotReleased(index);
                throw new ApprovalSkippedBySteerException();
            }

            await owner._promptMutex.WaitAsync(cancellationToken);
            if (owner._shouldSkipBeforePrompt?.Invoke(index) == true)
            {
                if (Volatile.Read(ref owner._disposed) == 0)
                {
                    owner._promptMutex.Release();
                }
                owner.EnsureSlotReleased(index);
                throw new ApprovalSkippedBySteerException();
            }

            return new ReleaseHandle(() =>
            {
                if (Volatile.Read(ref owner._disposed) == 0)
                {
                    owner._promptMutex.Release();
                }
                owner.EnsureSlotReleased(index);
            });
        }

        public async ValueTask<IDisposable> AcquireExecutionSlotAsync(CancellationToken cancellationToken)
        {
            await owner._executionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new ReleaseHandle(() =>
            {
                if (Volatile.Read(ref owner._disposed) == 0)
                {
                    owner._executionGate.Release();
                }
            });
        }

        public void MarkNoPromptNeeded() => owner.EnsureSlotReleased(index);
    }

    private sealed class ReleaseHandle(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;
        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
