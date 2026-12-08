using System.Reflection;
using System.Text.Json;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;

namespace Athena.EvalCli;

/// <summary>
/// Builds a strictly in-memory <see cref="AppConfig"/> for headless benchmark evaluation.
/// Uses reflection for properties added in newer Athena commits so the exact same CLI source
/// can also be overlaid onto pre-V2 historical commits (e.g. bc7210e) without divergence.
/// </summary>
public static class EvalConfigBuilder
{
    public static AppConfig Build(EvalCliOptions opts, IPlatformPathService paths)
    {
        AppConfig config;
        if (!string.IsNullOrWhiteSpace(opts.ConfigTemplatePath))
        {
            if (!File.Exists(opts.ConfigTemplatePath))
                throw new FileNotFoundException($"Config template not found: {opts.ConfigTemplatePath}");
            // Copy to isolated temp file purely for ConfigService migration/deserialization, then delete immediately.
            var tmpCfg = Path.Combine(paths.GetAppDataDirectory(), $".template-{Guid.NewGuid():N}.json");
            Directory.CreateDirectory(paths.GetAppDataDirectory());
            File.Copy(opts.ConfigTemplatePath, tmpCfg, overwrite: true);
            try
            {
                var loader = new ConfigService(new SingleConfigPathOverride(paths, tmpCfg));
                config = loader.Load();
            }
            finally
            {
                try { if (File.Exists(tmpCfg)) File.Delete(tmpCfg); } catch { }
            }
        }
        else
        {
            config = new AppConfig
            {
                OnboardingCompleted = true,
                EnableMcp = false,
                EnableSkills = true,
                EnableSubAgents = true,
                PtcEnabled = false,
                WebSearchEnabled = false,
                ImageGenerationEnabled = false,
                DocumentParserEnabled = false,
                VirtualPetEnabled = false,
                SystemNotificationsEnabled = false,
                ChatAudioEnabled = false,
                KnowledgeMaintenanceEnabled = false,
                ToolApprovalMode = ToolApprovalMode.Off,
                MaxParallelToolCalls = 4,
                OfficeToolsMode = OfficeToolsMode.Auto
            };
        }

        config.ExecutionAnalysisEnabled = true;
        config.Timeout = Math.Max(config.Timeout, Math.Min(300, Math.Max(120, opts.TimeoutSeconds)));
        config.SystemNotificationsEnabled = false;
        config.VirtualPetEnabled = false;
        config.ChatAudioEnabled = false;
        config.KnowledgeMaintenanceEnabled = false;

        ApplyProviderAndModels(config, opts);
        ApplyFeatureFlags(config, opts);
        ApplyMcpConfig(config, opts);
        ApplySandboxPolicy(config, opts);

        return config;
    }

    private static void ApplyProviderAndModels(AppConfig config, EvalCliOptions opts)
    {
        var am = config.AiModels;
        string? targetProviderId = opts.ProviderId;

        if (!string.IsNullOrWhiteSpace(opts.ProviderUrl))
        {
            var apiKey = !string.IsNullOrWhiteSpace(opts.ApiKeyEnv)
                ? Environment.GetEnvironmentVariable(opts.ApiKeyEnv) ?? string.Empty
                : string.Empty;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new InvalidOperationException(
                    $"API key environment variable '{opts.ApiKeyEnv ?? "(unset)"}' is empty or unset.");
            }

            targetProviderId = string.IsNullOrWhiteSpace(targetProviderId) ? "eval-provider" : targetProviderId;
            var protocol = ProviderProtocol.Responses;
            if (!string.IsNullOrWhiteSpace(opts.Protocol)
                && Enum.TryParse<ProviderProtocol>(opts.Protocol, ignoreCase: true, out var parsedProto))
            {
                protocol = parsedProto;
            }

            var existing = am.Providers.FirstOrDefault(p => string.Equals(p.Id, targetProviderId, StringComparison.Ordinal));
            if (existing == null)
            {
                existing = new OpenAiProviderConfiguration
                {
                    Id = targetProviderId,
                    DisplayName = string.IsNullOrWhiteSpace(opts.ProviderName) ? "EvalProvider" : opts.ProviderName,
                    ProviderPreset = "Custom",
                    BaseUrl = opts.ProviderUrl.Trim(),
                    ApiKey = apiKey,
                    Protocol = protocol
                };
                am.Providers.Add(existing);
            }
            else
            {
                existing.BaseUrl = opts.ProviderUrl.Trim();
                existing.ApiKey = apiKey;
                existing.Protocol = protocol;
                if (!string.IsNullOrWhiteSpace(opts.ProviderName))
                    existing.DisplayName = opts.ProviderName;
            }
        }
        else if (!string.IsNullOrWhiteSpace(opts.ApiKeyEnv))
        {
            // Optional API key override for a provider loaded from ConfigTemplatePath.
            var apiKey = Environment.GetEnvironmentVariable(opts.ApiKeyEnv);
            if (!string.IsNullOrWhiteSpace(apiKey) && !string.IsNullOrWhiteSpace(targetProviderId))
            {
                var p = am.Providers.FirstOrDefault(x => string.Equals(x.Id, targetProviderId, StringComparison.Ordinal));
                if (p != null) p.ApiKey = apiKey;
            }
        }

