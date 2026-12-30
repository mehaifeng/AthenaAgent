using System.Threading.Tasks;
using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

/// <summary>
/// 会话级界面存档存储：按 conversationId 持久化每个会话的右侧工作栏标签与左右侧边栏布局/尺寸，
/// 切换会话如同切换一套独立存档，重启后可按原样恢复。
/// </summary>
public interface ISessionUiStateStore
{
    SessionUiStateSnapshot? Load(string? conversationId);
    void Save(SessionUiStateSnapshot snapshot);
    Task SaveAsync(SessionUiStateSnapshot snapshot);
    void Delete(string? conversationId);
}
