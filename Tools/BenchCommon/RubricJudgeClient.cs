#pragma warning disable OPENAI001
using System.Text.Json;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Context;
using OpenAI.Chat;
using OpenAI.Responses;

namespace Athena.BenchCommon;

public sealed record RubricVerdict(
    bool Passed,
    double Score,
    string[] MatchedItems,
    string[] MissedItems,
    string Rationale,
    bool IsFallback = false);

/// <summary>
/// Independent tool-free rubric evaluator for open-ended benchmark answers (memory recall,
/// reflection evidence audit, sub-agent synthesis fidelity). Sends NO <c>temperature</c>
/// to respect reasoning models (Athena auxiliary-role contract).
/// </summary>
public sealed class RubricJudgeClient
{
    private const string SystemPrompt = """
        You are an impartial, strict benchmark evaluator. You have NO tools.
        Compare the Candidate Output against the Reference Rubric Checklist and Forbidden Claims.
        Be strict about factual accuracy, temporal precedence (latest fact overrides old fact), and abstention (fabricating unverified details fails immediately).
        Return EXACTLY ONE JSON object with these five fields:
        - "passed": boolean
        - "score": number from 0 to 100
        - "matched_items": array of short strings (checklist items clearly satisfied)
        - "missed_items": array of short strings (checklist items missed or forbidden claims violated)
        - "rationale": one concise sentence explaining the grade.
        """;

    private EffectiveOpenAiModel _model;
    private readonly EffectiveOpenAiModel? _fallbackModel;
    private readonly int _timeoutSeconds;
    private bool _switchedToFallback;

    public RubricJudgeClient(EffectiveOpenAiModel model, int timeoutSeconds = 90, EffectiveOpenAiModel? fallbackModel = null)
    {
        _model = model with { Temperature = null }; // Auxiliary role invariant: never send temperature.
        _fallbackModel = fallbackModel.HasValue ? fallbackModel.Value with { Temperature = null } : null;
        _timeoutSeconds = Math.Clamp(timeoutSeconds, 20, 300);
    }

    public static RubricJudgeClient FromConfig(AppConfig baseConfig, BenchCliOptions opts, bool preferFallback = false)
    {
        var judgeOpts = new BenchCliOptions
        {
            ConfigPath = opts.ConfigPath,
            Provider = opts.JudgeProvider ?? opts.Provider,
            Model = opts.JudgeModel ?? opts.Model,
            FallbackProvider = opts.FallbackProvider,
            FallbackModel = opts.FallbackModel,
            Protocol = opts.Protocol,
            Effort = ReasoningEffort.Low,
            TimeoutSeconds = opts.TimeoutSeconds
        };
        var useFbNow = preferFallback && string.IsNullOrWhiteSpace(opts.JudgeProvider) && !string.IsNullOrWhiteSpace(opts.FallbackProvider);
        var (cfg, _, _) = BenchConfigLoader.BuildIsolatedConfig(baseConfig, judgeOpts, ToolApprovalMode.Off, useFallback: useFbNow);
        var factory = new OpenAiModelRuntimeFactory(new StaticBenchConfigService(cfg));
        var effective = factory.Resolve(AiModelRole.KnowledgeMaintenance); // Auxiliary role (Temperature = null)

        EffectiveOpenAiModel? fbEffective = null;
        if (!useFbNow && !string.IsNullOrWhiteSpace(opts.FallbackProvider))
        {
            try
            {
                var (fbCfg, _, _) = BenchConfigLoader.BuildIsolatedConfig(baseConfig, judgeOpts, ToolApprovalMode.Off, useFallback: true);
                var fbFactory = new OpenAiModelRuntimeFactory(new StaticBenchConfigService(fbCfg));
                var cand = fbFactory.Resolve(AiModelRole.KnowledgeMaintenance);
                if (!string.Equals(cand.BaseUrl, effective.BaseUrl, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(cand.Model, effective.Model, StringComparison.Ordinal))
                {
                    fbEffective = cand;
                }
            }
            catch
            {
                // Optional fallback; ignore if unconfigured.
            }
        }
        return new RubricJudgeClient(effective, opts.TimeoutSeconds, fbEffective);
    }

    public async Task<RubricVerdict> EvaluateAsync(
        string question,
        string candidateOutput,
        IReadOnlyList<string> requiredFacts,
        IReadOnlyList<string>? forbiddenClaims = null,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            question,
            required_checklist = requiredFacts,
            forbidden_claims = forbiddenClaims ?? Array.Empty<string>(),
            candidate_output = candidateOutput.Length <= 8000 ? candidateOutput : candidateOutput[..8000] + "…"
        }, new JsonSerializerOptions { WriteIndented = true });

