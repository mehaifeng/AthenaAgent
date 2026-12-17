using ContextCompactionEval;
using ContextCompactionEval.Strategy;
using ContextCompactionEval.Ui;
using Serilog;
using System.Text;
using System.Text.Json;

var opts = EvalCliOptions.Parse(args);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Warning()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}")
    .CreateLogger();

if (!File.Exists(opts.ConfigPath))
{
    Console.Error.WriteLine($"Debug config not found: {opts.ConfigPath}");
    return 2;
}

Directory.CreateDirectory(opts.OutputDir);
Directory.CreateDirectory(opts.ScreenshotsDir);

var debugAppDataDir = Path.GetDirectoryName(opts.ConfigPath)!;
var debugConfig = EvalConfigLoader.LoadReadOnly(opts.ConfigPath);
var redactor = new SecretRedactor();
redactor.RegisterFromConfig(debugConfig);

Console.WriteLine("=== Athena Context Compaction Evaluation Harness ===");
Console.WriteLine($"Track:       {opts.Track}");
Console.WriteLine($"Config:      {opts.ConfigPath} (read-only in-memory)");
Console.WriteLine($"OutputDir:   {opts.OutputDir}");
Console.WriteLine($"Screenshots: {opts.ScreenshotsDir}");
Console.WriteLine();

var allResults = new List<ScenarioResult>();
var allFindings = new List<EvalFinding>();
string? s2Summary = null;
long s2SummaryTokens = 0;

if (opts.Track is "all" or "strategy")
{
    Console.WriteLine("--- Track 1: Strategy Correctness & Live-Model Feasibility (S0–S6) ---");
    var transcriptsDir = Path.Combine(opts.OutputDir, "strategy_transcripts");
    var stratRunner = new StrategyEvalRunner(debugConfig, debugAppDataDir, transcriptsDir, redactor, opts.ScenarioFilter);
    await stratRunner.RunAllAsync();
    allResults.AddRange(stratRunner.Results);
    allFindings.AddRange(stratRunner.Findings);
    s2Summary = stratRunner.CapturedS2Summary;
    s2SummaryTokens = stratRunner.CapturedS2SummaryTokens;

    foreach (var r in stratRunner.Results)
        Console.WriteLine($"[{r.Status,-4}] {r.Id,-4} | {r.ElapsedMs,7}ms | {r.Title} -> {r.Summary}");
    Console.WriteLine();
}

// Reuse S2 summary if running --track ui independently and transcript already exists
if (string.IsNullOrWhiteSpace(s2Summary))
{
    var s2File = Path.Combine(opts.OutputDir, "strategy_transcripts", "S2_summary.txt");
    if (File.Exists(s2File))
    {
        var raw = File.ReadAllText(s2File, Encoding.UTF8);
        var marker = "=== Final Summary ===";
        var pos = raw.IndexOf(marker, StringComparison.Ordinal);
        if (pos >= 0)
            s2Summary = raw[(pos + marker.Length)..].Trim();
    }
}

var savedScreenshots = new List<string>();
if (opts.Track is "all" or "ui")
{
    Console.WriteLine("--- Track 2: Visual Experience & Cross-Feature Behavioral Consistency (U1–U4) ---");
    var uiRunner = new UiConsistencyEvalRunner(debugConfig, debugAppDataDir, opts.ScreenshotsDir, s2Summary, s2SummaryTokens);
    uiRunner.RunAll();
    allResults.AddRange(uiRunner.Results);
    allFindings.AddRange(uiRunner.Findings);
    savedScreenshots.AddRange(uiRunner.SavedScreenshots);

    foreach (var r in uiRunner.Results)
        Console.WriteLine($"[{r.Status,-4}] {r.Id,-4} | {r.ElapsedMs,7}ms | {r.Title} -> {r.Summary}");
    Console.WriteLine($"Captured {savedScreenshots.Count} PNG screenshots.");
    Console.WriteLine();
}

// Merge with any existing scorecard when running tracks separately so strategy + ui combine cleanly!
var jsonOpts = new JsonSerializerOptions
{
    WriteIndented = true,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};

var scorecardPath = Path.Combine(opts.OutputDir, $"scorecard_{opts.Track}.json");
var findingsPath = Path.Combine(opts.OutputDir, $"findings_{opts.Track}.json");

var scorecardPayload = new
{
    generatedAtLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
    track = opts.Track,
    scenarios = allResults,
    screenshots = savedScreenshots.Select(Path.GetFileName).ToArray()
};

var scorecardJson = redactor.Scrub(JsonSerializer.Serialize(scorecardPayload, jsonOpts));
var findingsJson = redactor.Scrub(JsonSerializer.Serialize(allFindings, jsonOpts));

if (redactor.ContainsSecret(scorecardJson) || redactor.ContainsSecret(findingsJson))
{
    Console.Error.WriteLine("[FATAL] Secret detected in serialized output! Aborting write.");
    return 9;
}

File.WriteAllText(scorecardPath, scorecardJson, Encoding.UTF8);
File.WriteAllText(findingsPath, findingsJson, Encoding.UTF8);

Console.WriteLine($"Saved scorecard: {scorecardPath}");
Console.WriteLine($"Saved findings:  {findingsPath} ({allFindings.Count} findings)");

var hardFails = allResults.Count(r => r.Status == "FAIL");
// Headless Avalonia never shuts down on its own; exit explicitly like Athena.UI.HeadlessTests.
Environment.Exit(hardFails > 0 ? 1 : 0);
return 0;

internal sealed record EvalCliOptions(
    string Track,
    string ConfigPath,
    string OutputDir,
    string ScreenshotsDir,
    HashSet<string>? ScenarioFilter)
{
    public static EvalCliOptions Parse(string[] args)
    {
        var track = "all";
        var configPath = Path.GetFullPath("bin/Debug/net10.0/AthenaData/config.json");
        var outDir = Path.GetFullPath("Tools/ContextCompactionEval/Results/2026-12-16");
        var screenshotsDir = Path.GetFullPath("Docs/images/context-compaction-eval");
        HashSet<string>? filter = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--track" when i + 1 < args.Length:
                    track = args[++i].Trim().ToLowerInvariant();
                    break;
                case "--config" when i + 1 < args.Length:
                    configPath = Path.GetFullPath(args[++i]);
                    break;
                case "--out" when i + 1 < args.Length:
                    outDir = Path.GetFullPath(args[++i]);
                    break;
                case "--screenshots" when i + 1 < args.Length:
                    screenshotsDir = Path.GetFullPath(args[++i]);
                    break;
                case "--scenarios" when i + 1 < args.Length:
                    filter = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    break;
            }
        }
        return new EvalCliOptions(track, configPath, outDir, screenshotsDir, filter);
    }
}
