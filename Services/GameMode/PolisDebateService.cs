using System;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.GameMode;

public interface IPolisDebateService
{
    Task<PolisTalkReply> SpeakAsAthenaAsync(PolisDebateState state, PolisWorldFacts world, string language, Action<string>? onVisible = null, CancellationToken cancellationToken = default);
    Task<PolisDebateVerdict> JudgeAsync(PolisDebateState state, PolisWorldFacts world, int avgMorale, string language, string tieReason, CancellationToken cancellationToken = default);
}

/// <summary>广场公民大会辩论执行服务：雅典娜使用 Narrative 强模型，陪审团使用 Fast 高并发模型。</summary>
public sealed class PolisDebateService : IPolisDebateService
{
    private readonly IPolisAiEngine _ai;

    public PolisDebateService(IPolisAiEngine ai)
    {
        _ai = ai ?? throw new ArgumentNullException(nameof(ai));
    }

    public Task<PolisTalkReply> SpeakAsAthenaAsync(
        PolisDebateState state,
        PolisWorldFacts world,
        string language,
        Action<string>? onVisible = null,
        CancellationToken cancellationToken = default)
    {
        var prompt = PolisDebate.BuildAthenaPrompt(state, world, language);
        return _ai.CompleteAsync(PolisAiTier.Narrative, prompt, onVisible, cancellationToken);
    }

    public async Task<PolisDebateVerdict> JudgeAsync(
        PolisDebateState state,
        PolisWorldFacts world,
        int avgMorale,
        string language,
        string tieReason,
        CancellationToken cancellationToken = default)
    {
        var prompt = PolisDebate.BuildJuryPrompt(state, world, avgMorale, language);
        var reply = await _ai.CompleteAsync(PolisAiTier.Fast, prompt, onVisible: null, cancellationToken).ConfigureAwait(false);
        return reply.Status == PolisTalkStatus.Ok
            ? PolisDebate.InterpretVerdict(reply.Text, tieReason)
            : new PolisDebateVerdict(5, 5, "tie", tieReason, IsTieFallback: true);
    }
}
