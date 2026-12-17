using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using OpenAI;
using OpenAI.Chat;
using System;
using System.ClientModel;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services;

/// <summary>解析统一供应商配置，并为业务角色创建 OpenAI SDK 客户端。</summary>
public sealed class OpenAiModelRuntimeFactory
{
    private readonly IConfigService _configService;

    public OpenAiModelRuntimeFactory(IConfigService configService)
    {
        _configService = configService;
    }

    public EffectiveOpenAiModel Resolve(AiModelRole role)
        => Resolve(_configService.Load(), role);

    public static EffectiveOpenAiModel Resolve(AppConfig config, AiModelRole role)
    {
        var settings = GetRoleSettings(config, role);

        var provider = config.AiModels.Providers.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, settings.ProviderId, StringComparison.Ordinal));
        if (provider == null)
        {
            throw new InvalidOperationException($"Provider for model role '{role}' is not configured.");
        }

        var profile = config.AiModels.ModelMetadataProfiles.FirstOrDefault(candidate =>
            string.Equals(candidate.ProviderId, settings.ProviderId, StringComparison.Ordinal)
            && string.Equals(candidate.ExternalModelId, settings.Model, StringComparison.Ordinal));
        var effort = settings.ReasoningEffort ?? profile?.Overrides.ReasoningEffort ?? ReasoningEffort.Auto;

        return new EffectiveOpenAiModel(
            provider.ProviderPreset,
            provider.DisplayName,
            provider.BaseUrl,
            provider.ApiKey,
            settings.Model,
            GetInternalTemperature(role),
            GetInternalMaxOutputTokens(role),
            provider.Protocol,
            effort);
    }

    internal static OpenAiModelClientIdentity ComputeClientIdentity(AppConfig config, AiModelRole role)
    {
        try
        {
            var effective = Resolve(config, role);
            return new OpenAiModelClientIdentity(
                effective.BaseUrl,
                effective.ApiKey,
                effective.Model,
                config.Timeout,
                effective.Protocol);
        }
        catch
        {
            return default;
        }
    }

    internal static OpenAiModelExecutionPolicyIdentity ComputeExecutionPolicyIdentity(
        AppConfig config,
        AiModelRole role,
        ResolvedModelMetadata metadata,
        ResolvedContextPolicy policy,
        string catalogRevision,
        int requestFormatVersion)
    {
        var settings = GetRoleSettings(config, role);
        var provider = config.AiModels.Providers.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, settings.ProviderId, StringComparison.Ordinal));
        var profile = config.AiModels.ModelMetadataProfiles.FirstOrDefault(candidate =>
            string.Equals(candidate.ProviderId, settings.ProviderId, StringComparison.Ordinal)
            && string.Equals(candidate.ExternalModelId, settings.Model, StringComparison.Ordinal));
        var profileRevision = settings.ReasoningEffort is { } roleEffort
            ? $"{ComputeProfileRevision(profile)}\u001froleEffort:{roleEffort}"
            : ComputeProfileRevision(profile);
        return new OpenAiModelExecutionPolicyIdentity(
            settings.ProviderId,
            settings.Model,
            profileRevision,
            catalogRevision,
            policy.ContextWindowTokens,
            policy.OutputReserveTokens,
            requestFormatVersion,
            provider?.Protocol ?? ProviderProtocol.Auto);
    }

    internal static ModelRoleSettings GetRoleSettings(AppConfig config, AiModelRole role) => role switch
    {
        AiModelRole.MainConversation => config.AiModels.MainConversation,
        AiModelRole.TitleGeneration => config.AiModels.TitleGeneration,
        AiModelRole.ContextCompression => config.AiModels.ContextCompression,
        AiModelRole.Approval => config.AiModels.Approval,
        AiModelRole.Embedding => config.AiModels.Embedding,
        AiModelRole.SubAgent => config.AiModels.SubAgent,
        AiModelRole.KnowledgeMaintenance => config.AiModels.KnowledgeMaintenance,
        AiModelRole.ImageRecognition => config.AiModels.ImageRecognition,
        AiModelRole.ComputerUse => config.AiModels.ComputerUse,
        AiModelRole.Companion => config.AiModels.Companion,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, null)
    };

    internal static string ComputeProfileRevision(ProviderModelMetadataProfile? profile)
    {
        if (profile == null) return "none";
        var values = string.Join('\u001f',
            profile.ProviderId,
            profile.ExternalModelId,
            profile.BindingMode,
            profile.PinnedOpenRouterModelId ?? string.Empty,
            profile.Overrides.ContextWindowTokens,
            profile.Overrides.MaxCompletionTokens,
            profile.Overrides.SupportsTools,
            profile.Overrides.SupportsReasoning,
            profile.Overrides.SupportsStructuredOutput,
            profile.Overrides.SupportsResponses,
            profile.Overrides.ReasoningEffort,
            string.Join('\u001e', profile.Overrides.InputModalities ?? []),
            string.Join('\u001e', profile.Overrides.OutputModalities ?? []));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(values))).ToLowerInvariant();
    }

    /// <summary>
    /// 只有主对话发 temperature；所有辅助角色（标题、压缩、审批、子代理、维护、浏览器、宠物……）一律不发，用供应商默认值。
    /// 推理型模型拒收这个参数：<c>openai/gpt-6-luna</c> 经 OrcaRouter 带 <c>temperature: 0.2</c> 直接 400
    /// <c>upstream_rejected_request</c>，不带则 200（2026-10-08 实测；OpenRouter 目录里它的 supported_parameters 也没有
    /// temperature，467 个模型里有 111 个同样没有）。辅助角色可以是用户选的任意模型，一个调味参数不值得拿整次调用去赌。
    /// </summary>
    private static double? GetInternalTemperature(AiModelRole role)
        => role == AiModelRole.MainConversation ? 0.7 : null;

    private static int GetInternalMaxOutputTokens(AiModelRole role) => role switch
    {
        AiModelRole.Approval => 2048,
        AiModelRole.Embedding => 0,
        AiModelRole.KnowledgeMaintenance => 4096,
        AiModelRole.ImageRecognition => 4096,
        AiModelRole.ComputerUse => 16384,
        AiModelRole.Companion => 256,
        _ => 64000
    };

    /// <summary>应用级请求超时（秒），供 Responses 客户端等非 OpenAIClient 路径复用。</summary>
    public int TimeoutSeconds => _configService.Load().Timeout;

    public ChatClient CreateChatClient(AiModelRole role)
    {
        return CreateChatClient(_configService.Load(), role);
    }

    /// <summary>输出量大的角色（如上下文压缩）需要按生成规模放宽的超时，而不是全局扁平值。</summary>
    public ChatClient CreateChatClient(AiModelRole role, int timeoutSeconds)
    {
        var config = _configService.Load();
        var effective = Resolve(config, role);
        effective.ValidateChatRole(role);
        return CreateClient(effective, timeoutSeconds).GetChatClient(effective.Model);
    }

    public ChatClient CreateChatClient(AppConfig config, AiModelRole role)
    {
        var effective = Resolve(config, role);
        effective.ValidateChatRole(role);
        return CreateClient(effective, config.Timeout).GetChatClient(effective.Model);
    }

    public async Task<(bool Success, string Message)> TestChatAsync(
        AiModelRole role,
        CancellationToken cancellationToken = default)
        => await TestChatAsync(_configService.Load(), role, cancellationToken);

    public async Task<(bool Success, string Message)> TestChatAsync(
        AppConfig config,
        AiModelRole role,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var effective = Resolve(config, role);
            effective.ValidateChatRole(role);
            var client = CreateClient(effective, config.Timeout).GetChatClient(effective.Model);
            var options = new ChatCompletionOptions();
            ApplyChatReasoningEffort(options, effective.Effort);
            var completion = await client.CompleteChatAsync(
                new List<OpenAI.Chat.ChatMessage> { new UserChatMessage("Reply with OK.") },
                options,
                cancellationToken);
            var text = string.Concat(completion.Value.Content.Select(part => part.Text));
            return (true, string.IsNullOrWhiteSpace(text) ? "Connection succeeded." : text.Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>将 Athena 的推理强度映射到 Chat Completions 的 <c>reasoning_effort</c>（Auto 表示不发送）。</summary>
    internal static void ApplyChatReasoningEffort(ChatCompletionOptions options, ReasoningEffort effort)
    {
        if (effort == ReasoningEffort.Auto) return;
#pragma warning disable OPENAI001
        options.ReasoningEffortLevel = effort switch
        {
            ReasoningEffort.None => ChatReasoningEffortLevel.None,
            ReasoningEffort.Minimal => ChatReasoningEffortLevel.Minimal,
            ReasoningEffort.Low => ChatReasoningEffortLevel.Low,
            ReasoningEffort.High => ChatReasoningEffortLevel.High,
            ReasoningEffort.XHigh => (ChatReasoningEffortLevel)"xhigh",
            ReasoningEffort.Max => (ChatReasoningEffortLevel)"max",
            _ => ChatReasoningEffortLevel.Medium
        };
#pragma warning restore OPENAI001
    }

    internal static OpenAIClient CreateClient(EffectiveOpenAiModel effective, int timeoutSeconds,
        System.ClientModel.Primitives.PipelineTransport? transport = null)
    {
        var options = OpenAiClientOptionsFactory.Create(effective.BaseUrl, timeoutSeconds);
        if (transport != null) options.Transport = transport;
        return new OpenAIClient(new ApiKeyCredential(effective.ApiKey), options);
    }
}

internal readonly record struct OpenAiModelClientIdentity(
    string? BaseUrl,
    string? ApiKey,
    string? Model,
    int Timeout,
    ProviderProtocol Protocol);

public readonly record struct OpenAiModelExecutionPolicyIdentity(
    string ProviderId,
    string ExternalModelId,
    string ProfileRevision,
    string CatalogRevision,
    long EffectiveContextWindow,
    long EffectiveMaxOutput,
    int RequestFormatVersion,
    ProviderProtocol Protocol = ProviderProtocol.Auto);

public readonly record struct EffectiveOpenAiModel(
    string ProviderPreset,
    string ProviderDisplayName,
    string BaseUrl,
    string ApiKey,
    string Model,
    double? Temperature,
    int MaxOutputTokens,
    ProviderProtocol Protocol = ProviderProtocol.Auto,
    ReasoningEffort Effort = ReasoningEffort.Auto)
{
    public void ValidateChatRole(AiModelRole role)
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(Model) || MaxOutputTokens <= 0)
        {
            throw new InvalidOperationException($"Model role '{role}' is not configured.");
        }
    }
}
