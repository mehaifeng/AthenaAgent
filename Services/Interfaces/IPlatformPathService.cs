using System.IO;

namespace Athena.UI.Services.Interfaces;

/// <summary>
/// 平台路径服务接口，用于获取不同平台的数据存储路径
/// </summary>
public interface IPlatformPathService
{
    /// <summary>
    /// 获取应用数据目录
    /// </summary>
    string GetAppDataDirectory();

    /// <summary>
    /// 获取配置文件路径
    /// </summary>
    string GetConfigFilePath();

    /// <summary>
    /// 获取日志目录
    /// </summary>
    string GetLogDirectory();

    /// <summary>
    /// 获取知识库目录
    /// </summary>
    string GetKnowledgeBaseDirectory();

    /// <summary>
    /// 获取对话历史目录
    /// </summary>
    string GetHistoryDirectory();

    /// <summary>
    /// 获取待处理归档目录
    /// </summary>
    string GetPendingArchiveDirectory();

    /// <summary>
    /// 获取附件目录
    /// </summary>
    string GetAttachmentDirectory();

    /// <summary>
    /// 获取图像生成会话目录
    /// </summary>
    string GetImageGenerationSessionDirectory();

    /// <summary>
    /// 获取 cron 定时任务存储文件路径
    /// </summary>
    string GetCronTasksFilePath();

    /// <summary>
    /// 获取已废弃的旧任务调度文件路径。仅用于启动时删除遗留文件，绝不读取其内容。
    /// </summary>
    string GetLegacyScheduledTasksFilePath();

    /// <summary>
    /// 获取向量数据库文件路径
    /// </summary>
    string GetVectorStoreFilePath();

    /// <summary>
    /// 获取工作区配置存储目录
    /// </summary>
    string GetWorkspacesDirectory();

    /// <summary>获取虚拟宠物养成存档路径。</summary>
    string GetPetProfileFilePath() => Path.Combine(GetAppDataDirectory(), "pet_profile.json");

    /// <summary>获取模型元数据与目录缓存的根目录。</summary>
    string GetModelMetadataDirectory() => Path.Combine(GetAppDataDirectory(), "ModelMetadata");

    /// <summary>已废弃的校准数据文件。估算器已删除，启动时清掉遗留文件；这里只给出路径。</summary>
    string GetLegacyTokenCalibrationFilePath() => Path.Combine(GetModelMetadataDirectory(), "token-calibration.json");

    /// <summary>
    /// 请求指纹的 HMAC 密钥。文件名沿用旧名 <c>token-calibration.key</c>：已落盘的用量锚点里的指纹
    /// 是用它算的，改名等于让所有历史测量一次性失配。
    /// </summary>
    string GetRequestFingerprintKeyPath() => Path.Combine(GetModelMetadataDirectory(), "token-calibration.key");

    /// <summary>
    /// 获取指定工作区的知识文件目录
    /// </summary>
    string GetWorkspaceKnowledgeDirectory(string workspaceId);

    /// <summary>获取 Glaux 专属持久化目录（<c>AthenaData/Glaux</c>）。</summary>
    string GetGlauxDirectory() => Path.Combine(GetAppDataDirectory(), "Glaux");

    /// <summary>获取 Glaux 独立 SQLite 数据库路径（<c>AthenaData/Glaux/glaux.db</c>）。</summary>
    string GetGlauxDatabaseFilePath() => Path.Combine(GetGlauxDirectory(), "glaux.db");

    /// <summary>获取 Glaux 回收站附属文件快照目录。</summary>
    string GetGlauxRecycleArtifactsDirectory() => Path.Combine(GetGlauxDirectory(), "RecycleBin");
}
