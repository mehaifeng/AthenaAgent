using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models.Skills;

namespace Athena.UI.Services.Interfaces;

public interface IClawHubClient
{
    Task<ClawHubPageResult> BrowseSkillsAsync(
        ClawHubSortOrder sort = ClawHubSortOrder.Downloads,
        string? category = null,
        string? cursor = null,
        int limit = 20,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    Task<ClawHubPageResult> SearchSkillsAsync(
        string query,
        string? category = null,
        int limit = 30,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    Task<ClawHubSkillDetail> GetSkillDetailAsync(
        string slug,
        string? ownerHandle = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    Task DownloadSkillArchiveAsync(
        string slug,
        string? ownerHandle,
        string? version,
        string destinationZipPath,
        CancellationToken cancellationToken = default);
}

public sealed class ClawHubApiException : Exception
{
    public ClawHubApiException(
        string errorCode,
        string message,
        HttpStatusCode? statusCode = null,
        TimeSpan? retryAfter = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    public string ErrorCode { get; }
    public HttpStatusCode? StatusCode { get; }
    public TimeSpan? RetryAfter { get; }
}
