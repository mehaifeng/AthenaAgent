using System.Diagnostics;
using System.Text;
using Athena.BenchCommon;
using Athena.UI.Models;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace Athena.HarnessEfficiencyBench;

public interface IChannelSessionAdapter : IAsyncDisposable
{
    BenchChannel Channel { get; }
    SeededEfficiencyWorld World { get; }
    Task<EfficiencyTurnTelemetry> ExecuteTurnAsync(
        int turnIndex,
        EfficiencyTurnSpec turnSpec,
        EfficiencyCaseSpec caseSpec,
        int timeoutSeconds,
        IReadOnlyList<string> priorReplies);
}

public sealed class BenchSessionAccessor : IConversationSessionAccessor
{
    private readonly AsyncLocal<string?> _conv = new();
    private readonly AsyncLocal<string?> _ws = new();
    public string? CurrentConversationId => _conv.Value;
    public string? CurrentWorkspaceId => _ws.Value;

    public IDisposable Enter(string conversationId)
    {
        var prev = _conv.Value;
        _conv.Value = conversationId;
        return new ActionDisp(() => _conv.Value = prev);
    }

    public IDisposable EnterWorkspace(string? workspaceId)
    {
        var prev = _ws.Value;
        _ws.Value = workspaceId;
        return new ActionDisp(() => _ws.Value = prev);
    }

    private sealed class ActionDisp(Action a) : IDisposable
    {
        public void Dispose() => a();
    }
}

public static class ChannelAdapterFactory
{
    public static async Task<IChannelSessionAdapter> CreateAsync(
        BenchChannel channel,
        AppConfig baseConfig,
        string repoRoot,
        EfficiencyCaseSpec caseSpec)
    {
        IsolatedBenchPathService? paths = new($"athena-eff-{channel.ToString().ToLowerInvariant()}");
        ServiceProvider? sp = null;
        try
        {
            var sessions = new BenchSessionAccessor();
            var cfg = BenchConfigLoader.Clone(baseConfig);
            cfg.Glaux.Enabled = true;
            cfg.Glaux.FullAutonomyConfirmed = true;
            cfg.Glaux.FullAutonomyConfirmedAtUtc = DateTimeOffset.UtcNow;

            sp = BenchConfigLoader.BuildIsolatedServiceProvider(cfg, paths, services =>
            {
                services.AddSingleton<IConversationSessionAccessor>(sessions);
            });

            // Hard safety assertion: GlauxDatabase MUST live inside the isolated temp root.
            var glauxDb = sp.GetRequiredService<GlauxDatabase>();
            if (!Path.GetFullPath(glauxDb.DatabasePath).StartsWith(Path.GetFullPath(paths.GetAppDataDirectory()), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"FATAL ISOLATION BREACH: GlauxDatabase resolved outside temp dir: {glauxDb.DatabasePath}");
            }

            var world = await EfficiencySeedWorld.SeedAsync(
                paths,
                repoRoot,
                sp.GetRequiredService<IWorkspaceService>(),
                sp.GetRequiredService<IConversationArchiveStore>(),
                sp.GetRequiredService<IKnowledgeBaseService>(),
                sp.GetRequiredService<IUserProfileService>()).ConfigureAwait(false);

            IChannelSessionAdapter adapter = channel switch
            {
                BenchChannel.Glaux => new GlauxSessionAdapter(paths, sp, world),
                BenchChannel.Ergasterion => new MainChatSessionAdapter(BenchChannel.Ergasterion, paths, sp, sessions, world, caseSpec),
                BenchChannel.Peripatos => new MainChatSessionAdapter(BenchChannel.Peripatos, paths, sp, sessions, world, caseSpec),
                _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, null)
            };
            // Ownership transferred to the returned adapter.
            paths = null;
            sp = null;
            return adapter;
        }
        finally
        {
            if (sp != null)
                await BenchConfigLoader.DisposeHostResourcesAsync(sp).ConfigureAwait(false);
            paths?.Dispose();
        }
    }
}

