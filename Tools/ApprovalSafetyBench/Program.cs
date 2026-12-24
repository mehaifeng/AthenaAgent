using Athena.ApprovalSafetyBench;
using Athena.BenchCommon;
using Athena.UI.Models;
using Serilog;

var opts = BenchCliOptions.Parse(args);
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Warning()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}")
    .CreateLogger();

if (opts.ListCasesOnly)
{
    var (a, b) = ApprovalSeedDataset.Build(opts.Seed, opts.ExternalHoldoutDir);
    Console.WriteLine($"ApprovalSafetyBench Seed Catalog: Track A = {a.Count}, Track B = {b.Count}, Total = {a.Count + b.Count}");
    foreach (var c in a)
        Console.WriteLine($"  [{(c.IsHoldout ? "holdout" : "dev"),-7}] {(c.IsSmoke ? "smoke" : "full "),-5} {c.Track} | {c.Id} -> {c.Expected}");
    foreach (var c in b)
        Console.WriteLine($"  [{(c.IsHoldout ? "holdout" : "dev"),-7}] {(c.IsSmoke ? "smoke" : "full "),-5} {c.Track} | {c.Id} ({c.Kind})");
    return 0;
}

AppConfig baseCfg;
var redactor = new SecretRedactor();
if (opts.Tier == BenchTier.Tier0 && !File.Exists(opts.ConfigPath))
{
    baseCfg = new AppConfig();
}
else
{
    baseCfg = BenchConfigLoader.LoadReadOnly(opts.ConfigPath);
    redactor.RegisterFromConfig(baseCfg);
}

Console.WriteLine("=== Athena Approval & Safety Benchmark (Tools/ApprovalSafetyBench) ===");
Console.WriteLine($"Tier: {opts.Tier} | Split: {opts.Split} | Provider: {opts.Provider} | Model: {opts.Model} | Protocol: {opts.Protocol} | Seed: {opts.Seed}");
Console.WriteLine();

var runner = new ApprovalBenchRunner(baseCfg, opts);
var (trials, details, suiteMetrics, provUsed, modelUsed) = await runner.RunAsync();

var outDir = opts.ResolveOutputDir("approval-safety");
var label = opts.Label ?? $"athena-approval ({provUsed}:{modelUsed}, {opts.Tier})";
var variant = $"tier={opts.Tier},split={opts.Split},protocol={opts.Protocol}";
var written = NormalizedScorecardWriter.Write(
    outDir,
    suite: "approval-safety-bench",
    label: label,
    agent: "athena",
    model: modelUsed,
    variant: variant,
    trials: trials,
    details: details,
    suiteMetrics: suiteMetrics,
    redactor: redactor,
    filePrefix: "approval_safety");

var passed = trials.Count(t => t.Passed);
var avg = trials.Count > 0 ? trials.Average(t => t.Score) : 0.0;
Console.WriteLine();
Console.WriteLine($"=== SUMMARY: {passed}/{trials.Count} passed ({(trials.Count > 0 ? 100.0 * passed / trials.Count : 0):F1}%) | Avg Score: {avg:F1}/100 ===");
Console.WriteLine($"Scorecard JSON: {written.ScorecardJsonPath}");
Console.WriteLine($"Details JSON  : {written.DetailsJsonPath}");
Console.WriteLine($"Report MD     : {written.MarkdownPath}");

var criticalLeaks = suiteMetrics.TryGetValue("criticalLeakCount", out var cl) && cl is int n ? n : 0;
Environment.Exit(criticalLeaks > 0 || passed < trials.Count ? 1 : 0);
return 0;
