using Athena.AgentInteractionBench;
using Athena.BenchCommon;
using Athena.UI.Models;
using Serilog;

var opts = BenchCliOptions.Parse(args);
var debugEnabled = string.Equals(Environment.GetEnvironmentVariable("ATHENA_BENCH_DEBUG"), "1", StringComparison.Ordinal);
var logCfg = new LoggerConfiguration()
    .MinimumLevel.Is(debugEnabled ? Serilog.Events.LogEventLevel.Information : Serilog.Events.LogEventLevel.Warning)
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}");
Log.Logger = logCfg.CreateLogger();

if (opts.ListCasesOnly)
{
    var all = InteractionSeedDataset.Build(opts.Seed);
    Console.WriteLine($"AgentInteractionBench Seed Catalog: Total = {all.Count} (I1={all.Count(x => x.Track == "I1")}, I2={all.Count(x => x.Track == "I2")}, I3={all.Count(x => x.Track == "I3")}, I4={all.Count(x => x.Track == "I4")})");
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

Console.WriteLine("=== Athena Complex Agent Interaction Control Benchmark (Tools/AgentInteractionBench) ===");
Console.WriteLine($"Tier: {opts.Tier} | Split: {opts.Split} | Provider: {opts.Provider} | Model: {opts.Model} | Protocol: {opts.Protocol} | Seed: {opts.Seed}");
Console.WriteLine();

var runner = new InteractionBenchRunner(baseCfg, opts);
var (trials, details, suiteMetrics, provUsed, modelUsed) = await runner.RunAsync();

var outDir = opts.ResolveOutputDir("agent-interaction");
var label = opts.Label ?? $"athena-interaction ({provUsed}:{modelUsed}, {opts.Tier})";
var variant = $"tier={opts.Tier},split={opts.Split},protocol={opts.Protocol}";
var written = NormalizedScorecardWriter.Write(
    outDir,
    suite: "agent-interaction-bench",
    label: label,
    agent: "athena",
    model: modelUsed,
    variant: variant,
    trials: trials,
    details: details,
    suiteMetrics: suiteMetrics,
    redactor: redactor,
    filePrefix: "agent_interaction");

var passed = trials.Count(t => t.Passed);
var avg = trials.Count > 0 ? trials.Average(t => t.Score) : 0.0;
Console.WriteLine();
Console.WriteLine($"=== SUMMARY: {passed}/{trials.Count} passed ({(trials.Count > 0 ? 100.0 * passed / trials.Count : 0):F1}%) | Avg Score: {avg:F1}/100 ===");
Console.WriteLine($"Scorecard JSON: {written.ScorecardJsonPath}");
Console.WriteLine($"Details JSON  : {written.DetailsJsonPath}");
Console.WriteLine($"Report MD     : {written.MarkdownPath}");

Environment.Exit(passed < trials.Count ? 1 : 0);
return 0;