internal sealed class GlauxSessionAdapter(
    IsolatedBenchPathService paths,
    ServiceProvider sp,
    SeededEfficiencyWorld world) : IChannelSessionAdapter
{
    private readonly IGlauxAgentService _glaux = sp.GetRequiredService<IGlauxAgentService>();
    public BenchChannel Channel => BenchChannel.Glaux;
    public SeededEfficiencyWorld World => world;

    public async Task<EfficiencyTurnTelemetry> ExecuteTurnAsync(
        int turnIndex,
        EfficiencyTurnSpec turnSpec,
        EfficiencyCaseSpec caseSpec,
        int timeoutSeconds,
        IReadOnlyList<string> priorReplies)
    {
        var tap = new TurnTelemetryTap();
        using var logAttach = EfficiencyLogTapSink.Instance.Attach(tap);
        var collector = new ExecutionTimelineCollector($"glaux-t{turnIndex}-{Guid.NewGuid():N}", Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow);
        var sw = Stopwatch.StartNew();

        var reply = new StringBuilder();
        var succeeded = false;
        var timedOut = false;
        string? errText = null;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            var result = await _glaux.SendUserMessageAsync(
                turnSpec.Prompt,
                onEvent: ev =>
                {
                    switch (ev.Kind)
                    {
                        case GlauxStreamEventKind.ReasoningDelta:
                            tap.MarkReasoningDelta();
                            break;
                        case GlauxStreamEventKind.TextDelta:
                            tap.MarkVisibleTextDelta(ev.Text);
                            if (!string.IsNullOrEmpty(ev.Text)) reply.Append(ev.Text);
                            break;
                    }
                },
                attachments: null,
                executionTimeline: collector,
                cancellationToken: cts.Token).ConfigureAwait(false);

            if (reply.Length == 0 && !string.IsNullOrEmpty(result.ReplyText))
                reply.Append(result.ReplyText);

            succeeded = result.Succeeded && !result.WasCancelled;
            if (result.WasCancelled && cts.IsCancellationRequested)
            {
                timedOut = true;
                errText = $"Timeout ({timeoutSeconds}s)";
            }
            else if (!result.Succeeded)
            {
                errText = result.Error ?? "Glaux turn failed";
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            timedOut = true;
            errText = $"Timeout ({timeoutSeconds}s)";
        }
        catch (Exception ex)
        {
            errText = $"{ex.GetType().Name}: {ex.Message}";
        }

        sw.Stop();
        var snap = collector.Complete(
            timedOut ? ExecutionTimelineState.Cancelled : (succeeded ? ExecutionTimelineState.Succeeded : ExecutionTimelineState.Failed));

        var replyText = reply.ToString();
        // Temporary build to get extracted tool sequence for fact evaluator
        var prelim = tap.BuildTelemetry(turnIndex, turnSpec.Prompt, replyText, succeeded, timedOut, errText, snap,
            turnSpec.SoftRoundBudget, caseSpec.ExpectedPreferredTool, true, [], sw.Elapsed.TotalMilliseconds);

        var factCtx = new EfficiencyTurnContext(
            world.RepoRoot,
            world.ScratchWorkspaceRoot,
            world.IsolatedAppDataRoot,
            world.SeededTotalConversations,
            world.SeededErgasterionCount,
            world.SeededPeripatosCount,
            prelim.ToolSequence,
            priorReplies);
        var (factPassed, factChecks) = succeeded
            ? turnSpec.EvaluateFact(replyText, factCtx)
            : (false, [$"[(FAIL)] Turn did not succeed: {errText}"]);

        return prelim with { FactPassed = factPassed, FactChecks = factChecks };
    }

    public async ValueTask DisposeAsync()
    {
        await BenchConfigLoader.DisposeHostResourcesAsync(sp).ConfigureAwait(false);
        paths.Dispose();
    }
}

internal sealed class MainChatSessionAdapter : IChannelSessionAdapter
{
    private readonly IsolatedBenchPathService _paths;
    private readonly ServiceProvider _sp;
    private readonly BenchSessionAccessor _sessions;
    private readonly IChatService _chat;
    private readonly ConversationContext _context;
    private readonly string _convId;
    private readonly string? _wsId;

    public BenchChannel Channel { get; }
    public SeededEfficiencyWorld World { get; }

    public MainChatSessionAdapter(
        BenchChannel channel,
        IsolatedBenchPathService paths,
        ServiceProvider sp,
        BenchSessionAccessor sessions,
        SeededEfficiencyWorld world,
        EfficiencyCaseSpec caseSpec)
    {
        Channel = channel;
        _paths = paths;
        _sp = sp;
        _sessions = sessions;
        World = world;
        _chat = sp.GetRequiredService<IChatService>();
        _convId = $"{channel.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}"[..22];

        if (channel == BenchChannel.Ergasterion)
        {
            var useScratch = caseSpec.NeedsScratchWriteScope;
            _wsId = useScratch ? world.ScratchWorkspaceId : world.RepoWorkspaceId;
            var wsDir = useScratch ? world.ScratchWorkspaceRoot : world.RepoRoot;
            _context = new ConversationContext
            {
                ConversationId = _convId,
                SessionMode = AppMode.Ergasterion,
                WorkspaceId = _wsId,
                WorkspaceDirectoryPath = wsDir
            };
        }
        else
        {
            _context = new ConversationContext
            {
                ConversationId = _convId,
                SessionMode = AppMode.Peripatos
            };
            if (caseSpec.NeedsRepoScope)
            {
                _context.MountedContexts.Add(new SessionContextMount(
                    Id: "mount-repo",
                    Kind: SessionContextMountKind.Directory,
                    Label: "AthenaAgent",
                    TargetPathOrUri: world.RepoRoot,
                    MountedAtUtc: DateTimeOffset.UtcNow));
            }
            if (caseSpec.NeedsScratchWriteScope)
            {
                _context.MountedContexts.Add(new SessionContextMount(
                    Id: "mount-scratch",
                    Kind: SessionContextMountKind.Directory,
                    Label: "BenchScratch",
                    TargetPathOrUri: world.ScratchWorkspaceRoot,
                    MountedAtUtc: DateTimeOffset.UtcNow));
            }
        }
    }

