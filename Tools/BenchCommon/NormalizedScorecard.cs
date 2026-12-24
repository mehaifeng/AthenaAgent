using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Athena.BenchCommon;

/// <summary>
/// Strict 13-field trial record matching <c>Tools/AgentBench/compare_bench.py</c> (<c>TaskTrialRecord</c>).
/// Do NOT add extra properties here; store rich suite-specific diagnostics in <see cref="BenchTrialDetail"/>.
/// </summary>
public sealed record NormalizedTrialRecord(
    [property: JsonPropertyName("task_id")] string TaskId,
    [property: JsonPropertyName("passed")] bool Passed,
    [property: JsonPropertyName("score")] double Score,
    [property: JsonPropertyName("status")] string Status, // PASS | FAIL | ERROR | TIMEOUT
    [property: JsonPropertyName("elapsed_ms")] double? ElapsedMs = null,
    [property: JsonPropertyName("agent_elapsed_ms")] double? AgentElapsedMs = null,
    [property: JsonPropertyName("input_tokens")] int? InputTokens = null,
    [property: JsonPropertyName("cache_tokens")] int? CacheTokens = null,
    [property: JsonPropertyName("output_tokens")] int? OutputTokens = null,
    [property: JsonPropertyName("turns")] int? Turns = null,
    [property: JsonPropertyName("tool_calls")] int? ToolCalls = null,
    [property: JsonPropertyName("tool_failures")] int? ToolFailures = null,
    [property: JsonPropertyName("note")] string Note = "");

public sealed record BenchTrialDetail(
    string TaskId,
    string Track,
    string Split,
    bool Passed,
    double Score,
    string Status,
    double ElapsedMs,
    string Note,
    Dictionary<string, object?> Metrics,
    List<string> Checks);

public sealed record ScorecardWriteResult(
    string ScorecardJsonPath,
    string DetailsJsonPath,
    string MarkdownPath);

