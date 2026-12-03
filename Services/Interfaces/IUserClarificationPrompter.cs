using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

/// <summary>
/// 结构化需求澄清交互前端抽象。服务层只依赖此接口，不接触任何 ViewModel 或 Avalonia 类型。
/// </summary>
public interface IUserClarificationPrompter
{
    Task<UserClarificationResponse> PromptAsync(
        UserClarificationRequest request,
        CancellationToken cancellationToken);
}
