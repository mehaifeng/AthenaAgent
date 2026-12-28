using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

/// <summary>随应用内置的只读模型元数据目录。</summary>
public interface IModelMetadataCatalog
{
    ModelCatalogSnapshot Current { get; }
}
