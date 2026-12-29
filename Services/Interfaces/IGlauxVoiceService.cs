using System;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.Interfaces;

/// <summary>Glaux 语音输入服务（本机命令行录音 + OpenAI 兼容语音转文字）。</summary>
public interface IGlauxVoiceService : IDisposable
{
    bool IsRecording { get; }

    /// <summary>开始通过本机系统录音工具录制短语音（不引入重型音频原生库）。</summary>
    Task<(bool Started, string? Error)> StartRecordingAsync(CancellationToken cancellationToken = default);

    /// <summary>停止录音并将录得的音频送往 OpenAI 兼容转写端点转为文本。</summary>
    Task<(bool Succeeded, string Transcript, string? Error)> StopAndTranscribeAsync(CancellationToken cancellationToken = default);
}
