namespace Athena.UI.Models;

/// <summary>
/// 工具调用产出的纯内存视觉载荷（例如 <c>read_system_file</c> 读取本地图片）。
/// 绝不序列化进 <c>ToolChatMessage.Content</c> 或 <c>conversations.db</c>，
/// 仅由 <c>AgentLoopEngine</c> 在当轮工具回填后以双协议兼容的瞬态图像输入或
/// <c>ImageRecognition</c> 降级文本注入下一轮模型请求。
/// </summary>
public sealed record ToolVisualOutput(
    string Path,
    string Label,
    string MimeType,
    byte[] ImageBytes,
    int Width,
    int Height,
    int OriginalWidth,
    int OriginalHeight);
