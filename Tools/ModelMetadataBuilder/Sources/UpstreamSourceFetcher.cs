using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.ModelMetadataBuilder.Sources;

internal static class UpstreamSourceFetcher
{
    public const string ModelsDevUrl = "https://models.dev/api.json";
    public const string OpenRouterSupplementUrl = "https://openrouter.ai/api/v1/models?output_modalities=text";

    private static readonly HttpClient HttpClient = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AthenaModelMetadataBuilder/2.0");
        return client;
    }

    public static async Task<JsonDocument> FetchJsonAsync(
        string url,
        string? cacheFilePath,
        bool refreshCache,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(cacheFilePath) && !refreshCache && File.Exists(cacheFilePath))
        {
            Console.WriteLine($"[cache] Loading {cacheFilePath}");
            var cached = await File.ReadAllTextAsync(cacheFilePath, cancellationToken).ConfigureAwait(false);
            return JsonDocument.Parse(cached);
        }

        Console.WriteLine($"[fetch] GET {url}");
        using var response = await HttpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(cacheFilePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(cacheFilePath))!);
            await File.WriteAllTextAsync(cacheFilePath, payload, cancellationToken).ConfigureAwait(false);
            Console.WriteLine($"[cache] Saved {cacheFilePath} ({payload.Length:N0} chars)");
        }

        return JsonDocument.Parse(payload);
    }
}
