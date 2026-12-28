using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models.Skills;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services.Skills;

/// <summary>
/// ClawHub (clawhub.ai) v1 公开只读 API 客户端：浏览、分类筛选、搜索、详情与 ZIP 下载。
/// </summary>
public sealed class ClawHubClient : IClawHubClient, IDisposable
{
    public const string DefaultBaseUrl = "https://clawhub.ai";
    public const long MaxDownloadBytes = 20L * 1024 * 1024;
    private static readonly TimeSpan ListCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DetailCacheTtl = TimeSpan.FromMinutes(10);
    private const int MaxCacheEntries = 100;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, CacheEntry<ClawHubPageResult>> _pageCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CacheEntry<ClawHubSkillDetail>> _detailCache = new(StringComparer.Ordinal);

    public ClawHubClient(ILogger logger, HttpClient? httpClient = null, string? baseUrl = null)
    {
        _logger = logger.ForContext<ClawHubClient>();
        _baseUrl = (baseUrl ?? DefaultBaseUrl).TrimEnd('/');
        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = CreateDefaultHttpClient();
            _ownsHttpClient = true;
        }
    }

    public static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AthenaAgent/1.0");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public async Task<ClawHubPageResult> BrowseSkillsAsync(
        ClawHubSortOrder sort = ClawHubSortOrder.Downloads,
        string? category = null,
        string? cursor = null,
        int limit = 20,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var normalizedLimit = Math.Clamp(limit, 1, 50);
        var normalizedCategory = NormalizeCategory(category);
        var cacheKey = $"browse|{sort.ToApiValue()}|{normalizedCategory ?? ""}|{cursor ?? ""}|{normalizedLimit}";
        if (!forceRefresh && TryGetCached(_pageCache, cacheKey, ListCacheTtl, out var cached))
            return cached;

        var url = new StringBuilder(_baseUrl)
            .Append("/api/v1/skills?sort=").Append(sort.ToApiValue())
            .Append("&limit=").Append(normalizedLimit.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(normalizedCategory))
            url.Append("&category=").Append(Uri.EscapeDataString(normalizedCategory));
        if (!string.IsNullOrWhiteSpace(cursor))
            url.Append("&cursor=").Append(Uri.EscapeDataString(cursor));

        var json = await SendGetStringAsync(url.ToString(), TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        var result = ParseBrowseResponse(json);
        SetCached(_pageCache, cacheKey, result);
        return result;
    }

    public async Task<ClawHubPageResult> SearchSkillsAsync(
        string query,
        string? category = null,
        int limit = 30,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var trimmed = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return await BrowseSkillsAsync(
                ClawHubSortOrder.Downloads,
                category,
                cursor: null,
                limit: limit,
                forceRefresh: forceRefresh,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var normalizedLimit = Math.Clamp(limit, 1, 50);
        var normalizedCategory = NormalizeCategory(category);
        var cacheKey = $"search|{trimmed.ToLowerInvariant()}|{normalizedCategory ?? ""}|{normalizedLimit}";
        if (!forceRefresh && TryGetCached(_pageCache, cacheKey, ListCacheTtl, out var cached))
            return cached;

        var url = $"{_baseUrl}/api/v1/search?q={Uri.EscapeDataString(trimmed)}&limit={normalizedLimit}";
        var json = await SendGetStringAsync(url, TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        var result = ParseSearchResponse(json, normalizedCategory);
        SetCached(_pageCache, cacheKey, result);
        return result;
    }

    public async Task<ClawHubSkillDetail> GetSkillDetailAsync(
        string slug,
        string? ownerHandle = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var cleanSlug = (slug ?? string.Empty).Trim();
        var cleanOwner = string.IsNullOrWhiteSpace(ownerHandle) ? null : ownerHandle.Trim().TrimStart('@');
        if (string.IsNullOrEmpty(cleanSlug))
            throw new ClawHubApiException("INVALID_SLUG", "Skill slug is required.");

        var cacheKey = $"detail|{cleanOwner ?? ""}|{cleanSlug}";
        if (!forceRefresh && TryGetCached(_detailCache, cacheKey, DetailCacheTtl, out var cached))
            return cached;

        var url = new StringBuilder(_baseUrl)
            .Append("/api/v1/skills/").Append(Uri.EscapeDataString(cleanSlug));
        if (!string.IsNullOrEmpty(cleanOwner))
            url.Append("?owner=").Append(Uri.EscapeDataString(cleanOwner));

        var json = await SendGetStringAsync(url.ToString(), TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        var detail = ParseDetailResponse(json, cleanSlug, cleanOwner);
        SetCached(_detailCache, cacheKey, detail);
        return detail;
    }

    public async Task DownloadSkillArchiveAsync(
        string slug,
        string? ownerHandle,
        string? version,
        string destinationZipPath,
        CancellationToken cancellationToken = default)
    {
        var cleanSlug = (slug ?? string.Empty).Trim();
        var cleanOwner = string.IsNullOrWhiteSpace(ownerHandle) ? null : ownerHandle.Trim().TrimStart('@');
        if (string.IsNullOrEmpty(cleanSlug))
            throw new ClawHubApiException("INVALID_SLUG", "Skill slug is required.");

        var url = new StringBuilder(_baseUrl)
            .Append("/api/v1/download?slug=").Append(Uri.EscapeDataString(cleanSlug));
        if (!string.IsNullOrEmpty(cleanOwner))
            url.Append("&owner=").Append(Uri.EscapeDataString(cleanOwner));
        if (!string.IsNullOrWhiteSpace(version))
            url.Append("&version=").Append(Uri.EscapeDataString(version.Trim()));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(60));

        // ClawHub 边缘节点对 HEAD 返回 502，下载必须走 GET。
        using var request = new HttpRequestMessage(HttpMethod.Get, url.ToString());
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/zip"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ClawHubApiException("TIMEOUT", "ClawHub download timed out.");
        }
        catch (HttpRequestException ex)
        {
            throw new ClawHubApiException("NETWORK_ERROR", $"Unable to reach ClawHub: {ex.Message}", innerException: ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await SafeReadBodyPreviewAsync(response, cts.Token).ConfigureAwait(false);
                throw CreateHttpException(response, body);
            }

            if (response.Content.Headers.ContentLength is > MaxDownloadBytes)
            {
                throw new ClawHubApiException("TOO_LARGE", "The Skill archive exceeds the 20 MB size limit.", response.StatusCode);
            }

            var directory = Path.GetDirectoryName(destinationZipPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            await using var source = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            await using var target = File.Create(destinationZipPath);
            var buffer = new byte[16 * 1024];
            long totalRead = 0;
            byte first0 = 0, first1 = 0;
            int headerBytes = 0;

            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token).ConfigureAwait(false);
                if (read <= 0) break;

                if (headerBytes < 2)
                {
                    if (headerBytes == 0)
                    {
                        first0 = buffer[0];
                        headerBytes = 1;
                        if (read > 1)
                        {
                            first1 = buffer[1];
                            headerBytes = 2;
                        }
                    }
                    else
                    {
                        first1 = buffer[0];
                        headerBytes = 2;
                    }
                }

                totalRead += read;
                if (totalRead > MaxDownloadBytes)
                {
                    throw new ClawHubApiException("TOO_LARGE", "The Skill archive exceeds the 20 MB size limit.", response.StatusCode);
                }

                await target.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
            }

            if (totalRead < 4 || first0 != (byte)'P' || first1 != (byte)'K')
            {
                throw new ClawHubApiException("INVALID_ARCHIVE", "ClawHub did not return a valid ZIP archive.", response.StatusCode);
            }
        }
    }

    private async Task<string> SendGetStringAsync(string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ClawHubApiException("TIMEOUT", "Request to ClawHub timed out.");
        }
        catch (HttpRequestException ex)
        {
            throw new ClawHubApiException("NETWORK_ERROR", $"Unable to reach ClawHub: {ex.Message}", innerException: ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw CreateHttpException(response, body);
            }
            return body;
        }
    }

    private ClawHubPageResult ParseBrowseResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var items = new List<ClawHubSkillSummary>();
        if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsEl.EnumerateArray())
            {
                var parsed = ParseBrowseItem(item);
                if (parsed != null) items.Add(parsed);
            }
        }

        var nextCursor = GetString(root, "nextCursor");
        return new ClawHubPageResult
        {
            Items = items,
            NextCursor = string.IsNullOrWhiteSpace(nextCursor) ? null : nextCursor
        };
    }

    private ClawHubSkillSummary? ParseBrowseItem(JsonElement item)
    {
        var slug = GetString(item, "slug");
        if (string.IsNullOrWhiteSpace(slug)) return null;

        var ownerHandle = GetString(item, "ownerHandle") ?? string.Empty;
        var displayName = GetString(item, "displayName") ?? slug;
        var summary = GetString(item, "summary") ?? string.Empty;
        var categories = GetStringList(item, "categories");
        var topics = GetStringList(item, "topics");

        var latestVersion = string.Empty;
        if (item.TryGetProperty("latestVersion", out var lv) && lv.ValueKind == JsonValueKind.Object)
        {
            latestVersion = GetString(lv, "version") ?? string.Empty;
        }
        if (string.IsNullOrWhiteSpace(latestVersion)
            && item.TryGetProperty("tags", out var tagsEl)
            && tagsEl.ValueKind == JsonValueKind.Object)
        {
            latestVersion = GetString(tagsEl, "latest") ?? string.Empty;
        }

        long downloads = 0, installs = 0, stars = 0;
        if (item.TryGetProperty("stats", out var statsEl) && statsEl.ValueKind == JsonValueKind.Object)
        {
            downloads = GetInt64(statsEl, "downloads");
            installs = GetInt64(statsEl, "installs");
            stars = GetInt64(statsEl, "stars");
        }

        var isSuspicious = GetBool(item, "isSuspicious");
        var isMalwareBlocked = GetBool(item, "isMalwareBlocked");
        if (item.TryGetProperty("moderation", out var modEl) && modEl.ValueKind == JsonValueKind.Object)
        {
            isSuspicious = isSuspicious || GetBool(modEl, "isSuspicious");
            isMalwareBlocked = isMalwareBlocked || GetBool(modEl, "isMalwareBlocked");
        }

        return new ClawHubSkillSummary
        {
            OwnerHandle = ownerHandle,
            OwnerDisplayName = ownerHandle,
            IsOfficialPublisher = GetBool(item, "official"),
            Slug = slug,
            DisplayName = displayName,
            Summary = summary,
            Icon = GetString(item, "icon"),
            LatestVersion = latestVersion,
            Categories = categories,
            Topics = topics,
            Downloads = downloads,
            Installs = installs,
            Stars = stars,
            UpdatedAtUtc = GetUnixMsTimestamp(item, "updatedAt") ?? GetUnixMsTimestamp(item, "createdAt"),
            IsSuspicious = isSuspicious,
            IsMalwareBlocked = isMalwareBlocked,
            WebUrl = BuildWebUrl(ownerHandle, slug)
        };
    }

    private ClawHubPageResult ParseSearchResponse(string json, string? categoryFilter)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var items = new List<ClawHubSkillSummary>();
        if (root.TryGetProperty("results", out var resultsEl) && resultsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in resultsEl.EnumerateArray())
            {
                var parsed = ParseSearchItem(entry);
                if (parsed == null) continue;
                if (!string.IsNullOrEmpty(categoryFilter)
                    && !parsed.Categories.Contains(categoryFilter, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }
                items.Add(parsed);
            }
        }

        return new ClawHubPageResult
        {
            Items = items,
            NextCursor = GetString(root, "nextCursor")
        };
    }

    private ClawHubSkillSummary? ParseSearchItem(JsonElement entry)
    {
        var slug = GetString(entry, "slug");
        if (string.IsNullOrWhiteSpace(slug)
            && entry.TryGetProperty("native", out var nativeEl0)
            && nativeEl0.ValueKind == JsonValueKind.Object
            && nativeEl0.TryGetProperty("skill", out var skillEl0)
            && skillEl0.ValueKind == JsonValueKind.Object)
        {
            slug = GetString(skillEl0, "slug");
        }
        if (string.IsNullOrWhiteSpace(slug)) return null;

        var ownerHandle = GetString(entry, "ownerHandle") ?? string.Empty;
        var ownerDisplayName = ownerHandle;
        var isOfficial = GetBool(entry, "official");

        if (entry.TryGetProperty("publisher", out var pubEl) && pubEl.ValueKind == JsonValueKind.Object)
        {
            if (string.IsNullOrWhiteSpace(ownerHandle))
                ownerHandle = GetString(pubEl, "handle") ?? string.Empty;
            ownerDisplayName = GetString(pubEl, "displayName") ?? ownerDisplayName;
            isOfficial = isOfficial || GetBool(pubEl, "official");
        }

        long downloads = GetInt64(entry, "downloads");
        long installs = 0;
        long stars = 0;
        var isSuspicious = false;
        var isMalwareBlocked = false;
        var topics = Array.Empty<string>() as IReadOnlyList<string>;
        var summary = GetString(entry, "summary") ?? string.Empty;
        var displayName = GetString(entry, "displayName") ?? slug;
        var version = GetString(entry, "version") ?? string.Empty;

        if (entry.TryGetProperty("native", out var nativeEl) && nativeEl.ValueKind == JsonValueKind.Object)
        {
            if (nativeEl.TryGetProperty("owner", out var nativeOwner) && nativeOwner.ValueKind == JsonValueKind.Object)
            {
                if (string.IsNullOrWhiteSpace(ownerHandle))
                    ownerHandle = GetString(nativeOwner, "handle") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(ownerDisplayName))
                    ownerDisplayName = GetString(nativeOwner, "displayName") ?? ownerHandle;
                isOfficial = isOfficial || GetBool(nativeOwner, "official");
            }

            if (nativeEl.TryGetProperty("skill", out var nativeSkill) && nativeSkill.ValueKind == JsonValueKind.Object)
            {
                if (string.IsNullOrWhiteSpace(summary))
                    summary = GetString(nativeSkill, "summary") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(displayName))
                    displayName = GetString(nativeSkill, "displayName") ?? slug;
                isSuspicious = isSuspicious || GetBool(nativeSkill, "isSuspicious");
                isMalwareBlocked = isMalwareBlocked || GetBool(nativeSkill, "isMalwareBlocked");
                topics = GetStringList(nativeSkill, "topics");
                if (nativeSkill.TryGetProperty("stats", out var statsEl) && statsEl.ValueKind == JsonValueKind.Object)
                {
                    if (downloads == 0) downloads = GetInt64(statsEl, "downloads");
                    installs = GetInt64(statsEl, "installs");
                    stars = GetInt64(statsEl, "stars");
                }
            }

            if (string.IsNullOrWhiteSpace(version)
                && nativeEl.TryGetProperty("version", out var nativeVer)
                && nativeVer.ValueKind == JsonValueKind.Object)
            {
                version = GetString(nativeVer, "version") ?? string.Empty;
            }
        }

        if (entry.TryGetProperty("trust", out var trustEl) && trustEl.ValueKind == JsonValueKind.Object)
        {
            var verdict = GetString(trustEl, "clawHubVerdict");
            if (string.Equals(verdict, "malicious", StringComparison.OrdinalIgnoreCase)
                || string.Equals(verdict, "blocked", StringComparison.OrdinalIgnoreCase))
            {
                isMalwareBlocked = true;
            }
            var installability = GetString(trustEl, "installability");
            if (string.Equals(installability, "blocked", StringComparison.OrdinalIgnoreCase))
            {
                isMalwareBlocked = true;
            }
        }

        var canonicalUrl = GetString(entry, "canonicalUrl");
        var webUrl = !string.IsNullOrWhiteSpace(canonicalUrl)
            ? (canonicalUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? canonicalUrl : $"{_baseUrl}{canonicalUrl}")
            : BuildWebUrl(ownerHandle, slug);

        return new ClawHubSkillSummary
        {
            OwnerHandle = ownerHandle,
            OwnerDisplayName = string.IsNullOrWhiteSpace(ownerDisplayName) ? ownerHandle : ownerDisplayName,
            IsOfficialPublisher = isOfficial,
            Slug = slug,
            DisplayName = displayName,
            Summary = summary,
            Icon = GetString(entry, "icon"),
            LatestVersion = version,
            Categories = GetStringList(entry, "categories"),
            Topics = topics,
            Downloads = downloads,
            Installs = installs,
            Stars = stars,
            UpdatedAtUtc = GetUnixMsTimestamp(entry, "updatedAt"),
            IsSuspicious = isSuspicious,
            IsMalwareBlocked = isMalwareBlocked,
            WebUrl = webUrl
        };
    }

    private ClawHubSkillDetail ParseDetailResponse(string json, string fallbackSlug, string? fallbackOwner)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var skillEl = root.TryGetProperty("skill", out var s) && s.ValueKind == JsonValueKind.Object ? s : root;

        var slug = GetString(skillEl, "slug") ?? fallbackSlug;
        var ownerHandle = fallbackOwner ?? string.Empty;
        var ownerDisplayName = ownerHandle;
        var isOfficial = false;
        if (root.TryGetProperty("owner", out var ownerEl) && ownerEl.ValueKind == JsonValueKind.Object)
        {
            ownerHandle = GetString(ownerEl, "handle") ?? ownerHandle;
            ownerDisplayName = GetString(ownerEl, "displayName") ?? ownerHandle;
            isOfficial = GetBool(ownerEl, "official");
        }

        var latestVersion = string.Empty;
        var changelog = string.Empty;
        string? license = null;
        if (root.TryGetProperty("latestVersion", out var lv) && lv.ValueKind == JsonValueKind.Object)
        {
            latestVersion = GetString(lv, "version") ?? string.Empty;
            changelog = GetString(lv, "changelog") ?? string.Empty;
            license = GetString(lv, "license");
        }

        long downloads = 0, installs = 0, stars = 0;
        if (skillEl.TryGetProperty("stats", out var statsEl) && statsEl.ValueKind == JsonValueKind.Object)
        {
            downloads = GetInt64(statsEl, "downloads");
            installs = GetInt64(statsEl, "installs");
            stars = GetInt64(statsEl, "stars");
        }

        var setupEnvVars = new List<string>();
        if (root.TryGetProperty("metadata", out var metaEl) && metaEl.ValueKind == JsonValueKind.Object)
        {
            if (metaEl.TryGetProperty("setup", out var setupEl) && setupEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in setupEl.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object)
                    {
                        var key = GetString(entry, "key");
                        if (!string.IsNullOrWhiteSpace(key)) setupEnvVars.Add(key);
                    }
                }
            }
        }

        var isSuspicious = false;
        var isMalwareBlocked = false;
        string? moderationVerdict = null;
        string? moderationSummary = null;
        if (root.TryGetProperty("moderation", out var modEl) && modEl.ValueKind == JsonValueKind.Object)
        {
            isSuspicious = GetBool(modEl, "isSuspicious");
            isMalwareBlocked = GetBool(modEl, "isMalwareBlocked");
            moderationVerdict = GetString(modEl, "verdict");
            moderationSummary = GetString(modEl, "summary");
        }

        var skillMarkdown = GetString(skillEl, "description") ?? string.Empty;
        var bodyMarkdown = StripYamlFrontmatter(skillMarkdown);
        var summaryText = GetString(skillEl, "summary") ?? string.Empty;

        var summary = new ClawHubSkillSummary
        {
            OwnerHandle = ownerHandle,
            OwnerDisplayName = string.IsNullOrWhiteSpace(ownerDisplayName) ? ownerHandle : ownerDisplayName,
            IsOfficialPublisher = isOfficial,
            Slug = slug,
            DisplayName = GetString(skillEl, "displayName") ?? slug,
            Summary = summaryText,
            Icon = GetString(skillEl, "icon"),
            LatestVersion = latestVersion,
            Categories = GetStringList(skillEl, "categories"),
            Topics = GetStringList(skillEl, "topics"),
            Downloads = downloads,
            Installs = installs,
            Stars = stars,
            UpdatedAtUtc = GetUnixMsTimestamp(skillEl, "updatedAt") ?? GetUnixMsTimestamp(skillEl, "createdAt"),
            IsSuspicious = isSuspicious,
            IsMalwareBlocked = isMalwareBlocked,
            WebUrl = BuildWebUrl(ownerHandle, slug)
        };

        return new ClawHubSkillDetail
        {
            Summary = summary,
            SkillMarkdown = skillMarkdown,
            BodyMarkdown = string.IsNullOrWhiteSpace(bodyMarkdown) ? summaryText : bodyMarkdown,
            Changelog = changelog,
            License = license,
            DeclaredSetupEnvVars = setupEnvVars,
            ModerationVerdict = moderationVerdict,
            ModerationSummary = moderationSummary
        };
    }

    internal static string StripYamlFrontmatter(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return string.Empty;
        var normalized = content.TrimStart('\uFEFF');
        using var reader = new StringReader(normalized);
        if (!string.Equals(reader.ReadLine()?.Trim(), "---", StringComparison.Ordinal))
            return normalized.Trim();

        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Trim() == "---")
                return reader.ReadToEnd().Trim();
        }
        return normalized.Trim();
    }

    private string BuildWebUrl(string ownerHandle, string slug)
        => string.IsNullOrWhiteSpace(ownerHandle)
            ? $"{_baseUrl}/skills/{Uri.EscapeDataString(slug)}"
            : $"{_baseUrl}/{Uri.EscapeDataString(ownerHandle)}/skills/{Uri.EscapeDataString(slug)}";

    private static string? NormalizeCategory(string? category)
    {
        var clean = category?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(clean) || clean == "all" ? null : clean;
    }

    private static ClawHubApiException CreateHttpException(HttpResponseMessage response, string body)
    {
        TimeSpan? retryAfter = null;
        if (response.Headers.RetryAfter?.Delta is { } delta)
            retryAfter = delta;
        else if (response.Headers.TryGetValues("RateLimit-Reset", out var values)
                 && int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
                 && seconds > 0)
            retryAfter = TimeSpan.FromSeconds(seconds);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return new ClawHubApiException("RATE_LIMITED", "ClawHub rate limit exceeded. Please try again shortly.", response.StatusCode, retryAfter);
        }
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return new ClawHubApiException("AMBIGUOUS_SLUG", "Multiple Skills share this slug on ClawHub; specify the author.", response.StatusCode);
        }
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new ClawHubApiException("NOT_FOUND", "Skill was not found on ClawHub.", response.StatusCode);
        }

        var snippet = string.IsNullOrWhiteSpace(body)
            ? $"HTTP {(int)response.StatusCode}"
            : body.Length <= 240 ? body.Trim() : body[..240].Trim() + "…";
        return new ClawHubApiException("HTTP_ERROR", $"ClawHub returned {(int)response.StatusCode}: {snippet}", response.StatusCode, retryAfter);
    }

    private static async Task<string> SafeReadBodyPreviewAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool TryGetCached<T>(
        ConcurrentDictionary<string, CacheEntry<T>> cache,
        string key,
        TimeSpan ttl,
        out T value)
    {
        if (cache.TryGetValue(key, out var entry) && DateTimeOffset.UtcNow - entry.CreatedAtUtc <= ttl)
        {
            value = entry.Value;
            return true;
        }
        value = default!;
        return false;
    }

    private static void SetCached<T>(ConcurrentDictionary<string, CacheEntry<T>> cache, string key, T value)
    {
        if (cache.Count >= MaxCacheEntries)
        {
            cache.Clear();
        }
        cache[key] = new CacheEntry<T>(value, DateTimeOffset.UtcNow);
    }

    private static string? GetString(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool GetBool(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.True;

    private static long GetInt64(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var val)) return val;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var dbl)) return (long)dbl;
        return 0;
    }

    private static DateTimeOffset? GetUnixMsTimestamp(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var ms) && ms > 0)
        {
            try { return DateTimeOffset.FromUnixTimeMilliseconds((long)ms); }
            catch { return null; }
        }
        return null;
    }

    private static IReadOnlyList<string> GetStringList(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el) || el.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var value = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(value)) list.Add(value);
            }
        }
        return list;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    private sealed record CacheEntry<T>(T Value, DateTimeOffset CreatedAtUtc);
}
