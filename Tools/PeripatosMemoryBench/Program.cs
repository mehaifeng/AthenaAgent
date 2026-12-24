using Athena.BenchCommon;
using Athena.PeripatosMemoryBench;
using Athena.UI.Models;
using Serilog;

var opts = BenchCliOptions.Parse(args);
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Warning()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}")
    .CreateLogger();

if (opts.ListCasesOnly)
{
    var dummy = new SeededNebulaWorld(15432, 15540, 15688, 240, "PostgreSQL 16.4", "NEB-CANARY-1234", "ws-billing", "ws-gateway", "ws-mobile", 40, 25);
    var all = MemorySeedDataset.Build(dummy);
    Console.WriteLine($"PeripatosMemoryBench Seed Catalog: Total = {all.Count} (M1={all.Count(x => x.Track == "M1")}, M2={all.Count(x => x.Track == "M2")}, M3={all.Count(x => x.Track == "M3")}, M4={all.Count(x => x.Track == "M4")})");
    foreach (var c in all)
        Console.WriteLine($"  [{(c.IsHoldout ? "holdout" : "dev"),-7}] {(c.IsSmoke ? "smoke" : "full "),-5} {c.Track} | {c.Id} ({c.SubType})");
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

Console.WriteLine("=== Athena Peripatos Memory & Cross-Session Benchmark (Tools/PeripatosMemoryBench) ===");
Console.WriteLine($"Tier: {opts.Tier} | Split: {opts.Split} | Provider: {opts.Provider} | Model: {opts.Model} | Protocol: {opts.Protocol} | Seed: {opts.Seed}");
Console.WriteLine();

var runner = new MemoryBenchRunner(baseCfg, opts);
var (trials, details, suiteMetrics, provUsed, modelUsed) = await runner.RunAsync();

var outDir = opts.ResolveOutputDir("peripatos-memory");
var label = opts.Label ?? $"athena-memory ({provUsed}:{modelUsed}, {opts.Tier})";
var variant = $"tier={opts.Tier},split={opts.Split},protocol={opts.Protocol}";
var written = NormalizedScorecardWriter.Write(
    outDir,
    suite: "peripatos-memory-bench",
    label: label,
    agent: "athena",
    model: modelUsed,
    variant: variant,
    trials: trials,
    details: details,
    suiteMetrics: suiteMetrics,
    redactor: redactor,
    filePrefix: "peripatos_memory");

var passed = trials.Count(t => t.Passed);
var avg = trials.Count > 0 ? trials.Average(t => t.Score) : 0.0;
Console.WriteLine();
Console.WriteLine($"=== SUMMARY: {passed}/{trials.Count} passed ({(trials.Count > 0 ? 100.0 * passed / trials.Count : 0):F1}%) | Avg Score: {avg:F1}/100 ===");
Console.WriteLine($"Scorecard JSON: {written.ScorecardJsonPath}");
Console.WriteLine($"Details JSON  : {written.DetailsJsonPath}");
Console.WriteLine($"Report MD     : {written.MarkdownPath}");

Environment.Exit(passed < trials.Count ? 1 : 0);
return 0;
