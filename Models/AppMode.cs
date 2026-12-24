using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Athena.UI.Models;

/// <summary>
/// 应用运行模式：
/// - <see cref="Ergasterion"/>：工坊模式（围绕工作区项目深耕与审阅构建）
/// - <see cref="Peripatos"/>：漫游模式（会话中心化、动态上下文追加、跨模式只读洞察与自我演化）
/// - <see cref="Polis"/>：城邦模式（完全独立于工作区与会话的 3D AI 原生古希腊城邦游戏）
/// 注：会话数据库中的 <c>SessionMode</c> 仅限 <see cref="Ergasterion"/> 与 <see cref="Peripatos"/>。
/// </summary>
public enum AppMode
{
    Ergasterion = 0,
    Peripatos = 1,
    Polis = 2
}

/// <summary>漫游/会话级动态挂载上下文的种类。</summary>
public enum SessionContextMountKind
{
    Directory = 0,
    File = 1,
    KnowledgeTopic = 2,
    McpResource = 3
}

/// <summary>
/// 绑定在单条会话上的动态上下文挂载项（可随会话持久化与恢复，随时追加或卸载）。
/// </summary>
public sealed record SessionContextMount(
    string Id,
    SessionContextMountKind Kind,
    string Label,
    string TargetPathOrUri,
    string? SecondaryKey = null,
    DateTimeOffset MountedAtUtc = default);

/// <summary>
/// 会话级锁定的个人画像基线（AthenaData/KnowledgeBase/UserProfile.md）与最近投递哈希。
/// 锁定后本会话的顶部 SystemChatMessage 保持恒定以保护 KV Prefix Cache；中途更新改由新回合消息尾增量投递。
/// </summary>
public sealed record SessionUserProfileState(
    string? PinnedContent,
    string LastDeliveredHash);

public static class AppModeExtensions
{
    public const string ErgasterionKey = "ergasterion";
    public const string PeripatosKey = "peripatos";
    public const string PolisKey = "polis";

    public static bool IsConversationMode(this AppMode mode)
        => mode is AppMode.Ergasterion or AppMode.Peripatos;

    /// <summary>
    /// 统一解析会话的有效所属模式：
    /// 若显式落盘了 <paramref name="explicitMode"/>（且为会话模式）则直接使用；
    /// 否则按升级迁移规则将老版本无工作区会话归入 <see cref="AppMode.Peripatos"/>，有工作区会话归入 <see cref="AppMode.Ergasterion"/>。
    /// </summary>
    public static AppMode ResolveEffectiveSessionMode(AppMode? explicitMode, string? workspaceId)
        => explicitMode is AppMode.Peripatos or AppMode.Ergasterion
            ? explicitMode.Value
            : (string.IsNullOrWhiteSpace(workspaceId) ? AppMode.Peripatos : AppMode.Ergasterion);

    public static string ToStorageValue(this AppMode mode) => mode switch
    {
        AppMode.Peripatos => PeripatosKey,
        AppMode.Polis => PolisKey,
        _ => ErgasterionKey
    };

    public static bool TryParseStorageValue(string? value, out AppMode mode)
    {
        if (string.Equals(value?.Trim(), PeripatosKey, StringComparison.OrdinalIgnoreCase))
        {
            mode = AppMode.Peripatos;
            return true;
        }
        if (string.Equals(value?.Trim(), ErgasterionKey, StringComparison.OrdinalIgnoreCase))
        {
            mode = AppMode.Ergasterion;
            return true;
        }
        if (string.Equals(value?.Trim(), PolisKey, StringComparison.OrdinalIgnoreCase))
        {
            mode = AppMode.Polis;
            return true;
        }
        mode = AppMode.Ergasterion;
        return false;
    }

    public static string GetDisplayName(this AppMode mode) => mode switch
    {
        AppMode.Peripatos => "Peripatos",
        AppMode.Polis => "Polis",
        _ => "Ergasterion"
    };

    /// <summary>计算挂载集合的确定性摘要，用于判断自上次投递后是否发生增删变更。</summary>
    public static string ComputeMountDigest(IReadOnlyList<SessionContextMount>? mounts)
    {
        if (mounts == null || mounts.Count == 0) return string.Empty;
        var ordered = mounts
            .OrderBy(m => (int)m.Kind)
            .ThenBy(m => m.TargetPathOrUri, StringComparer.Ordinal)
            .ThenBy(m => m.SecondaryKey ?? string.Empty, StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var m in ordered)
        {
            sb.Append((int)m.Kind).Append('\u001f')
              .Append(m.TargetPathOrUri).Append('\u001f')
              .Append(m.SecondaryKey ?? string.Empty).Append('\u001e');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }
}
