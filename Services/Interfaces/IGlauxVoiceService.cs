using System;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.Interfaces;

/// <summary>Glaux 语音输入（麦克风录音 + 语音转文字）与轻声语音输出服务。</summary>
public interface IGlauxVoiceService : IDisposable
{
    bool IsRecording { get; }

    /// <summary>开始通过本机系统录音工具录制短语音（不引入重型音频原生库）。</summary>
    Task<(bool Started, string? Error)> StartRecordingAsync(CancellationToken cancellationToken = default);

    /// <summary>停止录音并将录得的音频送往 OpenAI 兼容转写端点转为文本。</summary>
    Task<(bool Succeeded, string Transcript, string? Error)> StopAndTranscribeAsync(CancellationToken cancellationToken = default);

    /// <summary>复用现有 TTS 与系统音频播放管线朗读 Glaux 回复。</summary>
    Task SpeakReplyAsync(string text, CancellationToken cancellationToken = default);
}
