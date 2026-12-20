using System;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using OpenAI;
using OpenAI.Chat;
using Serilog;

namespace Athena.UI.Services.GameMode;

public enum PolisAiTier
{
    /// <summary>高并发快模型池（4–24 路并发）：市民对话、街头群戏、NPC 自主意图规划、流言传播、AI 导演事件、辩论围观与陪审团。</summary>
    Fast,
    /// <summary>强叙事与辩论模型池（2 路并发）：雅典娜深度交谈、公民大会反方辩论、三幕终局《城邦编年史》。</summary>
    Narrative
}

public enum PolisTalkStatus
{
    Ok,
    NotConfigured,
    Busy,
    Failed
}

public sealed record PolisTalkReply(PolisTalkStatus Status, string? Text = null);

public sealed record PolisAiPoolTelemetry(int FastInFlight, int FastMaxConcurrency, int NarrativeInFlight, long TotalFastCalls, long TotalNarrativeCalls);

/// <summary>独立城邦游戏的高并发活跃 AI 引擎：直接读取游戏设置页配置的供应商与模型，不提供离线降级。</summary>
public interface IPolisAiEngine
{
    PolisModelValidationResult ValidateConfiguration();
    PolisAiPoolTelemetry GetTelemetry();
    Task<PolisTalkReply> CompleteAsync(PolisAiTier tier, PolisTalkPrompt prompt, Action<string>? onVisible = null, CancellationToken cancellationToken = default);
}

public sealed class PolisAiEngine : IPolisAiEngine, IDisposable
{
    public static readonly TimeSpan FastTimeout = TimeSpan.FromSeconds(24);
    public static readonly TimeSpan NarrativeTimeout = TimeSpan.FromSeconds(45);

    private readonly IPolisSettingsStore _settingsStore;
    private readonly IConfigService _configService;
    private readonly ILogger _logger;
    private readonly PipelineTransport? _transport;
    private readonly object _poolGate = new();
    private SemaphoreSlim _fastSemaphore;
    private int _fastCapacity;
    private readonly SemaphoreSlim _narrativeSemaphore = new(2, 2);
    private int _fastInFlight;
    private int _narrativeInFlight;
    private long _totalFastCalls;
    private long _totalNarrativeCalls;

