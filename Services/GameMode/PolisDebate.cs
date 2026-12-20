using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Athena.UI.Services.GameMode;

public enum PolisDebatePhase
{
    WaitingForYou,
    WaitingForAthena,
    WaitingForJury,
    Finished
}

public sealed record PolisDebateRound(string You, string Athena);

public sealed record PolisDebateVerdict(int VotesForYou, int VotesForAthena, string Winner, string Reason, bool IsTieFallback);

/// <summary>广场公民大会辩论状态机（支持自由辩题与城邦法令表决辩论；支持教学单轮辩论与正式三轮辩论）。</summary>
public sealed record PolisDebateState(
    string Id,
    string Motion,
    string? DecreeId,
    int TotalRounds,
    PolisDebatePhase Phase,
    IReadOnlyList<PolisDebateRound> Rounds,
    string? PendingYou,
    PolisDebateVerdict? Verdict);

public static class PolisDebate
{
    public const int DefaultTotalRounds = 3;
    public const int JuryVotes = 10;

    public static PolisDebateState Start(string id, string motion, string? decreeId = null, int totalRounds = DefaultTotalRounds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(motion);
        return new PolisDebateState(id, motion.Trim(), decreeId, Math.Clamp(totalRounds, 1, 3), PolisDebatePhase.WaitingForYou, Array.Empty<PolisDebateRound>(), null, null);
    }

    public static PolisDebateState SubmitYou(PolisDebateState state, string argument)
    {
        if (state.Phase != PolisDebatePhase.WaitingForYou) throw new InvalidOperationException("Not waiting for player argument.");
        return state with { Phase = PolisDebatePhase.WaitingForAthena, PendingYou = argument.Trim() };
    }

    public static PolisDebateState SubmitAthena(PolisDebateState state, string reply)
    {
        if (state.Phase != PolisDebatePhase.WaitingForAthena || state.PendingYou == null)
            throw new InvalidOperationException("Not waiting for Athena reply.");
        var rounds = state.Rounds.Append(new PolisDebateRound(state.PendingYou, reply.Trim())).ToList();
        var nextPhase = rounds.Count >= state.TotalRounds ? PolisDebatePhase.WaitingForJury : PolisDebatePhase.WaitingForYou;
        return state with { Phase = nextPhase, Rounds = rounds, PendingYou = null };
    }

    public static PolisDebateState SubmitVerdict(PolisDebateState state, PolisDebateVerdict verdict)
    {
        if (state.Phase != PolisDebatePhase.WaitingForJury) throw new InvalidOperationException("Not waiting for jury.");
        return state with { Phase = PolisDebatePhase.Finished, Verdict = verdict };
    }

    public static PolisTalkPrompt BuildAthenaPrompt(PolisDebateState state, PolisWorldFacts world, string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var decreeNote = state.DecreeId != null && PolisDecrees.Find(state.DecreeId) is { } d
            ? (zh ? $"本场辩论将直接决定城邦法令《{d.ZhTitle}》是否通过。" : $"This debate decides whether the decree \"{d.EnTitle}\" passes.")
            : string.Empty;
        var system = string.Join("\n\n", PolisTalk.WorldText(world, language), zh
            ? $"你在广场讲台上与执政官公开辩论，辩题是「{state.Motion}」。{decreeNote}"
              + "执政官持正方立场，你作为守护女神雅典娜持反方立场：先切中要害回应对方刚说的话，再结合城邦当下真实粮银、民心与长远利弊立论。语气睿智锋利而有风度，120字以内，用对方的语言，不用Markdown。"
            : $"You are Athena debating the Archon publicly on \"{state.Motion}\". {decreeNote} Argue against the motion: rebut their point directly, then cite real city conditions. Sharp yet gracious, <= 120 words, plain prose.");

        var msgs = new List<(string Role, string Text)>();
        foreach (var r in state.Rounds)
        {
            msgs.Add(("user", r.You));
            msgs.Add(("assistant", r.Athena));
        }
        msgs.Add(("user", state.PendingYou ?? string.Empty));
        return new PolisTalkPrompt(system, msgs, MaxReplyChars: 420);
    }

    public static PolisTalkPrompt BuildJuryPrompt(PolisDebateState state, PolisWorldFacts world, int avgCitizenMorale, string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var sb = new StringBuilder();
        sb.AppendLine(zh ? $"议题：{state.Motion}" : $"Motion: {state.Motion}");
        for (var i = 0; i < state.Rounds.Count; i++)
        {
            sb.AppendLine(zh ? $"第 {i + 1} 轮 执政官：{state.Rounds[i].You}" : $"Round {i + 1} Archon: {state.Rounds[i].You}");
            sb.AppendLine(zh ? $"第 {i + 1} 轮 雅典娜：{state.Rounds[i].Athena}" : $"Round {i + 1} Athena: {state.Rounds[i].Athena}");
        }

        var system = string.Join("\n\n", PolisTalk.WorldText(world, language), zh
            ? $"你是公民大会的 10 位市民陪审员（城中当前平均好感/民心约 {avgCitizenMorale}）。请根据双方论证说服力与是否切合城邦现实，评定 10 票中投给执政官的票数 votes_for_you（0–10整数），并写一句 40 字以内裁决理由。只输出恰好一个 JSON 对象：{{\"votes_for_you\":6,\"reason\":\"...\"}}。"
            : $"You represent the 10 citizen jurors of the Agora Assembly (city morale {avgCitizenMorale}/100). Judge both sides' persuasion and grounding in city reality. Output ONLY one JSON object: {{\"votes_for_you\":6,\"reason\":\"...\"}}.");

        return new PolisTalkPrompt(system, new[] { ("user", sb.ToString()) }, MaxReplyChars: 600, Raw: true);
    }

    public static PolisDebateVerdict InterpretVerdict(string? raw, string tieReason)
    {
        if (string.IsNullOrWhiteSpace(raw) || !ApprovalJudgeOutput.TryExtractJson(raw, out var json, out _))
            return new PolisDebateVerdict(5, 5, "tie", tieReason, IsTieFallback: true);
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("votes_for_you", out var vEl) || vEl.ValueKind != JsonValueKind.Number
                || !vEl.TryGetInt32(out var votes) || votes < 0 || votes > JuryVotes)
                return new PolisDebateVerdict(5, 5, "tie", tieReason, IsTieFallback: true);

            var reason = root.TryGetProperty("reason", out var rEl) && rEl.ValueKind == JsonValueKind.String
                ? PolisTalk.Sanitize(rEl.GetString(), 120) ?? tieReason
                : tieReason;
            var winner = votes > JuryVotes / 2 ? "you" : votes < JuryVotes / 2 ? "athena" : "tie";
            return new PolisDebateVerdict(votes, JuryVotes - votes, winner, reason, IsTieFallback: false);
        }
        catch
        {
            return new PolisDebateVerdict(5, 5, "tie", tieReason, IsTieFallback: true);
        }
    }
}
