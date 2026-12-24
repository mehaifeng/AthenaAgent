using System.Globalization;
using Athena.UI.Models;

namespace Athena.BenchCommon;

public enum BenchTier
{
    Tier0,
    Smoke,
    Full
}

public enum BenchSplit
{
    Dev,
    Holdout,
    All
}

/// <summary>Unified CLI options shared across ApprovalSafetyBench, PeripatosMemoryBench, and AgentInteractionBench.</summary>
public sealed class BenchCliOptions
{
    public string ConfigPath { get; set; } = Path.GetFullPath("bin/Debug/net10.0/AthenaData/config.json");
    public string Provider { get; set; } = "Minimax";
    public string Model { get; set; } = "DeepSeek-Flash";
    public string? FallbackProvider { get; set; } = "DeepSeek";
    public string? FallbackModel { get; set; } = "deepseek-flash";
    public string? JudgeProvider { get; set; }
    public string? JudgeModel { get; set; }
    public ProviderProtocol Protocol { get; set; } = ProviderProtocol.Responses;
    public ReasoningEffort? Effort { get; set; }
    public BenchTier Tier { get; set; } = BenchTier.Smoke;
    public BenchSplit Split { get; set; } = BenchSplit.All;
    public string? ExternalHoldoutDir { get; set; }
    public HashSet<string>? Filter { get; set; }
    public int Seed { get; set; } = 20261222;
    public string? OutputDir { get; set; }
    public string? Label { get; set; }
    public int TimeoutSeconds { get; set; } = 120;
    public bool ListCasesOnly { get; set; }

    public string ResolveOutputDir(string suiteSlug)
    {
        if (!string.IsNullOrWhiteSpace(OutputDir))
            return Path.GetFullPath(OutputDir);
        var baseTmp = GetSafeTempRoot();
        return Path.Combine(baseTmp, "athena-bench-results", suiteSlug);
    }

    public static string GetSafeTempRoot()
    {
        var envTmp = Environment.GetEnvironmentVariable("TMPDIR");
        if (!string.IsNullOrWhiteSpace(envTmp) && Directory.Exists(envTmp))
            return envTmp;
        if (OperatingSystem.IsLinux() && Directory.Exists("/var/tmp"))
            return "/var/tmp";
        return Path.GetTempPath();
    }

    /// <summary>
    /// Disk-backed scratch root for isolated benchmark <c>AthenaData</c> + <c>Workspace</c> directories.
    /// Avoids both Linux tmpfs <c>/tmp</c> and <c>/var</c> (which Athena's <c>FileSystemService</c>
    /// blocks as a protected system directory for write/modify tools).
    /// </summary>
    public static string GetSafeWorkspaceRoot()
    {
        var overrideDir = Environment.GetEnvironmentVariable("ATHENA_BENCH_WORK_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            Directory.CreateDirectory(overrideDir);
            return Path.GetFullPath(overrideDir);
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
        {
            var cacheDir = Path.Combine(home, ".cache", "athena-bench-work");
            Directory.CreateDirectory(cacheDir);
            return cacheDir;
        }
        return GetSafeTempRoot();
    }

    public bool MatchesCase(string id, string track, bool isHoldout, bool isSmoke)
    {
        if (Split == BenchSplit.Dev && isHoldout) return false;
        if (Split == BenchSplit.Holdout && !isHoldout) return false;
        if (Tier == BenchTier.Smoke && !isSmoke && (Filter == null || Filter.Count == 0)) return false;
        if (Filter is { Count: > 0 })
        {
            return Filter.Any(f =>
                id.Contains(f, StringComparison.OrdinalIgnoreCase)
                || track.Equals(f, StringComparison.OrdinalIgnoreCase)
                || track.StartsWith(f, StringComparison.OrdinalIgnoreCase));
        }
        return true;
    }

    public static BenchCliOptions Parse(string[] args)
    {
        var opts = new BenchCliOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
            switch (a)
            {
                case "--config":
                    opts.ConfigPath = Path.GetFullPath(Next());
                    break;
                case "--provider":
                    opts.Provider = Next();
                    break;
                case "--model":
                    opts.Model = Next();
                    break;
                case "--fallback-provider":
                    opts.FallbackProvider = Next();
                    break;
                case "--fallback-model":
                    opts.FallbackModel = Next();
                    break;
                case "--judge-provider":
                    opts.JudgeProvider = Next();
                    break;
                case "--judge-model":
                    opts.JudgeModel = Next();
                    break;
                case "--protocol":
                    opts.Protocol = Enum.Parse<ProviderProtocol>(Next(), ignoreCase: true);
                    break;
                case "--effort":
                    opts.Effort = Enum.Parse<ReasoningEffort>(Next(), ignoreCase: true);
                    break;
                case "--tier":
                    opts.Tier = Next().Trim().ToLowerInvariant() switch
                    {
                        "tier0" or "offline" or "0" => BenchTier.Tier0,
                        "smoke" => BenchTier.Smoke,
                        "full" or "all" => BenchTier.Full,
                        var other => throw new ArgumentException($"Unknown --tier '{other}'. Expected tier0|smoke|full.")
                    };
                    break;
                case "--split":
                    opts.Split = Next().Trim().ToLowerInvariant() switch
                    {
                        "dev" => BenchSplit.Dev,
                        "holdout" => BenchSplit.Holdout,
                        "all" => BenchSplit.All,
                        var other => throw new ArgumentException($"Unknown --split '{other}'. Expected dev|holdout|all.")
                    };
                    break;
                case "--external-holdout-dir":
                    opts.ExternalHoldoutDir = Path.GetFullPath(Next());
                    break;
                case "--filter":
                case "--scenarios":
                    opts.Filter = Next()
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    break;
                case "--seed":
                    opts.Seed = int.Parse(Next(), CultureInfo.InvariantCulture);
                    break;
                case "--out":
                case "--output":
                    opts.OutputDir = Path.GetFullPath(Next());
                    break;
                case "--label":
                    opts.Label = Next();
                    break;
                case "--timeout":
                    opts.TimeoutSeconds = Math.Clamp(int.Parse(Next(), CultureInfo.InvariantCulture), 10, 1800);
                    break;
                case "--list":
                    opts.ListCasesOnly = true;
                    break;
            }
        }
        return opts;
    }
}