        if (!string.IsNullOrWhiteSpace(targetProviderId) && !string.IsNullOrWhiteSpace(opts.Model))
        {
            var allRoles = new[]
            {
                am.MainConversation, am.TitleGeneration, am.ContextCompression,
                am.Approval, am.SubAgent, am.KnowledgeMaintenance,
                am.ImageRecognition, am.ComputerUse, am.Companion
            };
            foreach (var role in allRoles)
            {
                if (role == null) continue;
                role.ProviderId = targetProviderId;
                role.Model = opts.Model;
            }

            if (!string.IsNullOrWhiteSpace(opts.ApprovalModel))
                am.Approval.Model = opts.ApprovalModel;
            if (!string.IsNullOrWhiteSpace(opts.SubAgentModel))
                am.SubAgent.Model = opts.SubAgentModel;
            if (!string.IsNullOrWhiteSpace(opts.CompressionModel))
                am.ContextCompression.Model = opts.CompressionModel;

            // Ensure provider model list contains every referenced model ID.
            var provider = am.Providers.FirstOrDefault(p => string.Equals(p.Id, targetProviderId, StringComparison.Ordinal));
            if (provider != null)
            {
                foreach (var modelId in new[] { opts.Model, opts.ApprovalModel, opts.SubAgentModel, opts.CompressionModel }
                    .Where(m => !string.IsNullOrWhiteSpace(m))
                    .Distinct(StringComparer.Ordinal))
                {
                    if (!provider.Models.Any(m => string.Equals(m.Id, modelId, StringComparison.Ordinal)))
                    {
                        provider.Models.Add(new ProviderModelDescriptor
                        {
                            Id = modelId!,
                            Capability = ModelCapability.Text
                        });
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(opts.MainEffort)
                && Enum.TryParse<ReasoningEffort>(opts.MainEffort, ignoreCase: true, out var parsedMainEffort))
            {
                var profile = am.ModelMetadataProfiles.FirstOrDefault(p =>
                    string.Equals(p.ProviderId, targetProviderId, StringComparison.Ordinal)
                    && string.Equals(p.ExternalModelId, opts.Model, StringComparison.Ordinal));
                if (profile == null)
                {
                    profile = new ProviderModelMetadataProfile
                    {
                        ProviderId = targetProviderId,
                        ExternalModelId = opts.Model
                    };
                    am.ModelMetadataProfiles.Add(profile);
                }
                profile.Overrides.ReasoningEffort = parsedMainEffort;
            }
        }

        // Per-role ReasoningEffort overrides (reflection-safe for historical commits before 5487c43).
        TrySetRoleReasoningEffort(am.Approval, opts.ApprovalEffort);
        TrySetRoleReasoningEffort(am.SubAgent, opts.SubAgentEffort);
    }

    public static string? TryGetRoleReasoningEffort(ModelRoleSettings role)
    {
        var prop = typeof(ModelRoleSettings).GetProperty("ReasoningEffort", BindingFlags.Public | BindingFlags.Instance);
        return prop?.GetValue(role)?.ToString();
    }

    private static void TrySetRoleReasoningEffort(ModelRoleSettings role, string? effortText)
    {
        if (string.IsNullOrWhiteSpace(effortText)) return;
        if (!Enum.TryParse<ReasoningEffort>(effortText, ignoreCase: true, out var parsed)) return;
        var prop = typeof(ModelRoleSettings).GetProperty("ReasoningEffort", BindingFlags.Public | BindingFlags.Instance);
        if (prop != null && prop.CanWrite)
        {
            prop.SetValue(role, parsed);
        }
    }

    private static void ApplyFeatureFlags(AppConfig config, EvalCliOptions opts)
    {
        if (!string.IsNullOrWhiteSpace(opts.ApprovalMode)
            && Enum.TryParse<ToolApprovalMode>(opts.ApprovalMode, ignoreCase: true, out var parsedMode))
        {
            config.ToolApprovalMode = parsedMode;
        }
        if (opts.PtcEnabled is { } ptc) config.PtcEnabled = ptc;
        if (opts.SubAgentsEnabled is { } sa) config.EnableSubAgents = sa;
        if (opts.SkillsEnabled is { } sk) config.EnableSkills = sk;
        if (opts.WebSearchEnabled is { } ws) config.WebSearchEnabled = ws;
        if (opts.MaxParallelToolCalls is { } mp) config.MaxParallelToolCalls = Math.Clamp(mp, 1, 16);
        if (!string.IsNullOrWhiteSpace(opts.OfficeMode)
            && Enum.TryParse<OfficeToolsMode>(opts.OfficeMode, ignoreCase: true, out var parsedOffice))
        {
            config.OfficeToolsMode = parsedOffice;
        }
    }

    private static void ApplyMcpConfig(AppConfig config, EvalCliOptions opts)
    {
        if (string.IsNullOrWhiteSpace(opts.McpConfigPath)) return;
        if (!File.Exists(opts.McpConfigPath))
            throw new FileNotFoundException($"MCP config file not found: {opts.McpConfigPath}");

        var json = File.ReadAllText(opts.McpConfigPath);
        var servers = JsonSerializer.Deserialize<List<McpServerConfig>>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        if (servers is { Count: > 0 })
        {
            config.EnableMcp = true;
            config.McpServers.Clear();
            foreach (var srv in servers)
            {
                config.McpServers.Add(srv);
            }
        }
    }

    private static void ApplySandboxPolicy(AppConfig config, EvalCliOptions opts)
    {
        if (!opts.SandboxUnrestrictedFs) return;
        // Container-only evaluation mode: Podman container itself provides OS isolation.
        // Clears desktop host directory blocklists so Terminal-Bench tasks running as root
        // can legitimately inspect/modify /etc, /var, /usr, and /root inside the disposable container.
        config.FileSystemPolicy.Platforms.Linux.ReadAccess.BlockedDirectories.Clear();
        config.FileSystemPolicy.Platforms.Linux.WriteAccess.BlockedDirectories.Clear();
    }

    private sealed class SingleConfigPathOverride(IPlatformPathService inner, string configPath) : IPlatformPathService
    {
        public string GetAppDataDirectory() => inner.GetAppDataDirectory();
        public string GetConfigFilePath() => configPath;
        public string GetLogDirectory() => inner.GetLogDirectory();
        public string GetKnowledgeBaseDirectory() => inner.GetKnowledgeBaseDirectory();
        public string GetHistoryDirectory() => inner.GetHistoryDirectory();
        public string GetPendingArchiveDirectory() => inner.GetPendingArchiveDirectory();
        public string GetAttachmentDirectory() => inner.GetAttachmentDirectory();
        public string GetImageGenerationSessionDirectory() => inner.GetImageGenerationSessionDirectory();
        public string GetCronTasksFilePath() => inner.GetCronTasksFilePath();
        public string GetLegacyScheduledTasksFilePath() => inner.GetLegacyScheduledTasksFilePath();
        public string GetVectorStoreFilePath() => inner.GetVectorStoreFilePath();
        public string GetWorkspacesDirectory() => inner.GetWorkspacesDirectory();
        public string GetWorkspaceKnowledgeDirectory(string workspaceId) => inner.GetWorkspaceKnowledgeDirectory(workspaceId);
    }
}
