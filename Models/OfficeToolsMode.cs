namespace Athena.UI.Models;

/// <summary>
/// Office（OOXML）工具集（xlsx 6 + docx 5 + pptx 4）的启用策略。
/// 现统一归入延迟工具目录（通过 <c>search_tools</c> / <c>get_tool_schema</c> / <c>invoke_tool</c> 按需使用），
/// 不再向主对话静态工具前缀整包注入 15 个 Schema。
///
/// 追加新档位必须放在末尾：配置按枚举数字序列化，保留历史枚举值以兼容旧 config.json。
/// </summary>
public enum OfficeToolsMode
{
    /// <summary>默认：启用并通过统一工具目录按需发现与调用（零静态前缀税、零跨轮缓存抖动）。</summary>
    Auto,

    /// <summary>历史兼容档位：与 <see cref="Auto"/> 一致，均在统一目录中可用。</summary>
    Always,

    /// <summary>完全停用：从统一目录与执行入口一并隐藏和拦截。</summary>
    Off
}