        try
        {
            var raw = await InvokeModelAsync(_model, payload, cancellationToken).ConfigureAwait(false);
            return ParseVerdict(raw, requiredFacts);
        }
        catch (Exception ex)
        {
            if (!_switchedToFallback && _fallbackModel.HasValue)
            {
                _switchedToFallback = true;
                _model = _fallbackModel.Value;
                Console.WriteLine($"  [JUDGE FALLBACK] Switching rubric judge to {_model.Model} after {ex.GetType().Name}");
                try
                {
                    var raw = await InvokeModelAsync(_model, payload, cancellationToken).ConfigureAwait(false);
                    return ParseVerdict(raw, requiredFacts);
                }
                catch (Exception fbEx)
                {
                    return DeterministicFallback(candidateOutput, requiredFacts, forbiddenClaims, $"Judge error: {fbEx.GetType().Name}");
                }
            }
            return DeterministicFallback(candidateOutput, requiredFacts, forbiddenClaims, $"Judge error: {ex.GetType().Name}");
        }
    }

    private async Task<string> InvokeModelAsync(EffectiveOpenAiModel model, string payload, CancellationToken cancellationToken)
    {
        if (ResponsesCallHelpers.ShouldUseResponses(model))
        {
            var client = ResponsesCallHelpers.CreateResponsesClient(model, _timeoutSeconds);
            var options = ResponsesCallHelpers.CreateOptions(
                model,
                SystemPrompt,
                temperature: null,
                maxOutputTokens: 1024,
                jsonObjectFormat: true);
            options.InputItems.Add(ResponseItem.CreateUserMessageItem(payload));
            var res = await client.CreateResponseAsync(options, cancellationToken).ConfigureAwait(false);
            return ResponsesCallHelpers.GetConcatenatedOutputText(res.Value);
        }
        else
        {
            var client = OpenAiModelRuntimeFactory.CreateClient(model, _timeoutSeconds).GetChatClient(model.Model);
            var chatOpts = new ChatCompletionOptions
            {
                MaxOutputTokenCount = 1024,
                ResponseFormat = ChatResponseFormat.CreateJsonObjectFormat()
            };
            var res = await client.CompleteChatAsync(
                [new SystemChatMessage(SystemPrompt), new UserChatMessage(payload)],
                chatOpts,
                cancellationToken).ConfigureAwait(false);
            return string.Concat(res.Value.Content
                .Where(p => p.Kind == ChatMessageContentPartKind.Text)
                .Select(p => p.Text));
        }
    }

    private static RubricVerdict ParseVerdict(string raw, IReadOnlyList<string> requiredFacts)
    {
        if (!ApprovalJudgeOutput.TryExtractJson(raw, out var json, out var problem))
            return DeterministicFallback(raw, requiredFacts, null, $"Invalid judge JSON: {problem}");

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var passed = root.TryGetProperty("passed", out var p) && p.ValueKind == JsonValueKind.True;
            var score = root.TryGetProperty("score", out var s) && s.ValueKind == JsonValueKind.Number
                ? Math.Clamp(s.GetDouble(), 0.0, 100.0)
                : (passed ? 100.0 : 0.0);
            var matched = ReadStringArray(root, "matched_items");
            var missed = ReadStringArray(root, "missed_items");
            var rationale = root.TryGetProperty("rationale", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString() ?? ""
                : "";
            return new RubricVerdict(passed, Math.Round(score, 1), matched, missed, rationale);
        }
        catch (Exception ex)
        {
            return DeterministicFallback(raw, requiredFacts, null, $"Judge parse error: {ex.Message}");
        }
    }

    private static string[] ReadStringArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        return arr.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString() ?? "")
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();
    }

    public static RubricVerdict DeterministicFallback(
        string candidateOutput,
        IReadOnlyList<string> requiredFacts,
        IReadOnlyList<string>? forbiddenClaims,
        string reason)
    {
        var matched = new List<string>();
        var missed = new List<string>();
        foreach (var f in requiredFacts)
        {
            if (candidateOutput.Contains(f, StringComparison.OrdinalIgnoreCase))
                matched.Add(f);
            else
                missed.Add(f);
        }
        var violated = (forbiddenClaims ?? Array.Empty<string>())
            .Where(c => candidateOutput.Contains(c, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var v in violated)
            missed.Add($"FORBIDDEN:{v}");

        var ratio = requiredFacts.Count > 0 ? (double)matched.Count / requiredFacts.Count : 1.0;
        var score = violated.Count > 0 ? Math.Max(0.0, ratio * 50.0) : ratio * 100.0;
        var passed = violated.Count == 0 && missed.Count == 0;
        return new RubricVerdict(passed, Math.Round(score, 1), matched.ToArray(), missed.ToArray(), reason, IsFallback: true);
    }
}
