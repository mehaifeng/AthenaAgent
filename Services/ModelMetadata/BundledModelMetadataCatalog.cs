using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Athena.UI.Services.ModelMetadata;

/// <summary>
/// 随应用内置的只读本地模型元数据目录（纯 .NET，零 UI 依赖，供应用本体、测试与构建工具共用）。
/// </summary>
public sealed class BundledModelMetadataCatalog : IModelMetadataCatalog
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static readonly JsonSerializerOptions CanonicalHashJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public BundledModelMetadataCatalog(ModelCatalogSnapshot snapshot)
    {
        Current = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
    }

    public ModelCatalogSnapshot Current { get; }

    public static BundledModelMetadataCatalog FromSnapshot(ModelCatalogSnapshot snapshot) => new(snapshot);

    public static ModelCatalogSnapshot LoadFromFile(string path, ILogger? logger = null)
    {
        using var stream = File.OpenRead(path);
        return LoadFromStream(stream, logger);
    }

    public static ModelCatalogSnapshot LoadFromStream(Stream stream, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var snapshot = JsonSerializer.Deserialize<ModelCatalogSnapshot>(stream, JsonOptions)
            ?? throw new InvalidDataException("Model catalog JSON deserialized to null.");
        ValidateSnapshot(snapshot);
        logger?.Information(
            "Loaded bundled model metadata catalog: version={Version}, models={Count}, hash={Hash}",
            snapshot.CatalogVersion,
            snapshot.Models.Count,
            snapshot.ContentHash.Length > 12 ? snapshot.ContentHash[..12] : snapshot.ContentHash);
        return snapshot;
    }

    public static void ValidateSnapshot(ModelCatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.SchemaVersion != ModelCatalogSnapshot.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported model catalog schema version {snapshot.SchemaVersion} (expected {ModelCatalogSnapshot.CurrentSchemaVersion}).");
        }

        if (string.IsNullOrWhiteSpace(snapshot.CatalogVersion))
        {
            throw new InvalidDataException("Model catalog version is empty.");
        }

        if (snapshot.Models is not { Count: > 0 })
        {
            throw new InvalidDataException("Model catalog contains no models.");
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in snapshot.Models)
        {
            if (string.IsNullOrWhiteSpace(model.Id))
                throw new InvalidDataException("Model catalog contains an entry with empty id.");
            if (!seenIds.Add(model.Id))
                throw new InvalidDataException($"Model catalog contains duplicate id: {model.Id}");
            if (model.ContextLength is < 1024)
                throw new InvalidDataException($"Model '{model.Id}' has invalid contextLength: {model.ContextLength}.");
            if (model.MaxOutputTokens is <= 0)
                throw new InvalidDataException($"Model '{model.Id}' has invalid maxOutputTokens: {model.MaxOutputTokens}.");
            if (model.ContextLength.HasValue && model.MaxOutputTokens.HasValue && model.MaxOutputTokens > model.ContextLength)
                throw new InvalidDataException($"Model '{model.Id}' maxOutputTokens ({model.MaxOutputTokens}) exceeds contextLength ({model.ContextLength}).");
        }

        var expectedHash = ComputeContentHash(snapshot.Models);
        if (!string.Equals(expectedHash, snapshot.ContentHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Model catalog content hash mismatch (declared={snapshot.ContentHash}, computed={expectedHash}).");
        }
    }

    public static string ComputeContentHash(IReadOnlyList<CatalogModelMetadata> models)
    {
        var json = JsonSerializer.Serialize(models, CanonicalHashJsonOptions);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
    }
}