    public PolisAiEngine(IPolisSettingsStore settingsStore, IConfigService configService, ILogger logger, PipelineTransport? transport = null)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<PolisAiEngine>();
        _transport = transport;
        _fastCapacity = _settingsStore.Load().EffectiveFastConcurrency;
        _fastSemaphore = new SemaphoreSlim(_fastCapacity, _fastCapacity);
    }

    public PolisModelValidationResult ValidateConfiguration()
    {
        var settings = _settingsStore.Load();
        var config = _configService.Load();
        return PolisModelConfigValidator.Validate(settings, config.AiModels.Providers, config.AiModels.ModelMetadataProfiles);
    }

    public PolisAiPoolTelemetry GetTelemetry()
        => new(Volatile.Read(ref _fastInFlight), _fastCapacity, Volatile.Read(ref _narrativeInFlight),
               Interlocked.Read(ref _totalFastCalls), Interlocked.Read(ref _totalNarrativeCalls));

    private SemaphoreSlim GetFastSemaphore(int desiredConcurrency)
    {
        lock (_poolGate)
        {
            if (_fastCapacity != desiredConcurrency)
            {
                _fastCapacity = desiredConcurrency;
                _fastSemaphore = new SemaphoreSlim(desiredConcurrency, desiredConcurrency);
            }
            return _fastSemaphore;
        }
    }

    public async Task<PolisTalkReply> CompleteAsync(
        PolisAiTier tier,
        PolisTalkPrompt prompt,
        Action<string>? onVisible = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var settings = _settingsStore.Load();
        var config = _configService.Load();
        var validation = PolisModelConfigValidator.Validate(settings, config.AiModels.Providers, config.AiModels.ModelMetadataProfiles);
        if (!validation.IsReady)
            return new PolisTalkReply(PolisTalkStatus.NotConfigured);

        var effective = tier == PolisAiTier.Fast ? validation.FastEffective!.Value : validation.NarrativeEffective!.Value;
        var sem = tier == PolisAiTier.Fast ? GetFastSemaphore(settings.EffectiveFastConcurrency) : _narrativeSemaphore;

        // 高并发非阻塞等待队列（最多等 6 秒入池，确保并发活跃而不卡死）
        var acquired = await sem.WaitAsync(TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
        if (!acquired) return new PolisTalkReply(PolisTalkStatus.Busy);

        if (tier == PolisAiTier.Fast) { Interlocked.Increment(ref _fastInFlight); Interlocked.Increment(ref _totalFastCalls); }
        else { Interlocked.Increment(ref _narrativeInFlight); Interlocked.Increment(ref _totalNarrativeCalls); }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(tier == PolisAiTier.Fast ? FastTimeout : NarrativeTimeout);

            var raw = new StringBuilder();
            var shown = string.Empty;
            void Append(string? delta)
            {
                if (string.IsNullOrEmpty(delta)) return;
                raw.Append(delta);
                if (onVisible == null) return;
                var visible = PolisTalk.VisibleSoFar(raw.ToString());
                if (visible.Length > prompt.MaxReplyChars) visible = visible[..prompt.MaxReplyChars];
                if (visible == shown) return;
                shown = visible;
                onVisible(visible);
            }

            var timeoutSec = Math.Max(30, config.Timeout);
            if (ResponsesCallHelpers.ShouldUseResponses(effective))
            {
                var responses = ResponsesCallHelpers.CreateResponsesClient(effective, timeoutSec, _transport);
                var options = ResponsesCallHelpers.CreateOptions(effective, prompt.System, (float?)effective.Temperature, effective.MaxOutputTokens);
                ResponsesCallHelpers.AddInputItems(options, prompt.Messages.Select(ToChatMessage).ToList());
                var (text, _) = await ResponsesCallHelpers.StreamOutputTextAsync(responses, options, timeout.Token, Append).ConfigureAwait(false);
                if (raw.Length == 0) Append(text);
            }
            else
            {
                var clientOptions = OpenAiClientOptionsFactory.Create(effective.BaseUrl, timeoutSec);
                if (_transport != null) clientOptions.Transport = _transport;
                var client = new OpenAIClient(new ApiKeyCredential(effective.ApiKey), clientOptions).GetChatClient(effective.Model);
                var messages = new List<OpenAI.Chat.ChatMessage> { new SystemChatMessage(prompt.System) };
                messages.AddRange(prompt.Messages.Select(ToChatMessage));
                var stream = client.CompleteChatStreamingAsync(
                    messages,
                    new ChatCompletionOptions { Temperature = (float?)effective.Temperature, MaxOutputTokenCount = effective.MaxOutputTokens },
                    timeout.Token);
                await foreach (var update in stream.ConfigureAwait(false))
                {
                    foreach (var part in update.ContentUpdate) Append(part.Text);
                }
            }

            var stripped = ConversationTitleGenerator.StripReasoning(raw.ToString());
            var answer = prompt.Raw
                ? (string.IsNullOrWhiteSpace(stripped) ? null : stripped.Trim() is var t && t.Length > prompt.MaxReplyChars ? t[..prompt.MaxReplyChars] : stripped.Trim())
                : PolisTalk.Sanitize(stripped, prompt.MaxReplyChars);
            return answer == null ? new PolisTalkReply(PolisTalkStatus.Failed) : new PolisTalkReply(PolisTalkStatus.Ok, answer);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Debug("Polis AI call timed out ({Tier})", tier);
            return new PolisTalkReply(PolisTalkStatus.Failed);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Polis AI call failed ({Tier})", tier);
            return new PolisTalkReply(PolisTalkStatus.Failed);
        }
        finally
        {
            if (tier == PolisAiTier.Fast) Interlocked.Decrement(ref _fastInFlight);
            else Interlocked.Decrement(ref _narrativeInFlight);
            sem.Release();
        }
    }

    private static OpenAI.Chat.ChatMessage ToChatMessage((string Role, string Text) m)
        => m.Role == "assistant" ? new AssistantChatMessage(m.Text) : new UserChatMessage(m.Text);

    public void Dispose()
    {
        _fastSemaphore.Dispose();
        _narrativeSemaphore.Dispose();
    }
}
