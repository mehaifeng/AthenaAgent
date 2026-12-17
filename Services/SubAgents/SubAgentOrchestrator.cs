using Athena.UI.Models;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.Interfaces;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.SubAgents;

/// <summary>
/// 子代理编排器。负责：批量并行派生子代理、并发上限、副作用串行（全局工具闸）、
/// 取消联动、结果合并回传，以及把每只猫头鹰的实时状态暴露给 UI 绑定。
/// </summary>
public sealed class SubAgentOrchestrator : ISubAgentOrchestrator, IDisposable
{
    private readonly IConfigService _configService;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger _logger;

    // 分类工具闸：仅串行有竞态风险的工具，其余并行。浏览器任务不在其列——每个任务独占
    // 一个隔离的 BrowserContext，让一批子代理排在一个四分钟的浏览器任务后面毫无必要。
    private readonly SemaphoreSlim _writeGate = new(1, 1);    // 文件系统 / 知识库向量库写入互斥

    private SemaphoreSlim? GateFor(string toolName) => SubAgentToolGates.Category(toolName) switch
    {
        ToolGateCategory.Write => _writeGate,
        _ => null
    };

    public ObservableCollection<ISubAgentProgress> ActiveAgents { get; } = new();

    public SubAgentOrchestrator(IConfigService configService, IServiceProvider serviceProvider, ILogger logger)
    {
        _configService = configService;
        _serviceProvider = serviceProvider;
        _logger = logger.ForContext<SubAgentOrchestrator>();
    }

    public async Task<string> DispatchBatchAsync(SubAgentTaskInput[] tasks, CancellationToken cancellationToken)
    {
        if (tasks == null || tasks.Length == 0)
        {
            return "No sub-agent tasks were provided.";
        }

        // 惰性解析 IFunctionRegistry，断开 Registry → SubAgentFunctions → Orchestrator → Registry 的构造环。
        var functionRegistry = _serviceProvider.GetRequiredService<IFunctionRegistry>();
        // 惰性解析猫头鹰工厂：展示层提供实现，编排器不 new ViewModel（同样为了断开
        // Services → ViewModels 的反向依赖）。
        var presenterFactory = _serviceProvider.GetRequiredService<ISubAgentPresenterFactory>();

        var config = _configService.Load();
        var maxParallel = Math.Max(1, config.SubAgentMaxParallel);
        var timeoutSeconds = Math.Max(1, config.SubAgentTimeoutSeconds);
        using var concurrencyGate = new SemaphoreSlim(maxParallel, maxParallel);

        var runs = new List<(ISubAgentProgress Vm, SubAgentTaskInput Task)>(tasks.Length);
        foreach (var task in tasks)
        {
            // 每只猫头鹰一个独立取消源：联动批次令牌（"停止"）+ 自身超时上限。
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            var vm = presenterFactory.Create();
            vm.Title = string.IsNullOrWhiteSpace(task.Title) ? "subtask" : task.Title;
            vm.AgentType = SubAgentTypes.Resolve(task.AgentType).Name;
            vm.State = SubAgentState.Pending;
            vm.CurrentAction = "queued…";
            vm.Cts = cts;
            vm.TimeoutAt = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            runs.Add((vm, task));
            Post(() => ActiveAgents.Add(vm));
        }

        _logger.Information("Sub-agent batch dispatched: {Count} task(s), maxParallel={MaxParallel}, timeoutSeconds={Timeout}", tasks.Length, maxParallel, timeoutSeconds);

        var running = runs.Select(async run =>
        {
            var acquired = false;
            try
            {
                await concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
                _logger.Information(
                    "SubAgent starting: Title={Title}, AgentType={AgentType}, TimeoutAt={TimeoutAt:o}",
                    run.Task.Title, run.Task.AgentType, run.Vm.TimeoutAt);
                var loopEngine = _serviceProvider.GetService<AgentLoopEngine>();
                var shellSessions = _serviceProvider.GetService<IAgentShellSessionService>();
                var runner = new SubAgentRunner(_configService, functionRegistry, _logger, loopEngine, shellSessions);
                return await runner.RunAsync(run.Task, run.Vm, GateFor, Post, run.Vm.Cts!.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.Information("SubAgent cancelled before start: Title={Title}", run.Task.Title);
                var summary = acquired ? "Cancelled." : "Cancelled (queued, did not start before interruption).";
                Post(() =>
                {
                    run.Vm.State = SubAgentState.Cancelled;
                    run.Vm.CurrentAction = "cancelled";
                    run.Vm.ResultSummary = summary;
                });
                return new SubAgentResult
                {
                    Title = run.Task.Title,
                    AgentType = run.Task.AgentType,
                    Success = false,
                    Summary = summary
                };
            }
            finally
            {
                if (acquired)
                {
                    concurrencyGate.Release();
                }
            }
        }).ToList();

        SubAgentResult[] results;
        try
        {
            results = await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 保底：即使某个任务在极罕见边界抛出了未捕获的取消，也保留其余已完成/部分完成的子代理结果。
            results = new SubAgentResult[runs.Count];
            for (var i = 0; i < runs.Count; i++)
            {
                results[i] = running[i].IsCompletedSuccessfully
                    ? running[i].Result
                    : new SubAgentResult
                    {
                        Title = runs[i].Task.Title,
                        AgentType = runs[i].Task.AgentType,
                        Success = false,
                        Summary = "Cancelled."
                    };
            }
        }

        var succeeded = results.Count(r => r.Success);
        var failed = results.Length - succeeded;
        _logger.Information(
            "SubAgent batch completed: Total={Total}, Succeeded={Succeeded}, Failed={Failed}",
            results.Length, succeeded, failed);

        return MergeResults(results);
    }

    public void ClearCompleted()
    {
        Post(() =>
        {
            for (var i = ActiveAgents.Count - 1; i >= 0; i--)
            {
                var state = ActiveAgents[i].State;
                if (state is SubAgentState.Done or SubAgentState.Error or SubAgentState.Cancelled)
                {
                    ActiveAgents[i].Dispose();
                    ActiveAgents.RemoveAt(i);
                }
            }
        });
    }

    private static string MergeResults(SubAgentResult[] results)
    {
        var sb = new StringBuilder();
        sb.Append("Dispatched ").Append(results.Length).Append(" sub-agent(s). Results below.\n");
        for (var i = 0; i < results.Length; i++)
        {
            var r = results[i];
            sb.Append("\n--- [").Append(i + 1).Append("] ").Append(r.Title)
              .Append(" (").Append(r.AgentType).Append(") — ")
              .Append(r.Success ? "OK" : "FAILED").Append(" ---\n")
              .Append(r.Summary).Append('\n');
        }
        return sb.ToString();
    }

    // 所有对 ObservableCollection / ViewModel 的写操作都经 UI 线程，保证 Avalonia 绑定线程安全。
    private static void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    public void Dispose()
    {
        _writeGate.Dispose();
    }
}