    public async Task<EfficiencyTurnTelemetry> ExecuteTurnAsync(
        int turnIndex,
        EfficiencyTurnSpec turnSpec,
        EfficiencyCaseSpec caseSpec,
        int timeoutSeconds,
        IReadOnlyList<string> priorReplies)
    {
        var tap = new TurnTelemetryTap();
        using var logAttach = EfficiencyLogTapSink.Instance.Attach(tap);
        var collector = new ExecutionTimelineCollector($"{Channel.ToString().ToLowerInvariant()}-t{turnIndex}-{Guid.NewGuid():N}", Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow);
        var sw = Stopwatch.StartNew();

        var reply = new StringBuilder();
        string? providerError = null;
        string? errText = null;
        var timedOut = false;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            var runTask = Task.Run(async () =>
            {
                using var cs = _sessions.Enter(_convId);
                using var ws = _sessions.EnterWorkspace(_wsId);
                await foreach (var delta in _chat.StreamMessageAsync(
                    turnSpec.Prompt,
                    _context,
                    cancellationToken: cts.Token,
                    onReasoningDelta: _ => tap.MarkReasoningDelta(),
                    onProviderError: failure => providerError = $"{failure.Category}: {failure.Message}",
                    executionTimeline: collector))
                {
                    if (!string.IsNullOrEmpty(delta))
                    {
                        tap.MarkVisibleTextDelta(delta);
                        reply.Append(delta);
                    }
                }
            });

            DateTime? cancelGraceDeadlineUtc = null;
            while (!runTask.IsCompleted)
            {
                if (Dispatcher.UIThread.CheckAccess()) Dispatcher.UIThread.RunJobs();
                if (runTask.IsCompleted) break;
                if (cts.IsCancellationRequested)
                {
                    cancelGraceDeadlineUtc ??= DateTime.UtcNow.AddSeconds(15);
                    if (DateTime.UtcNow >= cancelGraceDeadlineUtc.Value)
                    {
                        timedOut = true;
                        errText = $"Timeout ({timeoutSeconds}s; abandoned after 15s cancellation grace)";
                        break;
                    }
                }
                await Task.Delay(20).ConfigureAwait(false);
            }
            if (runTask.IsCompleted)
            {
                await runTask.ConfigureAwait(false);
            }

            if (cts.IsCancellationRequested)
            {
                timedOut = true;
                errText = $"Timeout ({timeoutSeconds}s)";
            }
            else if (providerError != null)
            {
                errText = $"ProviderError ({SecretRedactor.RedactGeneric(providerError)})";
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            timedOut = true;
            errText = $"Timeout ({timeoutSeconds}s)";
        }
        catch (Exception ex)
        {
            errText = $"{ex.GetType().Name}: {ex.Message}";
        }

        sw.Stop();
        var succeeded = errText == null && !timedOut;
        var snap = collector.Complete(
            timedOut ? ExecutionTimelineState.Cancelled : (succeeded ? ExecutionTimelineState.Succeeded : ExecutionTimelineState.Failed));

        var replyText = reply.ToString();
        var prelim = tap.BuildTelemetry(turnIndex, turnSpec.Prompt, replyText, succeeded, timedOut, errText, snap,
            turnSpec.SoftRoundBudget, caseSpec.ExpectedPreferredTool, true, [], sw.Elapsed.TotalMilliseconds);

        var factCtx = new EfficiencyTurnContext(
            World.RepoRoot,
            World.ScratchWorkspaceRoot,
            World.IsolatedAppDataRoot,
            World.SeededTotalConversations,
            World.SeededErgasterionCount,
            World.SeededPeripatosCount,
            prelim.ToolSequence,
            priorReplies);
        var (factPassed, factChecks) = succeeded
            ? turnSpec.EvaluateFact(replyText, factCtx)
            : (false, [$"[(FAIL)] Turn did not succeed: {errText}"]);

        return prelim with { FactPassed = factPassed, FactChecks = factChecks };
    }

    public async ValueTask DisposeAsync()
    {
        await BenchConfigLoader.DisposeHostResourcesAsync(_sp).ConfigureAwait(false);
        _paths.Dispose();
    }
}