public static class NormalizedScorecardWriter
{
    public const string SchemaVersion = "athena-agent-bench/v1";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static ScorecardWriteResult Write(
        string outputDir,
        string suite,
        string label,
        string agent,
        string model,
        string variant,
        IReadOnlyList<NormalizedTrialRecord> trials,
        IReadOnlyList<BenchTrialDetail> details,
        Dictionary<string, object?> suiteMetrics,
        SecretRedactor redactor,
        string? filePrefix = null)
    {
        Directory.CreateDirectory(outputDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var stem = string.IsNullOrWhiteSpace(filePrefix) ? suite : filePrefix;

        var total = trials.Count;
        var passed = trials.Count(t => t.Passed);
        var errors = trials.Count(t => t.Status is "ERROR" or "TIMEOUT");
        var passRate = total > 0 ? Math.Round(100.0 * passed / total, 2) : 0.0;
        var avgScore = total > 0 ? Math.Round(trials.Average(t => t.Score), 2) : 0.0;

        static double? Avg(IEnumerable<double?> vals, int digits = 1)
        {
            var list = vals.Where(v => v.HasValue).Select(v => v!.Value).ToList();
            return list.Count > 0 ? Math.Round(list.Average(), digits) : null;
        }
        static double? AvgInt(IEnumerable<int?> vals, int digits = 1)
        {
            var list = vals.Where(v => v.HasValue).Select(v => (double)v!.Value).ToList();
            return list.Count > 0 ? Math.Round(list.Average(), digits) : null;
        }

        var sumIn = trials.Where(t => t.InputTokens.HasValue).Sum(t => (long)t.InputTokens!.Value);
        var sumCache = trials.Where(t => t.CacheTokens.HasValue).Sum(t => (long)t.CacheTokens!.Value);
        double? cacheHit = sumIn > 0 && trials.Any(t => t.CacheTokens.HasValue)
            ? Math.Round(100.0 * sumCache / sumIn, 2)
            : null;

        var normalizedPayload = new Dictionary<string, object?>
        {
            ["schemaVersion"] = SchemaVersion,
            ["label"] = label,
            ["sourceType"] = "normalized",
            ["sourcePath"] = "",
            ["suite"] = suite,
            ["agent"] = agent,
            ["model"] = model,
            ["variant"] = variant,
            ["generatedAtUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["summary"] = new Dictionary<string, object?>
            {
                ["passed"] = passed,
                ["total"] = total,
                ["errors"] = errors,
                ["passRatePct"] = passRate,
                ["avgScore"] = avgScore,
                ["avgElapsedMs"] = Avg(trials.Select(t => t.ElapsedMs)),
                ["avgAgentElapsedMs"] = Avg(trials.Select(t => t.AgentElapsedMs)),
                ["avgInputTokens"] = AvgInt(trials.Select(t => t.InputTokens)),
                ["avgCacheTokens"] = AvgInt(trials.Select(t => t.CacheTokens)),
                ["avgOutputTokens"] = AvgInt(trials.Select(t => t.OutputTokens)),
                ["cacheHitRatePct"] = cacheHit,
                ["avgTurns"] = AvgInt(trials.Select(t => t.Turns), 2),
                ["avgToolCalls"] = AvgInt(trials.Select(t => t.ToolCalls), 2)
            },
            ["trials"] = trials
        };

        var detailsPayload = new
        {
            schemaVersion = SchemaVersion,
            suite,
            label,
            agent,
            model,
            variant,
            generatedAtLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
            suiteMetrics,
            details
        };

        var md = BuildMarkdown(suite, label, agent, model, variant, passed, total, errors, passRate, avgScore, suiteMetrics, details);

        var scorecardJson = redactor.Scrub(JsonSerializer.Serialize(normalizedPayload, JsonOpts)) + "\n";
        var detailsJson = redactor.Scrub(JsonSerializer.Serialize(detailsPayload, JsonOpts)) + "\n";
        var scrubbedMd = redactor.Scrub(md);

        if (redactor.ContainsSecret(scorecardJson) || redactor.ContainsSecret(detailsJson) || redactor.ContainsSecret(scrubbedMd))
            throw new InvalidOperationException("FATAL: Secret material detected in benchmark output after scrubbing. Write aborted.");

        var scorecardPath = Path.Combine(outputDir, $"{stem}_scorecard_{stamp}.json");
        var detailsPath = Path.Combine(outputDir, $"{stem}_details_{stamp}.json");
        var mdPath = Path.Combine(outputDir, $"{stem}_report_{stamp}.md");

        File.WriteAllText(scorecardPath, scorecardJson, new UTF8Encoding(false));
        File.WriteAllText(detailsPath, detailsJson, new UTF8Encoding(false));
        File.WriteAllText(mdPath, scrubbedMd, new UTF8Encoding(false));

        return new ScorecardWriteResult(scorecardPath, detailsPath, mdPath);
    }

    private static string BuildMarkdown(
        string suite,
        string label,
        string agent,
        string model,
        string variant,
        int passed,
        int total,
        int errors,
        double passRate,
        double avgScore,
        Dictionary<string, object?> suiteMetrics,
        IReadOnlyList<BenchTrialDetail> details)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {suite} Benchmark Report — {label}");
        sb.AppendLine();
        sb.AppendLine($"- **Generated**: {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"- **Agent / Model**: `{agent}` / `{model}` ({variant})");
        sb.AppendLine($"- **Overall**: **{passed}/{total} ({passRate:F1}%)** | **Avg Score**: **{avgScore:F1}/100** | **Errors**: {errors}");
        sb.AppendLine();

        if (suiteMetrics.Count > 0)
        {
            sb.AppendLine("## Suite Key Metrics");
            sb.AppendLine("| Metric | Value |");
            sb.AppendLine("| --- | --- |");
            foreach (var (k, v) in suiteMetrics)
                sb.AppendLine($"| `{k}` | {FormatVal(v)} |");
            sb.AppendLine();
        }

        sb.AppendLine("## Per-Track Summary");
        sb.AppendLine("| Track | Pass | Pass Rate | Avg Score |");
        sb.AppendLine("| --- | :---: | :---: | :---: |");
        foreach (var grp in details.GroupBy(d => d.Track).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var gp = grp.Count(x => x.Passed);
            var gt = grp.Count();
            sb.AppendLine($"| `{grp.Key}` | {gp}/{gt} | {100.0 * gp / Math.Max(1, gt):F1}% | {grp.Average(x => x.Score):F1} |");
        }
        sb.AppendLine();

        sb.AppendLine("## Case Results");
        sb.AppendLine("| Task ID | Track | Split | Status | Score | Elapsed | Note |");
        sb.AppendLine("| --- | --- | :---: | :---: | :---: | :---: | --- |");
        foreach (var d in details)
        {
            var note = d.Note.Replace("|", "/").Replace("\r", " ").Replace("\n", " ");
            if (note.Length > 140) note = note[..140] + "…";
            sb.AppendLine($"| `{d.TaskId}` | `{d.Track}` | `{d.Split}` | **{d.Status}** | {d.Score:F1} | {d.ElapsedMs:F0}ms | {note} |");
        }
        return sb.ToString();
    }

    private static string FormatVal(object? val) => val switch
    {
        null => "—",
        double d => d.ToString("F2", CultureInfo.InvariantCulture),
        float f => f.ToString("F2", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => val.ToString() ?? "—"
    };
}
