using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using OpenAI.Chat;
using OpenAI.Responses;
using System;
using System.Collections.Generic;

// ResponsesClient 为 OpenAI SDK 的 Experimental(OPENAI001) 面；Archive.Tests 把该诊断视为错误。
#pragma warning disable OPENAI001

namespace Athena.UI.Services.Context;

/// <summary>
/// Immutable semantic inputs for one top-level user request. The SDK option instance and
/// tool objects are created once and are never updated during its tool loop.
/// </summary>
public sealed record EffectiveRequestRuntimeSnapshot(
    string RequestId,
    ChatClient ChatClient,
    EffectiveOpenAiModel MainModel,
    EffectiveOpenAiModel? ImageRecognitionModel,
    ResolvedModelMetadata ModelMetadata,
    ResolvedContextPolicy ContextPolicy,
    OpenAiModelExecutionPolicyIdentity ExecutionPolicyIdentity,
    ChatCompletionOptions ChatOptions,
    IReadOnlyList<ChatTool> ToolDefinitions,
    string ToolFingerprint,
    bool FunctionCallingEnabled,
    string BaseSystemPrompt,
    int TimeoutSeconds,
    int RequestFormatVersion,
    DateTimeOffset CapturedAtUtc,
    EffectiveContextPolicySnapshot? CompressionPolicySnapshot = null,
    ResponsesClient? ResponsesClient = null,
    ICompletionTransport? Transport = null,
    string? PromptCacheKey = null,
    bool EnableOpenRouterAnthropicCacheControl = false);
