using System;
using System.ClientModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using OpenAI;
using OpenAI.Audio;
using Serilog;

namespace Athena.UI.Services.Audio;

/// <summary>
/// Glaux 轻量语音服务：
/// - 遵循仓库零音频库约定：麦克风录音调用本机已有工具（sox `rec` / `ffmpeg` / Linux `arecord`），
///   转写调用 OpenAI SDK <c>AudioClient.TranscribeAudioAsync</c>；
/// - 朗读回复直接复用 <see cref="IChatService.GenerateAssistantSpeechAsync"/> 与 <see cref="ISystemAudioService"/>。
/// </summary>
public sealed class GlauxVoiceService : IGlauxVoiceService
{
    private const string DefaultSttModel = "whisper-1";

    private readonly IConfigService _configService;
    private readonly IPlatformPathService _paths;
    private readonly ILogger _logger;
    private readonly IChatService? _chatService;
    private readonly ISystemAudioService? _systemAudio;

    private readonly object _recLock = new();
    private Process? _recProcess;
    private string? _recFilePath;
    private bool _disposed;

    public bool IsRecording
    {
        get
        {
            lock (_recLock) { return _recProcess != null && !_recProcess.HasExited; }
        }
    }

    public GlauxVoiceService(
        IConfigService configService,
        IPlatformPathService paths,
        ILogger logger,
        IChatService? chatService = null,
        ISystemAudioService? systemAudio = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<GlauxVoiceService>();
        _chatService = chatService;
        _systemAudio = systemAudio;
    }

    public Task<(bool Started, string? Error)> StartRecordingAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return Task.FromResult<(bool, string?)>((false, "语音服务已释放"));

