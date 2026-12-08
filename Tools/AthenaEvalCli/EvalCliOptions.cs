using System.Text.Json;

namespace Athena.EvalCli;

/// <summary>Parsed command-line options for the headless Athena evaluation bridge.</summary>
public sealed class EvalCliOptions
{
    public bool ShowVersion { get; set; }
    public bool SelfCheck { get; set; }
    public string Label { get; set; } = "athena-eval";
    public string WorkspaceDir { get; set; } = Environment.CurrentDirectory;
    public string? Prompt { get; set; }
    public string? PromptFile { get; set; }
    public string? DataDir { get; set; }
    public string? OutTracePath { get; set; }
    public int TimeoutSeconds { get; set; } = 600;

    // Provider / model configuration (purely in-memory; API keys read only from env or read-only template).
    public string? ConfigTemplatePath { get; set; }
    public string? ProviderId { get; set; }
    public string? ProviderName { get; set; }
    public string? ProviderUrl { get; set; }
    public string? Protocol { get; set; }
    public string? ApiKeyEnv { get; set; }
    public string? Model { get; set; }
    public string? ApprovalModel { get; set; }
    public string? SubAgentModel { get; set; }
    public string? CompressionModel { get; set; }
    public string? MainEffort { get; set; }
    public string? ApprovalEffort { get; set; }
    public string? SubAgentEffort { get; set; }

    // Feature switches
    public string? ApprovalMode { get; set; }
    public bool? PtcEnabled { get; set; }
    public bool? SubAgentsEnabled { get; set; }
    public bool? SkillsEnabled { get; set; }
    public bool? WebSearchEnabled { get; set; }
    public string? OfficeMode { get; set; }
    public int? MaxParallelToolCalls { get; set; }
    public bool OfficeHint { get; set; }
    public string? McpConfigPath { get; set; }

    /// <summary>
    /// Opt-in flag intended ONLY for ephemeral container sandboxes (e.g. Terminal-Bench / SWE-bench Podman containers)
    /// where tasks run as root and edit /etc, /var, /usr, or /root. Defaults to false (preserves desktop safety policy).
    /// </summary>
    public bool SandboxUnrestrictedFs { get; set; }

    public static EvalCliOptions Parse(string[] args)
    {
        var raw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a is "-v" or "--version")
            {
                raw["version"] = "true";
                continue;
            }
            if (!a.StartsWith("--", StringComparison.Ordinal)) continue;
            var eq = a.IndexOf('=');
            if (eq > 2)
            {
                raw[a[2..eq]] = a[(eq + 1)..];
            }
            else
            {
                var key = a[2..];
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    raw[key] = args[++i];
                else
                    raw[key] = "true";
            }
        }

        // Optional JSON args-file provides base values; explicit CLI flags override them.
        if (raw.TryGetValue("args-file", out var argsFile) && File.Exists(argsFile))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(argsFile));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!raw.ContainsKey(prop.Name) && prop.Value.ValueKind != JsonValueKind.Null)
                    {
                        raw[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                            ? prop.Value.GetString() ?? string.Empty
                            : prop.Value.GetRawText();
                    }
                }
            }
        }

        static bool? ParseNullableBool(Dictionary<string, string> map, string key)
            => map.TryGetValue(key, out var s) && bool.TryParse(s, out var b) ? b : null;

        static int? ParseNullableInt(Dictionary<string, string> map, string key)
            => map.TryGetValue(key, out var s) && int.TryParse(s, out var n) ? n : null;

        var opts = new EvalCliOptions
        {
            ShowVersion = ParseNullableBool(raw, "version") ?? false,
            SelfCheck = ParseNullableBool(raw, "self-check") ?? false,
            Label = raw.GetValueOrDefault("label") ?? "athena-eval",
            WorkspaceDir = Path.GetFullPath(raw.GetValueOrDefault("workspace") ?? Environment.CurrentDirectory),
            Prompt = raw.GetValueOrDefault("prompt"),
            PromptFile = raw.GetValueOrDefault("prompt-file"),
            DataDir = raw.GetValueOrDefault("data-dir"),
            OutTracePath = raw.GetValueOrDefault("out-trace") ?? raw.GetValueOrDefault("out"),
            TimeoutSeconds = Math.Clamp(ParseNullableInt(raw, "timeout") ?? 600, 5, 7200),
            ConfigTemplatePath = raw.GetValueOrDefault("config-template") ?? raw.GetValueOrDefault("config"),
            ProviderId = raw.GetValueOrDefault("provider-id"),
            ProviderName = raw.GetValueOrDefault("provider-name"),
            ProviderUrl = raw.GetValueOrDefault("provider-url"),
            Protocol = raw.GetValueOrDefault("protocol"),
            ApiKeyEnv = raw.GetValueOrDefault("api-key-env"),
            Model = raw.GetValueOrDefault("model"),
            ApprovalModel = raw.GetValueOrDefault("approval-model"),
            SubAgentModel = raw.GetValueOrDefault("subagent-model"),
            CompressionModel = raw.GetValueOrDefault("compression-model"),
            MainEffort = raw.GetValueOrDefault("main-effort"),
            ApprovalEffort = raw.GetValueOrDefault("approval-effort"),
            SubAgentEffort = raw.GetValueOrDefault("subagent-effort"),
            ApprovalMode = raw.GetValueOrDefault("approval-mode"),
            PtcEnabled = ParseNullableBool(raw, "ptc"),
            SubAgentsEnabled = ParseNullableBool(raw, "subagents"),
            SkillsEnabled = ParseNullableBool(raw, "skills"),
            WebSearchEnabled = ParseNullableBool(raw, "web-search"),
            OfficeMode = raw.GetValueOrDefault("office-mode"),
            MaxParallelToolCalls = ParseNullableInt(raw, "max-parallel"),
            OfficeHint = ParseNullableBool(raw, "office-hint") ?? false,
            McpConfigPath = raw.GetValueOrDefault("mcp-config"),
            SandboxUnrestrictedFs = ParseNullableBool(raw, "sandbox-unrestricted-fs") ?? false
        };
        return opts;
    }

    public string ResolvePrompt()
    {
        if (!string.IsNullOrWhiteSpace(PromptFile))
            return File.ReadAllText(PromptFile);
        if (!string.IsNullOrWhiteSpace(Prompt))
            return Prompt;
        throw new ArgumentException("Either --prompt or --prompt-file is required.");
    }
}
