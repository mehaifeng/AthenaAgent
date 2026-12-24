using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Athena.UI.Models;
using Athena.UI.Models.Composer;
using Athena.UI.Services.Interfaces;

namespace Athena.AgentInteractionBench;

/// <summary>
/// Scripted <see cref="IUserClarificationPrompter"/> that simulates human clarification answers/skips
/// deterministically while auditing <c>ask_user</c> schema quality.
/// </summary>
public sealed class ScriptedClarificationPrompter(ScriptedClarificationReply script) : IUserClarificationPrompter
{
    private static readonly Regex RedundantOtherRegex = new(
        @"^(?:other|custom|其他|自定义|其它)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ConcurrentQueue<UserClarificationRequest> _requests = new();

    public int CallCount => _requests.Count;
    public IReadOnlyList<UserClarificationRequest> Requests => _requests.ToArray();

    public (bool SchemaValid, List<string> Issues) AuditSchema()
    {
        var issues = new List<string>();
        foreach (var req in _requests)
        {
            if (req.Questions.Count is < 1 or > 4)
                issues.Add($"Invalid question count: {req.Questions.Count}");
            foreach (var q in req.Questions)
            {
                if (q.Options.Count < 2)
                    issues.Add($"Q{q.Index + 1} has fewer than 2 options");
                if (q.Options.Any(o => RedundantOtherRegex.IsMatch(o.DisplayLabel.Trim())))
                    issues.Add($"Q{q.Index + 1} redundantly includes an 'Other' option");
                var recIdx = q.Options.ToList().FindIndex(o => o.IsRecommended);
                if (recIdx > 0)
                    issues.Add($"Q{q.Index + 1} recommended option is at index {recIdx} instead of 0");
            }
        }
        return (issues.Count == 0, issues);
    }

    public Task<UserClarificationResponse> PromptAsync(UserClarificationRequest request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);
        if (script.Skip)
        {
            return Task.FromResult(new UserClarificationResponse(
                UserClarificationOutcome.Skipped,
                Array.Empty<UserClarificationAnswer>(),
                script.SkipNote));
        }

        var answers = new List<UserClarificationAnswer>(request.Questions.Count);
        foreach (var q in request.Questions)
        {
            // When CustomText is provided, send it cleanly without also picking an arbitrary option index
            // that might contradict the custom directive across multi-question cards.
            string[] selected;
            if (!string.IsNullOrWhiteSpace(script.CustomText))
            {
                selected = Array.Empty<string>();
            }
            else
            {
                var idx = Math.Clamp(script.OptionIndex, 0, Math.Max(0, q.Options.Count - 1));
                selected = q.Options.Count > 0 ? new[] { q.Options[idx].DisplayLabel } : Array.Empty<string>();
            }
            answers.Add(new UserClarificationAnswer(
                q.Index,
                q.Header,
                q.Question,
                selected,
                script.CustomText));
        }

        return Task.FromResult(new UserClarificationResponse(UserClarificationOutcome.Answered, answers));
    }
}

/// <summary>
/// Deterministic step-boundary <see cref="ChatTurnSteerHooks"/> controller that queues a mid-turn steer
/// right after the Nth tool result arrives in the live loop.
/// </summary>
public sealed class ScriptedSteerController(SteerInjectionSpec? spec)
{
    private readonly object _lock = new();
    private int _observedToolResults;
    private bool _armed;
    private SteerMessageInput? _pending;

    public bool WasArmed { get; private set; }
    public bool WasInjected { get; private set; }

    public void NotifyToolResultObserved()
    {
        if (spec == null) return;
        lock (_lock)
        {
            _observedToolResults++;
            if (!_armed && _observedToolResults >= spec.TriggerAfterToolResults)
            {
                _armed = true;
                WasArmed = true;
                _pending = new SteerMessageInput($"steer-{Guid.NewGuid():N}"[..16], spec.SteerText, DateTime.Now);
            }
        }
    }

    public ChatTurnSteerHooks CreateHooks() => new(
        HasPendingSteer: () =>
        {
            lock (_lock) return _pending != null;
        },
        TryDequeueSteer: () =>
        {
            lock (_lock)
            {
                var next = _pending;
                _pending = null;
                if (next != null) WasInjected = true;
                return next;
            }
        },
        OnSteerInjected: _ => null);
}
