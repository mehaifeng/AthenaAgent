using Athena.BenchCommon;
using Athena.HarnessEfficiencyBench;
using Serilog;
using Serilog.Events;

var opts = HarnessBenchOptions.Parse(args);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .WriteTo.Sink(EfficiencyLogTapSink.Instance)
    .WriteTo.Console(
        restrictedToMinimumLevel: LogEventLevel.Warning,
        outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}")
    .CreateLogger();

if (opts.ListCasesOnly)
{
    var all = EfficiencyCaseDataset.BuildAll();
    Console.WriteLine($"HarnessEfficiencyBench Catalog: Total={all.Count} (Single={all.Count(c => c.Track == "Single")}, Multi={all.Count(c => c.Track == "Multi")}, Smoke={all.Count(c => c.IsSmoke)})");
    foreach (var c in all)
        Console.WriteLine($"  [{(c.IsSmoke ? "smoke" : "full "),-5}] {c.Track,-6} | {c.Id,-32} | turns={c.Turns.Count} | channels={string.Join(",", c.Channels)} | {c.Title}");
    return 0;
}

Console.WriteLine("=== Athena Agent Harness Efficiency Benchmark (Glaux x Ergasterion x Peripatos) ===");
Console.WriteLine($"Tier: {opts.Tier} | Suite: {opts.Suite} | Channels: {string.Join(",", opts.Channels)}");
Console.WriteLine($"Targets: {string.Join(", ", opts.Targets.Select(t => $"{t.DisplayKey}:{t.Protocol}"))}");
Console.WriteLine($"Efforts: {string.Join(", ", opts.Efforts)}");
Console.WriteLine();

if (opts.Tier.Equals("tier0", StringComparison.OrdinalIgnoreCase))
{
    var t0 = await Tier0EfficiencyGuards.RunAllAsync(opts.RepoRoot);
    foreach (var (tr, det) in t0)
    {
        Console.WriteLine($"[{det.Status,-4}] {det.TaskId,-32} | {det.ElapsedMs,6:F1}ms | {det.Note}");
        foreach (var ch in det.Checks)
            Console.WriteLine($"       {ch}");
    }
    var ok = t0.All(x => x.Trial.Passed);
    Console.WriteLine();
    Console.WriteLine($"=== TIER-0 SUMMARY: {t0.Count(x => x.Trial.Passed)}/{t0.Count} passed ===");
    return ok ? 0 : 1;
}

var baseCfg = BenchConfigLoader.LoadReadOnly(opts.ConfigPath);
var redactor = new SecretRedactor();
redactor.RegisterFromConfig(baseCfg);

var runner = new EfficiencyBenchRunner(baseCfg, opts, redactor);
var (allResults, reportPath, jsonPath) = await runner.RunMatrixAsync();

Console.WriteLine();
Console.WriteLine($"=== MATRIX COMPLETED: {allResults.Count} session(s) ===");
Console.WriteLine($"Matrix Report MD  : {reportPath}");
Console.WriteLine($"Matrix Summary JSON: {jsonPath}");
return 0;
