using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.Interfaces;

/// <summary>
/// 漫游模式（Peripatos）个人画像单文件服务：管理 <c>AthenaData/KnowledgeBase/UserProfile.md</c>，
/// 为会话提供有字符预算上限的静态基线、变更哈希检测与自动压缩护栏。
/// </summary>
public interface IUserProfileService
{
    string ProfileFilePath { get; }

    /// <summary>确保 UserProfile.md 存在（首次启用写入清晰可编辑的结构化模板）。</summary>
    void EnsureProfileFileExists();

    /// <summary>按字符预算读取个人画像正文；预算 ≤ 0 或仅为空模板时返回 null。</summary>
    string? BuildUserProfileContext(int charBudget);

    /// <summary>计算当前个人画像内容哈希，用于检测会话中途变更并触发尾部增量投递。</summary>
    string ComputeContentHash(string? content);

    /// <summary>判断目标路径是否为受系统托管的 UserProfile.md。</summary>
    bool IsUserProfileFile(string fullPath);

    /// <summary>当 UserProfile.md 超过预算上限时调用维护模型无损压缩并原子落盘。</summary>
    Task EnforceBudgetAsync(string fullPath, CancellationToken cancellationToken = default);
}
