using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.ComputerUse;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services;

/// <summary>
/// Multi-source application updater.
/// Checks the Mainland-China direct static mirror first (ECDSA P-256 signed manifest over HTTP/HTTPS),
/// automatically falls back to GitHub Releases when unreachable, and supports incremental app-only
/// updates whenever the installed CEF BrowserRuntime stamp already matches the target release.
/// </summary>
public sealed class AppUpdateService : IUpdateService, IDisposable
{
    public const string DefaultPrimaryManifestUrl = "http://118.195.201.32/athena-releases/latest/update-manifest.json";
    public const string DefaultGitHubLatestReleaseApiUrl = "https://api.github.com/repos/mehaifeng/AthenaAgent/releases/latest";
    private const string DefaultGitHubReleaseDownloadBaseUrl = "https://github.com/mehaifeng/AthenaAgent/releases/download/";
    private const string ManifestAssetName = "update-manifest.json";
    private const string ManifestSignatureAssetName = "update-manifest.json.sig";
    private const string CustomFeedEnvVar = "ATHENA_UPDATE_FEED_URL";
    private const int MaxDownloadAttempts = 3;
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DownloadReadIdleTimeout = TimeSpan.FromSeconds(45);

    /// <summary>
    /// ECDSA P-256 (prime256v1) SPKI public key matching the GitHub Actions signing secret
    /// (<c>ATHENA_UPDATE_SIGNING_KEY</c>). Used to verify <c>update-manifest.json.sig</c> so
    /// direct HTTP mirrors cannot be tampered with in transit.
    /// </summary>
    public const string DefaultManifestSigningPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE2BdSAo5QuDY8dNC4BuWImnNcMLxP
        ub/3z572EP6nYE5RGTLpqMwz3wzJyDYi0H8otY3YnThtIVotECUQzrMXbw==
        -----END PUBLIC KEY-----
        """;

    private readonly ILogger _logger;
    private readonly HttpClient _metadataClient;
    private readonly HttpClient _downloadClient;
    private readonly string? _primaryManifestUrl;
    private readonly string? _githubLatestReleaseApiUrl;
    private readonly string _githubDownloadBaseUrl;
    private readonly string _publicSigningKeyPem;
    private readonly string? _installDirectoryOverride;
    private readonly string? _currentVersionOverride;
    private readonly string? _packageKeyOverride;
    private readonly Func<string, bool> _browserRuntimeValidator;
    private readonly bool _launchUpdaterProcess;

    internal string? LastPreparedSessionPath { get; private set; }

    public AppUpdateService(ILogger logger)
        : this(
            logger,
            primaryManifestUrl: ResolvePrimaryManifestUrl(),
            githubLatestReleaseApiUrl: DefaultGitHubLatestReleaseApiUrl)
    {
    }

    internal AppUpdateService(
        ILogger logger,
        string? primaryManifestUrl,
        string? githubLatestReleaseApiUrl,
        string? publicSigningKeyPem = null,
        string? installDirectoryOverride = null,
        string? currentVersionOverride = null,
        string? packageKeyOverride = null,
        Func<string, bool>? browserRuntimeValidator = null,
        HttpMessageHandler? httpHandler = null,
        bool launchUpdaterProcess = true,
        string? githubDownloadBaseUrl = null)
    {
        _logger = logger.ForContext<AppUpdateService>();
        _primaryManifestUrl = string.IsNullOrWhiteSpace(primaryManifestUrl) ? null : primaryManifestUrl.Trim();
        _githubLatestReleaseApiUrl = string.IsNullOrWhiteSpace(githubLatestReleaseApiUrl) ? null : githubLatestReleaseApiUrl.Trim();
        _githubDownloadBaseUrl = string.IsNullOrWhiteSpace(githubDownloadBaseUrl)
            ? DefaultGitHubReleaseDownloadBaseUrl
            : githubDownloadBaseUrl.TrimEnd('/') + "/";
        _publicSigningKeyPem = string.IsNullOrWhiteSpace(publicSigningKeyPem)
            ? DefaultManifestSigningPublicKeyPem
            : publicSigningKeyPem;
        _installDirectoryOverride = installDirectoryOverride;
        _currentVersionOverride = currentVersionOverride;
        _packageKeyOverride = packageKeyOverride;
        _browserRuntimeValidator = browserRuntimeValidator ?? (dir => BrowserRuntime.TryResolvePaths(dir, out _));
        _launchUpdaterProcess = launchUpdaterProcess;

        _metadataClient = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false)
            : new HttpClient();
        _metadataClient.Timeout = MetadataTimeout;
        _metadataClient.DefaultRequestHeaders.Add("User-Agent", "AthenaAgent-Updater");
        _metadataClient.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json, application/json");

        _downloadClient = httpHandler != null
            ? new HttpClient(httpHandler, disposeHandler: false)
            : new HttpClient();
        _downloadClient.Timeout = Timeout.InfiniteTimeSpan;
        _downloadClient.DefaultRequestHeaders.Add("User-Agent", "AthenaAgent-Updater");
    }

    public string GetCurrentVersion()
    {
        if (!string.IsNullOrWhiteSpace(_currentVersionOverride))
        {
            return NormalizeVersion(_currentVersionOverride);
        }

        var entryAssembly = System.Reflection.Assembly.GetEntryAssembly();
        var infoVersion = entryAssembly?
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            var idx = infoVersion.IndexOf('+');
            return idx > 0 ? infoVersion[..idx] : infoVersion;
        }

        var version = entryAssembly?.GetName().Version;
        return version == null ? "0.0.0" : $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var currentVersion = GetCurrentVersion();
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(_primaryManifestUrl))
        {
            var primaryResult = await CheckStaticManifestFeedAsync(_primaryManifestUrl, currentVersion, cancellationToken);
            if (primaryResult.IsSuccess)
            {
                return primaryResult;
            }

            _logger.Warning("Primary update mirror check failed ({Url}): {Error}", _primaryManifestUrl, primaryResult.ErrorMessage);
            errors.Add($"Mirror: {primaryResult.ErrorMessage}");
        }

        if (!string.IsNullOrWhiteSpace(_githubLatestReleaseApiUrl))
        {
            var githubResult = await CheckGitHubReleaseAsync(_githubLatestReleaseApiUrl, currentVersion, cancellationToken);
            if (githubResult.IsSuccess)
            {
                return githubResult;
            }

            _logger.Warning("GitHub fallback update check failed: {Error}", githubResult.ErrorMessage);
            errors.Add($"GitHub: {githubResult.ErrorMessage}");
        }

        return new UpdateCheckResult
        {
            IsSuccess = false,
            CurrentVersion = currentVersion,
            ErrorMessage = errors.Count > 0 ? string.Join(" | ", errors) : "No update source is configured."
        };
    }

    public async Task<UpdateApplyResult> PrepareAndLaunchUpdateAsync(
        UpdateCheckResult checkResult,
        IProgress<UpdateProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!checkResult.IsSuccess || !checkResult.IsUpdateAvailable || string.IsNullOrWhiteSpace(checkResult.ManifestDownloadUrl))
        {
            return new UpdateApplyResult
            {
                IsSuccess = false,
                ErrorMessage = "Invalid update state."
            };
        }

        var installDir = ResolveInstallDirectory();
        if (!CanWriteToInstallDirectory(installDir, out var writeError))
        {
            return new UpdateApplyResult
            {
                IsSuccess = false,
                IsPermissionDenied = true,
                ErrorMessage = writeError
            };
        }

        var workRoot = Path.Combine(Path.GetTempPath(), "AthenaAgentUpdater", $"{checkResult.LatestVersion}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);

        try
        {
            ReportProgress(progress, UpdateProgressStage.Preparing);

            var manifest = checkResult.Manifest;
            if (manifest == null)
            {
                ReportProgress(progress, UpdateProgressStage.DownloadingManifest, null, ManifestAssetName);
                var sigUrl = string.IsNullOrWhiteSpace(checkResult.ManifestSignatureUrl)
                    ? checkResult.ManifestDownloadUrl + ".sig"
                    : checkResult.ManifestSignatureUrl;
                var requireSig = RequiresManifestSignature(checkResult.ManifestDownloadUrl, schemaVersion: 0);
                var fetched = await FetchAndVerifyManifestAsync(
                    checkResult.ManifestDownloadUrl,
                    sigUrl,
                    requireSignatureForTransport: requireSig,
                    cancellationToken);
                if (!fetched.IsSuccess || fetched.Manifest == null)
                {
                    return new UpdateApplyResult
                    {
                        IsSuccess = false,
                        ErrorMessage = fetched.ErrorMessage
                    };
                }

                manifest = fetched.Manifest;
            }

            var packageKey = ResolvePackageKey();
            if (!manifest.Packages.TryGetValue(packageKey, out var package))
            {
                return new UpdateApplyResult
                {
                    IsSuccess = false,
                    ErrorMessage = $"No update package for current platform ({packageKey})."
                };
            }

            var releaseTag = !string.IsNullOrWhiteSpace(manifest.Tag)
                ? manifest.Tag
                : !string.IsNullOrWhiteSpace(checkResult.ReleaseTag)
                    ? checkResult.ReleaseTag
                    : manifest.Version;
            var manifestBaseUri = new Uri(checkResult.ManifestDownloadUrl, UriKind.Absolute);

            var plan = BuildDownloadPlan(installDir, packageKey, package, manifestBaseUri, releaseTag);
            if (plan.Items.Count == 0)
            {
                return new UpdateApplyResult
                {
                    IsSuccess = false,
                    ErrorMessage = $"No downloadable update package for current platform ({packageKey})."
                };
            }

            var combinedTotalBytes = plan.Items.All(item => item.ExpectedSize is > 0)
                ? plan.Items.Sum(item => item.ExpectedSize!.Value)
                : (long?)null;

            var downloadedFiles = new List<(DownloadPlanItem Item, string LocalPath)>(plan.Items.Count);
            long completedBytes = 0;

            foreach (var item in plan.Items)
            {
                var localPath = Path.Combine(workRoot, item.FileName);
                await DownloadWithFallbackAndResumeAsync(
                    item.CandidateUrls,
                    localPath,
                    item.FileName,
                    completedBytes,
                    combinedTotalBytes,
                    progress,
                    cancellationToken);

                if (string.IsNullOrWhiteSpace(item.Sha256))
                {
                    return new UpdateApplyResult
                    {
                        IsSuccess = false,
                        ErrorMessage = $"Update manifest entry '{item.FileName}' is missing a SHA-256 digest."
                    };
                }

                ReportProgress(progress, UpdateProgressStage.VerifyingPackage, 1, item.FileName);
                var checksum = await ComputeSha256Async(localPath, cancellationToken);
                if (!string.Equals(checksum, item.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    return new UpdateApplyResult
                    {
                        IsSuccess = false,
                        ErrorMessage = $"Checksum mismatch for {item.FileName}. Expected {item.Sha256}, got {checksum}."
                    };
                }

                completedBytes += new FileInfo(localPath).Length;
                downloadedFiles.Add((item, localPath));
            }

            var stagingDir = Path.Combine(workRoot, "staging");
            Directory.CreateDirectory(stagingDir);
            foreach (var (item, localPath) in downloadedFiles)
            {
                ReportProgress(progress, UpdateProgressStage.ExtractingPackage, null, item.FileName);
                await ExtractPackageAsync(localPath, item.ArchiveType, stagingDir, cancellationToken);
            }

            var payloadRoot = ResolvePayloadRoot(stagingDir);

            var updaterFileName = OperatingSystem.IsWindows() ? "Athena.Updater.exe" : "Athena.Updater";
            var updaterPath = Path.Combine(payloadRoot, "updater", updaterFileName);
            if (!File.Exists(updaterPath))
            {
                return new UpdateApplyResult
                {
                    IsSuccess = false,
                    ErrorMessage = $"Updater binary is missing in package: {updaterFileName}."
                };
            }

            var entryExecutable = string.IsNullOrWhiteSpace(package.EntryExecutable)
                ? (OperatingSystem.IsWindows() ? "Athena.UI.exe" : "Athena.UI")
                : package.EntryExecutable;

            var preservePaths = manifest.PreservePaths?.Count > 0
                ? new List<string>(manifest.PreservePaths)
                : new List<string> { "AthenaData" };
            if (!plan.ReplaceBrowserRuntime && !preservePaths.Any(p => p.Equals("BrowserRuntime", StringComparison.OrdinalIgnoreCase)))
            {
                preservePaths.Add("BrowserRuntime");
            }

            var session = new UpdateSession
            {
                MainProcessId = Environment.ProcessId,
                InstallDirectory = installDir,
                StagingDirectory = payloadRoot,
                EntryExecutable = entryExecutable,
                // 清单里的版本优先：它是发布时写进 Info.plist 的那个值。
                Version = !string.IsNullOrWhiteSpace(manifest.Version) ? manifest.Version : checkResult.LatestVersion,
                ReplaceBrowserRuntime = plan.ReplaceBrowserRuntime,
                PreservePaths = preservePaths
            };

            var sessionFile = Path.Combine(workRoot, "update-session.json");
            var sessionJson = JsonSerializer.Serialize(session, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            await File.WriteAllTextAsync(sessionFile, sessionJson, cancellationToken);
            LastPreparedSessionPath = sessionFile;

            var startInfo = new ProcessStartInfo
            {
                FileName = updaterPath,
                Arguments = $"--session \"{sessionFile}\"",
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(updaterPath) ?? workRoot
            };
            ReportProgress(progress, UpdateProgressStage.LaunchingUpdater, 1, Path.GetFileName(updaterPath));
            if (_launchUpdaterProcess)
            {
                Process.Start(startInfo);
            }

            _logger.Information(
                "Updater prepared. Version={Version}, Incremental={Incremental}, Source={Source}, Session={SessionFile}",
                checkResult.LatestVersion,
                !plan.ReplaceBrowserRuntime,
                checkResult.SourceName,
                sessionFile);
            return new UpdateApplyResult { IsSuccess = true };
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning(ex, "Permission denied while preparing update.");
            return new UpdateApplyResult
            {
                IsSuccess = false,
                IsPermissionDenied = true,
                ErrorMessage = ex.Message
            };
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Prepare and launch update failed.");
            return new UpdateApplyResult
            {
                IsSuccess = false,
                ErrorMessage = ex.Message
            };
        }
    }

    private async Task<UpdateCheckResult> CheckStaticManifestFeedAsync(
        string manifestUrl,
        string currentVersion,
        CancellationToken cancellationToken)
    {
        try
        {
            var sigUrl = manifestUrl + ".sig";
            var requireTransportSig = RequiresManifestSignature(manifestUrl, schemaVersion: 0);
            var fetched = await FetchAndVerifyManifestAsync(manifestUrl, sigUrl, requireTransportSig, cancellationToken);
            if (!fetched.IsSuccess || fetched.Manifest == null)
            {
                return new UpdateCheckResult
                {
                    IsSuccess = false,
                    CurrentVersion = currentVersion,
                    ErrorMessage = fetched.ErrorMessage
                };
            }

            var manifest = fetched.Manifest;
            var rawVersion = !string.IsNullOrWhiteSpace(manifest.Version) ? manifest.Version : manifest.Tag;
            if (string.IsNullOrWhiteSpace(rawVersion))
            {
                return new UpdateCheckResult
                {
                    IsSuccess = false,
                    CurrentVersion = currentVersion,
                    ErrorMessage = "Update manifest is missing version."
                };
            }

            var latestVersion = NormalizeVersion(rawVersion);
            var releaseTag = string.IsNullOrWhiteSpace(manifest.Tag) ? latestVersion : manifest.Tag;
            var isUpdateAvailable = IsLatestNewer(currentVersion, latestVersion);
            var (isIncremental, downloadBytes) = EstimateDownloadFootprint(manifest);

            return new UpdateCheckResult
            {
                IsSuccess = true,
                IsUpdateAvailable = isUpdateAvailable,
                CurrentVersion = currentVersion,
                LatestVersion = latestVersion,
                ReleaseTag = releaseTag,
                PublishedAt = manifest.PublishedAt,
                ReleaseNotes = manifest.ReleaseNotes,
                ReleaseNotesUrl = manifest.ReleaseNotesUrl,
                ManifestDownloadUrl = manifestUrl,
                ManifestSignatureUrl = sigUrl,
                SourceName = "Direct Mirror",
                IsIncrementalUpdate = isIncremental,
                DownloadBytes = downloadBytes,
                Manifest = manifest
            };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                IsSuccess = false,
                CurrentVersion = currentVersion,
                ErrorMessage = ex.Message
            };
        }
    }

    private async Task<UpdateCheckResult> CheckGitHubReleaseAsync(
        string releaseApiUrl,
        string currentVersion,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _metadataClient.GetAsync(releaseApiUrl, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    IsSuccess = false,
                    CurrentVersion = currentVersion,
                    ErrorMessage = $"GitHub API returned {(int)response.StatusCode}."
                };
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var release = await JsonSerializer.DeserializeAsync<GitHubReleaseDto>(stream, cancellationToken: cancellationToken);
            if (release == null || string.IsNullOrWhiteSpace(release.TagName))
            {
                return new UpdateCheckResult
                {
                    IsSuccess = false,
                    CurrentVersion = currentVersion,
                    ErrorMessage = "Failed to parse latest GitHub release."
                };
            }

            var latestVersion = NormalizeVersion(release.TagName);
            var isUpdateAvailable = IsLatestNewer(currentVersion, latestVersion);
            var releaseNotes = release.Body ?? string.Empty;
            var releaseUrl = release.HtmlUrl ?? string.Empty;

            if (!isUpdateAvailable)
            {
                return new UpdateCheckResult
                {
                    IsSuccess = true,
                    IsUpdateAvailable = false,
                    CurrentVersion = currentVersion,
                    LatestVersion = latestVersion,
                    ReleaseTag = release.TagName,
                    PublishedAt = release.PublishedAt,
                    ReleaseNotes = releaseNotes,
                    ReleaseNotesUrl = releaseUrl,
                    SourceName = "GitHub"
                };
            }

            var manifestAsset = release.Assets?.FirstOrDefault(a =>
                string.Equals(a.Name, ManifestAssetName, StringComparison.OrdinalIgnoreCase));
            if (manifestAsset == null || string.IsNullOrWhiteSpace(manifestAsset.BrowserDownloadUrl))
            {
                return new UpdateCheckResult
                {
                    IsSuccess = false,
                    IsUpdateAvailable = true,
                    CurrentVersion = currentVersion,
                    LatestVersion = latestVersion,
                    ReleaseTag = release.TagName,
                    PublishedAt = release.PublishedAt,
                    ReleaseNotes = releaseNotes,
                    ReleaseNotesUrl = releaseUrl,
                    SourceName = "GitHub",
                    ErrorMessage = "Release is missing update-manifest.json."
                };
            }

            var sigAsset = release.Assets?.FirstOrDefault(a =>
                string.Equals(a.Name, ManifestSignatureAssetName, StringComparison.OrdinalIgnoreCase));
            var sigUrl = sigAsset?.BrowserDownloadUrl ?? string.Empty;

            var fetched = await FetchAndVerifyManifestAsync(
                manifestAsset.BrowserDownloadUrl,
                sigUrl,
                requireSignatureForTransport: RequiresManifestSignature(manifestAsset.BrowserDownloadUrl, schemaVersion: 0),
                cancellationToken);
            if (!fetched.IsSuccess || fetched.Manifest == null)
            {
                return new UpdateCheckResult
                {
                    IsSuccess = false,
                    CurrentVersion = currentVersion,
                    SourceName = "GitHub",
                    ErrorMessage = fetched.ErrorMessage
                };
            }

            var manifest = fetched.Manifest;
            var (isIncremental, downloadBytes) = EstimateDownloadFootprint(manifest);

            return new UpdateCheckResult
            {
                IsSuccess = true,
                IsUpdateAvailable = true,
                CurrentVersion = currentVersion,
                LatestVersion = latestVersion,
                ReleaseTag = release.TagName,
                PublishedAt = release.PublishedAt ?? manifest.PublishedAt,
                ReleaseNotes = !string.IsNullOrWhiteSpace(releaseNotes) ? releaseNotes : manifest.ReleaseNotes,
                ReleaseNotesUrl = !string.IsNullOrWhiteSpace(releaseUrl) ? releaseUrl : manifest.ReleaseNotesUrl,
                ManifestDownloadUrl = manifestAsset.BrowserDownloadUrl,
                ManifestSignatureUrl = sigUrl,
                SourceName = "GitHub",
                IsIncrementalUpdate = isIncremental,
                DownloadBytes = downloadBytes,
                Manifest = manifest
            };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                IsSuccess = false,
                CurrentVersion = currentVersion,
                ErrorMessage = ex.Message
            };
        }
    }

    private async Task<(bool IsSuccess, UpdateManifest? Manifest, string ErrorMessage)> FetchAndVerifyManifestAsync(
        string manifestUrl,
        string? signatureUrl,
        bool requireSignatureForTransport,
        CancellationToken cancellationToken)
    {
        using var manifestResponse = await _metadataClient.GetAsync(manifestUrl, cancellationToken);
        if (!manifestResponse.IsSuccessStatusCode)
        {
            return (false, null, $"Manifest request returned HTTP {(int)manifestResponse.StatusCode}.");
        }

        var manifestBytes = await manifestResponse.Content.ReadAsByteArrayAsync(cancellationToken);
        var manifest = ParseManifest(manifestBytes);
        if (manifest == null)
        {
            return (false, null, "Failed to parse update-manifest.json.");
        }

        var mustVerifySignature = requireSignatureForTransport || manifest.SchemaVersion >= 2;
        if (!string.IsNullOrWhiteSpace(signatureUrl))
        {
            using var sigResponse = await _metadataClient.GetAsync(signatureUrl, cancellationToken);
            if (sigResponse.IsSuccessStatusCode)
            {
                var sigText = (await sigResponse.Content.ReadAsStringAsync(cancellationToken)).Trim();
                if (!VerifyManifestSignature(manifestBytes, sigText, _publicSigningKeyPem))
                {
                    return (false, null, "Update manifest signature verification failed.");
                }

                return (true, manifest, string.Empty);
            }

            if (mustVerifySignature)
            {
                return (false, null, $"Manifest signature request returned HTTP {(int)sigResponse.StatusCode}.");
            }
        }
        else if (mustVerifySignature)
        {
            return (false, null, "Update manifest signature is missing.");
        }

        return (true, manifest, string.Empty);
    }

    internal static bool VerifyManifestSignature(byte[] manifestBytes, string base64Signature, string publicKeyPem)
    {
        if (manifestBytes.Length == 0 || string.IsNullOrWhiteSpace(base64Signature) || string.IsNullOrWhiteSpace(publicKeyPem))
        {
            return false;
        }

        try
        {
            var signatureBytes = Convert.FromBase64String(base64Signature.Trim());
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(publicKeyPem);
            return ecdsa.VerifyData(manifestBytes, signatureBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    private (bool IsIncremental, long? DownloadBytes) EstimateDownloadFootprint(UpdateManifest manifest)
    {
        var packageKey = ResolvePackageKey();
        if (!manifest.Packages.TryGetValue(packageKey, out var package))
        {
            return (false, null);
        }

        if (package.App != null && !string.IsNullOrWhiteSpace(package.App.Url))
        {
            var needsRuntime = NeedsBrowserRuntimeUpdate(ResolveInstallDirectory(), package.Runtime);
            if (!needsRuntime)
            {
                return (true, package.App.Size);
            }

            var total = package.App.Size.HasValue && package.Runtime?.Size is > 0
                ? package.App.Size.Value + package.Runtime.Size.Value
                : (long?)null;
            return (false, total);
        }

        return (false, package.Size);
    }

    private DownloadPlan BuildDownloadPlan(
        string installDir,
        string packageKey,
        UpdatePackageEntry package,
        Uri manifestBaseUri,
        string releaseTag)
    {
        var items = new List<DownloadPlanItem>();
        if (package.App != null && !string.IsNullOrWhiteSpace(package.App.Url))
        {
            var appFile = ExtractFileName(package.App.Url, $"{packageKey}-app.pkg");
            items.Add(new DownloadPlanItem(
                FileName: appFile,
                CandidateUrls: BuildCandidateUrls(manifestBaseUri, package.App.Url, releaseTag, appFile),
                Sha256: package.App.Sha256,
                ArchiveType: !string.IsNullOrWhiteSpace(package.App.ArchiveType) ? package.App.ArchiveType : package.ArchiveType,
                ExpectedSize: package.App.Size));

            var needsRuntime = NeedsBrowserRuntimeUpdate(installDir, package.Runtime);
            if (needsRuntime && package.Runtime != null && !string.IsNullOrWhiteSpace(package.Runtime.Url))
            {
                var runtimeFile = ExtractFileName(package.Runtime.Url, $"{packageKey}-runtime.pkg");
                items.Add(new DownloadPlanItem(
                    FileName: runtimeFile,
                    CandidateUrls: BuildCandidateUrls(manifestBaseUri, package.Runtime.Url, releaseTag, runtimeFile),
                    Sha256: package.Runtime.Sha256,
                    ArchiveType: !string.IsNullOrWhiteSpace(package.Runtime.ArchiveType) ? package.Runtime.ArchiveType : package.ArchiveType,
                    ExpectedSize: package.Runtime.Size));
            }

            return new DownloadPlan(items, ReplaceBrowserRuntime: needsRuntime);
        }

        if (!string.IsNullOrWhiteSpace(package.Url))
        {
            var fullFile = ExtractFileName(package.Url, $"{packageKey}.pkg");
            items.Add(new DownloadPlanItem(
                FileName: fullFile,
                CandidateUrls: BuildCandidateUrls(manifestBaseUri, package.Url, releaseTag, fullFile),
                Sha256: package.Sha256,
                ArchiveType: package.ArchiveType,
                ExpectedSize: package.Size));
        }

        return new DownloadPlan(items, ReplaceBrowserRuntime: true);
    }

    private List<string> BuildCandidateUrls(Uri manifestBaseUri, string rawArtifactUrl, string releaseTag, string fileName)
    {
        var candidates = new List<string>(2);
        var resolved = ResolveArtifactUrl(manifestBaseUri, rawArtifactUrl);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            candidates.Add(resolved);
        }

        if (!string.IsNullOrWhiteSpace(_githubLatestReleaseApiUrl)
            && !string.IsNullOrWhiteSpace(releaseTag)
            && !string.IsNullOrWhiteSpace(fileName))
        {
            var githubUrl = $"{_githubDownloadBaseUrl}{Uri.EscapeDataString(releaseTag)}/{Uri.EscapeDataString(fileName)}";
            if (!candidates.Any(u => string.Equals(u, githubUrl, StringComparison.OrdinalIgnoreCase)))
            {
                candidates.Add(githubUrl);
            }
        }

        return candidates;
    }

    private static string ResolveArtifactUrl(Uri manifestBaseUri, string rawArtifactUrl)
    {
        if (Uri.TryCreate(rawArtifactUrl, UriKind.Absolute, out var absolute))
        {
            return absolute.AbsoluteUri;
        }

        return new Uri(manifestBaseUri, rawArtifactUrl).AbsoluteUri;
    }

    private static string ExtractFileName(string urlOrPath, string fallback)
    {
        if (Uri.TryCreate(urlOrPath, UriKind.Absolute, out var absolute))
        {
            var name = Path.GetFileName(absolute.AbsolutePath);
            return string.IsNullOrWhiteSpace(name) ? fallback : name;
        }

        var localName = Path.GetFileName(urlOrPath.Split('?', '#')[0]);
        return string.IsNullOrWhiteSpace(localName) ? fallback : localName;
    }

    internal bool NeedsBrowserRuntimeUpdate(string installDir, UpdateRuntimeArtifact? runtime)
    {
        if (runtime == null || string.IsNullOrWhiteSpace(runtime.Url))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(runtime.Stamp))
        {
            return true;
        }

        var runtimeDir = Path.Combine(installDir, "BrowserRuntime");
        var stampFile = Path.Combine(runtimeDir, ".cef-stamp");
        if (!File.Exists(stampFile))
        {
            return true;
        }

        if (!_browserRuntimeValidator(runtimeDir))
        {
            return true;
        }

        try
        {
            var localStamp = File.ReadAllText(stampFile).Trim();
            return !string.Equals(localStamp, runtime.Stamp.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return true;
        }
    }

    private async Task DownloadWithFallbackAndResumeAsync(
        IReadOnlyList<string> candidateUrls,
        string destinationPath,
        string itemName,
        long bytesBeforeItem,
        long? combinedTotalBytes,
        IProgress<UpdateProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        foreach (var url in candidateUrls)
        {
            try
            {
                await DownloadSingleUrlWithResumeAsync(
                    url,
                    destinationPath,
                    itemName,
                    bytesBeforeItem,
                    combinedTotalBytes,
                    progress,
                    cancellationToken);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                _logger.Warning(ex, "Download failed from {Url}; trying fallback if available.", url);
            }
        }

        throw lastException ?? new InvalidOperationException($"Failed to download {itemName}.");
    }

    private async Task DownloadSingleUrlWithResumeAsync(
        string url,
        string destinationPath,
        string itemName,
        long bytesBeforeItem,
        long? combinedTotalBytes,
        IProgress<UpdateProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        for (var attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                long existingBytes = File.Exists(destinationPath) ? new FileInfo(destinationPath).Length : 0;
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (existingBytes > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(existingBytes, null);
                }

                using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                headerTimeout.CancelAfter(MetadataTimeout);
                using var response = await _downloadClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    headerTimeout.Token);

                if (existingBytes > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // File already completely downloaded or server size changed; verify or restart cleanly.
                    if (response.Content.Headers.ContentRange?.Length is { } expectedLen && expectedLen == existingBytes)
                    {
                        var total = combinedTotalBytes ?? (bytesBeforeItem + expectedLen);
                        ReportProgress(progress, UpdateProgressStage.DownloadingPackage,
                            total > 0 ? Math.Min(1d, (double)(bytesBeforeItem + existingBytes) / total) : 1d,
                            itemName, bytesBeforeItem + existingBytes, total);
                        return;
                    }

                    File.Delete(destinationPath);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    // Mirror concurrency cap hit (503) — let caller immediately fall back to alternate mirror.
                    throw new HttpRequestException($"Mirror busy (HTTP 503) for {url}.", null, response.StatusCode);
                }

                response.EnsureSuccessStatusCode();

                var isPartial = response.StatusCode == HttpStatusCode.PartialContent && existingBytes > 0;
                long startOffset = isPartial ? existingBytes : 0;
                long? itemTotalBytes = isPartial
                    ? response.Content.Headers.ContentRange?.Length
                        ?? (response.Content.Headers.ContentLength.HasValue ? startOffset + response.Content.Headers.ContentLength.Value : null)
                    : response.Content.Headers.ContentLength;
                long? effectiveTotalBytes = combinedTotalBytes
                    ?? (itemTotalBytes.HasValue ? bytesBeforeItem + itemTotalBytes.Value : null);

                await using var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var destinationStream = new FileStream(
                    destinationPath,
                    isPartial ? FileMode.Append : FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true);

                var buffer = new byte[81920];
                long itemBytesReceived = startOffset;
                ReportProgress(
                    progress,
                    UpdateProgressStage.DownloadingPackage,
                    effectiveTotalBytes is > 0 ? Math.Min(1d, (double)(bytesBeforeItem + itemBytesReceived) / effectiveTotalBytes.Value) : null,
                    itemName,
                    bytesBeforeItem + itemBytesReceived,
                    effectiveTotalBytes);

                while (true)
                {
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    readTimeout.CancelAfter(DownloadReadIdleTimeout);
                    var bytesRead = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), readTimeout.Token);
                    if (bytesRead == 0)
                    {
                        break;
                    }

                    await destinationStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    itemBytesReceived += bytesRead;
                    double? progressValue = effectiveTotalBytes is > 0
                        ? Math.Min(1d, (double)(bytesBeforeItem + itemBytesReceived) / effectiveTotalBytes.Value)
                        : null;
                    ReportProgress(
                        progress,
                        UpdateProgressStage.DownloadingPackage,
                        progressValue,
                        itemName,
                        bytesBeforeItem + itemBytesReceived,
                        effectiveTotalBytes);
                }

                if (itemTotalBytes.HasValue && itemBytesReceived < itemTotalBytes.Value)
                {
                    throw new IOException($"Download truncated at {itemBytesReceived}/{itemTotalBytes.Value} bytes.");
                }

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (attempt < MaxDownloadAttempts)
                {
                    _logger.Warning(ex, "Transient download error on attempt {Attempt}/{Max} for {Url}; retrying with resume.",
                        attempt, MaxDownloadAttempts, url);
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), cancellationToken);
                }
            }
        }

        throw lastException ?? new IOException($"Failed to download {url}.");
    }

    private static bool RequiresManifestSignature(string url, int schemaVersion)
    {
        if (schemaVersion >= 2)
        {
            return true;
        }

        return !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolvePrimaryManifestUrl()
    {
        var envOverride = Environment.GetEnvironmentVariable(CustomFeedEnvVar);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return envOverride.Trim();
        }

        return DefaultPrimaryManifestUrl;
    }

    private string ResolveInstallDirectory() =>
        string.IsNullOrWhiteSpace(_installDirectoryOverride)
            ? AppDomain.CurrentDomain.BaseDirectory
            : _installDirectoryOverride;

    private string ResolvePackageKey() =>
        string.IsNullOrWhiteSpace(_packageKeyOverride)
            ? GetCurrentPackageKey()
            : _packageKeyOverride;

    private static string NormalizeVersion(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "0.0.0";
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[1..];
        }

        var plusIndex = trimmed.IndexOf('+');
        if (plusIndex > 0)
        {
            trimmed = trimmed[..plusIndex];
        }

        return trimmed;
    }

    private static bool IsLatestNewer(string currentVersion, string latestVersion)
    {
        var currentParsed = TryParseVersion(currentVersion, out var current);
        var latestParsed = TryParseVersion(latestVersion, out var latest);
        if (currentParsed && latestParsed)
        {
            for (var i = 0; i < Math.Max(current.Length, latest.Length); i++)
            {
                var cur = i < current.Length ? current[i] : 0;
                var lat = i < latest.Length ? latest[i] : 0;
                if (lat > cur) return true;
                if (lat < cur) return false;
            }

            return false;
        }

        return !string.Equals(currentVersion, latestVersion, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseVersion(string version, out int[] parts)
    {
        parts = Array.Empty<int>();
        var normalized = NormalizeVersion(version);
        var numericPart = normalized.Split('-', 2)[0];
        var segments = numericPart.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        var values = new List<int>(segments.Length);
        foreach (var seg in segments)
        {
            if (!int.TryParse(seg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var part))
            {
                return false;
            }

            values.Add(part);
        }

        parts = values.ToArray();
        return true;
    }

    private static bool CanWriteToInstallDirectory(string installDir, out string error)
    {
        error = string.Empty;
        try
        {
            Directory.CreateDirectory(installDir);
            var marker = Path.Combine(installDir, $".athena_write_test_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(marker, "ok");
            File.Delete(marker);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static UpdateManifest? ParseManifest(byte[] utf8Bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8Bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var schemaVersion = root.TryGetProperty("schemaVersion", out var schemaEl) && schemaEl.TryGetInt32(out var sv) ? sv : 1;
            var version = GetOptionalString(root, "version");
            var tag = GetOptionalString(root, "tag");
            var releaseNotes = GetOptionalString(root, "releaseNotes");
            var releaseNotesUrl = GetOptionalString(root, "releaseNotesUrl");

            DateTimeOffset? publishedAt = null;
            var publishedRaw = GetOptionalString(root, "publishedAt");
            if (!string.IsNullOrWhiteSpace(publishedRaw)
                && DateTimeOffset.TryParse(publishedRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedDate))
            {
                publishedAt = parsedDate;
            }

            var preservePaths = new List<string>();
            if (root.TryGetProperty("preservePaths", out var preserveElement) && preserveElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in preserveElement.EnumerateArray())
                {
                    var pathItem = item.GetString();
                    if (!string.IsNullOrWhiteSpace(pathItem))
                    {
                        preservePaths.Add(pathItem);
                    }
                }
            }

            var packages = new Dictionary<string, UpdatePackageEntry>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("packages", out var packagesElement) && packagesElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in packagesElement.EnumerateObject())
                {
                    var value = property.Value;
                    if (value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    UpdateArchiveArtifact? appArtifact = null;
                    if (value.TryGetProperty("app", out var appEl) && appEl.ValueKind == JsonValueKind.Object)
                    {
                        appArtifact = new UpdateArchiveArtifact
                        {
                            Url = GetOptionalString(appEl, "url"),
                            Sha256 = GetOptionalString(appEl, "sha256"),
                            Size = GetOptionalLong(appEl, "size"),
                            ArchiveType = GetOptionalString(appEl, "archiveType")
                        };
                    }

                    UpdateRuntimeArtifact? runtimeArtifact = null;
                    if (value.TryGetProperty("runtime", out var rtEl) && rtEl.ValueKind == JsonValueKind.Object)
                    {
                        runtimeArtifact = new UpdateRuntimeArtifact
                        {
                            Version = GetOptionalString(rtEl, "version"),
                            Stamp = GetOptionalString(rtEl, "stamp"),
                            Url = GetOptionalString(rtEl, "url"),
                            Sha256 = GetOptionalString(rtEl, "sha256"),
                            Size = GetOptionalLong(rtEl, "size"),
                            ArchiveType = GetOptionalString(rtEl, "archiveType")
                        };
                    }

                    packages[property.Name] = new UpdatePackageEntry
                    {
                        Url = GetOptionalString(value, "url"),
                        Sha256 = GetOptionalString(value, "sha256"),
                        Size = GetOptionalLong(value, "size"),
                        ArchiveType = GetOptionalString(value, "archiveType"),
                        EntryExecutable = GetOptionalString(value, "entryExecutable"),
                        App = appArtifact,
                        Runtime = runtimeArtifact
                    };
                }
            }

            return new UpdateManifest
            {
                SchemaVersion = schemaVersion,
                Version = version,
                Tag = tag,
                PublishedAt = publishedAt,
                ReleaseNotes = releaseNotes,
                ReleaseNotesUrl = releaseNotesUrl,
                Packages = packages,
                PreservePaths = preservePaths
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string GetOptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;

    private static long? GetOptionalLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val)
            ? val
            : null;

    private static void ReportProgress(
        IProgress<UpdateProgressInfo>? progress,
        UpdateProgressStage stage,
        double? progressValue = null,
        string itemName = "",
        long? bytesReceived = null,
        long? totalBytes = null)
    {
        progress?.Report(new UpdateProgressInfo
        {
            Stage = stage,
            Progress = progressValue,
            ItemName = itemName,
            BytesReceived = bytesReceived,
            TotalBytes = totalBytes
        });
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(filePath);
        using var sha256 = SHA256.Create();
        var hash = await sha256.ComputeHashAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }

    private static async Task ExtractPackageAsync(string packagePath, string archiveType, string destinationDirectory, CancellationToken cancellationToken)
    {
        var type = (archiveType ?? string.Empty).Trim().ToLowerInvariant();
        if (type == "zip" || packagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(packagePath, destinationDirectory, true), cancellationToken);
            return;
        }

        if (type is "tar.gz" or "tgz" || packagePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || packagePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            // .NET 10.0.x's TarFile path-escape hardening resolves symlinks in the
            // destination path (ResolvePhysicalPath) but compares it against a
            // lexically-normalized entry path. On macOS /tmp and /var are symlinks
            // into /private, so resolve symlinks ourselves so both sides agree.
            var resolvedDestination = ResolvePhysicalPath(destinationDirectory);
            await Task.Run(() =>
            {
                using var file = File.OpenRead(packagePath);
                using var gzip = new GZipStream(file, CompressionMode.Decompress);
                TarFile.ExtractToDirectory(gzip, resolvedDestination, true);
            }, cancellationToken);
            return;
        }

        throw new NotSupportedException($"Unsupported package format: {archiveType}");
    }

    private static string ResolvePhysicalPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return fullPath;
        }

        var current = root;
        foreach (var component in fullPath[root.Length..].Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            if (!Path.Exists(current))
            {
                continue;
            }

            var linkTarget = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
            if (linkTarget != null)
            {
                current = linkTarget.FullName;
            }
        }

        return current;
    }

    private static string ResolvePayloadRoot(string stagingDirectory)
    {
        var subDirs = Directory.GetDirectories(stagingDirectory);
        var files = Directory.GetFiles(stagingDirectory);
        if (subDirs.Length == 1 && files.Length == 0 && !Path.GetFileName(subDirs[0]).Equals("BrowserRuntime", StringComparison.OrdinalIgnoreCase))
        {
            return subDirs[0];
        }

        return stagingDirectory;
    }

    private static string GetCurrentPackageKey()
    {
        var os = OperatingSystem.IsWindows()
            ? "win"
            : OperatingSystem.IsMacOS()
                ? "osx"
                : "linux";
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            _ => "x64"
        };
        return $"{os}-{arch}";
    }

    public void Dispose()
    {
        _metadataClient.Dispose();
        _downloadClient.Dispose();
    }

    private sealed record DownloadPlanItem(
        string FileName,
        IReadOnlyList<string> CandidateUrls,
        string Sha256,
        string ArchiveType,
        long? ExpectedSize);

    private sealed record DownloadPlan(
        IReadOnlyList<DownloadPlanItem> Items,
        bool ReplaceBrowserRuntime);

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; init; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; init; }

        [JsonPropertyName("body")]
        public string? Body { get; init; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; init; }

        [JsonPropertyName("assets")]
        public List<GitHubReleaseAssetDto>? Assets { get; init; }
    }

    private sealed class GitHubReleaseAssetDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; init; }
    }
}
