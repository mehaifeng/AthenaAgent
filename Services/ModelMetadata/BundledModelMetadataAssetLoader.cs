using Athena.UI.Models;
using Avalonia.Platform;
using Serilog;
using System;

namespace Athena.UI.Services.ModelMetadata;

/// <summary>从 Avalonia 打包资源加载随包内置模型元数据目录。</summary>
public static class BundledModelMetadataAssetLoader
{
    public static readonly Uri CatalogUri = new("avares://Athena.UI/Assets/ModelMetadata/model-catalog.json");

    public static BundledModelMetadataCatalog Load(ILogger? logger = null)
    {
        try
        {
            using var stream = AssetLoader.Open(CatalogUri);
            var snapshot = BundledModelMetadataCatalog.LoadFromStream(stream, logger);
            return new BundledModelMetadataCatalog(snapshot);
        }
        catch (Exception ex)
        {
            logger?.Error(ex, "Failed to load bundled model metadata catalog from {Uri}; falling back to empty snapshot.", CatalogUri);
            return new BundledModelMetadataCatalog(ModelCatalogSnapshot.Empty);
        }
    }
}