        lock (_recLock)
        {
            if (_recProcess != null && !_recProcess.HasExited)
            {
                return Task.FromResult<(bool, string?)>((true, null));
            }

            var tempDir = Path.Combine(_paths.GetGlauxDirectory(), "TempVoice");
            Directory.CreateDirectory(tempDir);
            var outFile = Path.Combine(tempDir, $"rec-{Guid.NewGuid():N}.wav");

            var psi = ResolveRecorderStartInfo(outFile);
            if (psi == null)
            {
                return Task.FromResult<(bool, string?)>((false, "未找到可用的本机录音工具（可安装 sox 或 ffmpeg 后使用语音输入）。"));
            }

            try
            {
                var proc = Process.Start(psi);
                if (proc == null)
                {
                    return Task.FromResult<(bool, string?)>((false, "启动录音进程失败。"));
                }

                _recProcess = proc;
                _recFilePath = outFile;
                return Task.FromResult<(bool, string?)>((true, null));
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to start voice recording process");
                return Task.FromResult<(bool, string?)>((false, $"无法启动录音：{ex.Message}"));
            }
        }
    }

    public async Task<(bool Succeeded, string Transcript, string? Error)> StopAndTranscribeAsync(CancellationToken cancellationToken = default)
    {
        Process? proc;
        string? filePath;
        lock (_recLock)
        {
            proc = _recProcess;
            filePath = _recFilePath;
            _recProcess = null;
            _recFilePath = null;
        }

        if (proc != null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    // 先优雅通知退出让 WAV 头正确刷新；超时再强制结束
                    try { proc.StandardInput.Write('q'); proc.StandardInput.Flush(); } catch { }
                    if (!proc.WaitForExit(1200))
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(1000);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Stopping voice recorder process threw");
            }
            finally
            {
                proc.Dispose();
            }
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (false, string.Empty, "未录到有效语音文件。");
        }

        try
        {
            var fi = new FileInfo(filePath);
            if (fi.Length < 1024)
            {
                return (false, string.Empty, "录音时间太短，未识别到语音内容。");
            }

            var config = _configService.Load();
            var (baseUrl, apiKey, model) = ResolveTranscriptionEndpoint(config);
            if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(baseUrl))
            {
                return (false, string.Empty, "尚未配置可用于语音转文字的 API 密钥或端点。");
            }

            var clientOptions = OpenAiClientOptionsFactory.Create(baseUrl, config.Timeout);
            var audioClient = new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions)
                .GetAudioClient(model);

            await using var audioStream = File.OpenRead(filePath);
            var result = await audioClient.TranscribeAudioAsync(
                audioStream,
                Path.GetFileName(filePath),
                new AudioTranscriptionOptions { ResponseFormat = AudioTranscriptionFormat.Simple },
                cancellationToken).ConfigureAwait(false);

            var transcript = result.Value?.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(transcript))
            {
                return (false, string.Empty, "未能听清内容，请重试。");
            }
            return (true, transcript, null);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Glaux voice transcription failed");
            return (false, string.Empty, $"语音转文字失败：{ex.Message}");
        }
        finally
        {
            try { File.Delete(filePath); } catch { }
        }
    }

    public async Task SpeakReplyAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text) || _chatService == null || _systemAudio is not { IsSupported: true })
            return;

        var config = _configService.Load();
        if (!config.Glaux.VoiceOutputEnabled)
            return;

        try
        {
            var trimmed = text.Trim();
            if (trimmed.Length > 1200) trimmed = trimmed[..1200];
            var (attachment, error) = await _chatService.GenerateAssistantSpeechAsync(trimmed, cancellationToken).ConfigureAwait(false);
            if (attachment == null || string.IsNullOrWhiteSpace(attachment.StoredPath))
            {
                if (!string.IsNullOrWhiteSpace(error))
                    _logger.Debug("Glaux TTS skipped: {Error}", error);
                return;
            }
            await _systemAudio.PlayFileAsync(attachment.StoredPath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Glaux TTS playback failed");
        }
    }

    private static (string BaseUrl, string ApiKey, string Model) ResolveTranscriptionEndpoint(AppConfig config)
    {
        var audio = AudioConfigResolver.Resolve(config);
        if (!string.IsNullOrWhiteSpace(audio.ApiKey) && !string.IsNullOrWhiteSpace(audio.BaseUrl))
        {
            try
            {
                var sdkBase = AudioConfigResolver.GetSdkBaseUrl(audio.BaseUrl);
                return (sdkBase, audio.ApiKey, DefaultSttModel);
            }
            catch { }
        }

        try
        {
            var main = OpenAiModelRuntimeFactory.Resolve(config, AiModelRole.MainConversation);
            if (!string.IsNullOrWhiteSpace(main.ApiKey) && !string.IsNullOrWhiteSpace(main.BaseUrl))
            {
                return (main.BaseUrl.TrimEnd('/'), main.ApiKey, DefaultSttModel);
            }
        }
        catch { }

        return (string.Empty, string.Empty, DefaultSttModel);
    }

    private static ProcessStartInfo? ResolveRecorderStartInfo(string outputPath)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (CommandExists("ffmpeg"))
            {
                return CreateHiddenProcess("ffmpeg", $"-y -f avfoundation -i \":0\" -ac 1 -ar 16000 \"{outputPath}\"");
            }
            if (CommandExists("rec"))
            {
                return CreateHiddenProcess("rec", $"-q -c 1 -r 16000 \"{outputPath}\"");
            }
            return null;
        }

        if (OperatingSystem.IsLinux())
        {
            if (CommandExists("arecord"))
            {
                return CreateHiddenProcess("arecord", $"-q -f S16_LE -c 1 -r 16000 \"{outputPath}\"");
            }
            if (CommandExists("ffmpeg"))
            {
                return CreateHiddenProcess("ffmpeg", $"-y -f pulse -i default -ac 1 -ar 16000 \"{outputPath}\"");
            }
            return null;
        }

        if (OperatingSystem.IsWindows())
        {
            if (CommandExists("ffmpeg"))
            {
                return CreateHiddenProcess("ffmpeg", $"-y -f dshow -i audio=\"default\" -ac 1 -ar 16000 \"{outputPath}\"");
            }
        }

        return null;
    }

    private static ProcessStartInfo CreateHiddenProcess(string fileName, string arguments) => new()
    {
        FileName = fileName,
        Arguments = arguments,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };

    private static bool CommandExists(string command)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return false;
        var sep = OperatingSystem.IsWindows() ? ';' : ':';
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat" } : new[] { string.Empty };
        foreach (var dir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim(), command + ext);
                if (File.Exists(candidate)) return true;
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_recLock)
        {
            if (_recProcess != null)
            {
                try { if (!_recProcess.HasExited) _recProcess.Kill(entireProcessTree: true); } catch { }
                _recProcess.Dispose();
                _recProcess = null;
            }
            if (!string.IsNullOrWhiteSpace(_recFilePath))
            {
                try { File.Delete(_recFilePath); } catch { }
                _recFilePath = null;
            }
        }
    }
}
