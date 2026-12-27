using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

internal static class AppUpdateTests
{
    public static async Task RunAsync()
    {
        VerifyEmbeddedPublicKeyParses();
        await VerifySignedDirectMirrorIncrementalAndFullUpdatesAsync();
        await VerifyTamperedManifestRejectedAndFallbackWorksAsync();
        await VerifyRangeResumeAndMirror503FailoverAsync();
        await VerifyFileLevelHttpRangeDeltaAndFallbackAsync();
        VerifyZipPreservesUnixExecutableMode();
        await VerifyAutoCheckConfigPersistenceAndServiceFlowAsync();
        await VerifyDesktopForegroundProbeIsCrossThreadSafeAsync();
        await VerifyAutoUpdatePromptUiAndDialogFlowAsync();
        Console.WriteLine("[PASS] AppUpdateService verifies ECDSA-P256 signed manifests, file-level HTTP Range delta updates, fallback, Unix +x zip extraction, auto-check updates, and update dialog UI");
    }

    private static void VerifyEmbeddedPublicKeyParses()
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(AppUpdateService.DefaultManifestSigningPublicKeyPem);
        var keySize = ecdsa.KeySize;
        Assert(keySize == 256, $"Embedded update signing public key must be P-256 (got {keySize}).");
    }

    private static async Task VerifySignedDirectMirrorIncrementalAndFullUpdatesAsync()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubPem = signingKey.ExportSubjectPublicKeyInfoPem();

        var root = Directory.CreateTempSubdirectory("athena-update-test-");
        var preparedDirs = new List<string>();
        try
        {
            var appZipBytes = BuildZipBytes(new Dictionary<string, string>
            {
                ["Athena.UI.dll"] = "new-app-binary-v2",
                ["updater/" + (OperatingSystem.IsWindows() ? "Athena.Updater.exe" : "Athena.Updater")] = "updater-binary-v2"
            });
            var runtimeZipBytes = BuildZipBytes(new Dictionary<string, string>
            {
                ["BrowserRuntime/.cef-stamp"] = "cef-stamp-2026-v2",
                ["BrowserRuntime/libcef.placeholder"] = "cef-runtime-v2"
            });

            var appSha = Sha256Hex(appZipBytes);
            var runtimeSha = Sha256Hex(runtimeZipBytes);
            var manifestBytes = BuildManifestBytes(
                version: "1.12.0",
                tag: "1.12.0",
                packageKey: "linux-x64",
                appFileName: "Athena-app-linux-x64.zip",
                appSha: appSha,
                appSize: appZipBytes.Length,
                runtimeStamp: "cef-stamp-2026-v2",
                runtimeFileName: "Athena-runtime-linux-x64.zip",
                runtimeSha: runtimeSha,
                runtimeSize: runtimeZipBytes.Length);
            var sigBase64 = SignDerBase64(signingKey, manifestBytes);

            var appHits = 0;
            var runtimeHits = 0;
            var githubHits = 0;

            using var handler = new StubHttpHandler(req =>
            {
                var uri = req.RequestUri!.AbsoluteUri;
                if (uri.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
                {
                    githubHits++;
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                }

                if (uri.EndsWith("/update-manifest.json", StringComparison.Ordinal))
                    return BytesResponse(manifestBytes, "application/json");
                if (uri.EndsWith("/update-manifest.json.sig", StringComparison.Ordinal))
                    return TextResponse(sigBase64);
                if (uri.EndsWith("/Athena-app-linux-x64.zip", StringComparison.Ordinal))
                {
                    appHits++;
                    return BytesResponse(appZipBytes, "application/zip");
                }
                if (uri.EndsWith("/Athena-runtime-linux-x64.zip", StringComparison.Ordinal))
                {
                    runtimeHits++;
                    return BytesResponse(runtimeZipBytes, "application/zip");
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            // Case 1: Installed BrowserRuntime stamp already matches -> incremental app-only update!
            var installInc = Path.Combine(root.FullName, "install-inc");
            Directory.CreateDirectory(Path.Combine(installInc, "BrowserRuntime"));
            File.WriteAllText(Path.Combine(installInc, "BrowserRuntime", ".cef-stamp"), "cef-stamp-2026-v2\n");

            using var incSvc = new AppUpdateService(
                Log.Logger,
                primaryManifestUrl: "http://mirror.invalid/athena-releases/latest/update-manifest.json",
                githubLatestReleaseApiUrl: "https://api.github.com/repos/mehaifeng/AthenaAgent/releases/latest",
                publicSigningKeyPem: pubPem,
                installDirectoryOverride: installInc,
                currentVersionOverride: "1.11.0",
                packageKeyOverride: "linux-x64",
                browserRuntimeValidator: _ => true,
                httpHandler: handler,
                launchUpdaterProcess: false);

            var checkInc = await incSvc.CheckForUpdatesAsync();
            Assert(checkInc.IsSuccess && checkInc.IsUpdateAvailable, $"Primary mirror check failed: {checkInc.ErrorMessage}");
            Assert(githubHits == 0, "Primary mirror success must never contact GitHub.");
            Assert(checkInc.IsIncrementalUpdate, "Matching .cef-stamp must select incremental update.");
            Assert(checkInc.DownloadBytes == appZipBytes.Length, "Incremental check must report app-only download bytes.");

            var applyInc = await incSvc.PrepareAndLaunchUpdateAsync(checkInc);
            Assert(applyInc.IsSuccess, $"Incremental prepare failed: {applyInc.ErrorMessage}");
            Assert(appHits == 1 && runtimeHits == 0, $"Incremental update must skip BrowserRuntime download (appHits={appHits}, runtimeHits={runtimeHits}).");
            Assert(!string.IsNullOrEmpty(incSvc.LastPreparedSessionPath) && File.Exists(incSvc.LastPreparedSessionPath),
                "Prepared session file must exist.");
            preparedDirs.Add(Path.GetDirectoryName(incSvc.LastPreparedSessionPath!)!);

            var incSession = JsonSerializer.Deserialize<UpdateSession>(File.ReadAllText(incSvc.LastPreparedSessionPath!))!;
            Assert(!incSession.ReplaceBrowserRuntime, "Incremental session must set ReplaceBrowserRuntime=false.");
            Assert(incSession.PreservePaths.Contains("BrowserRuntime", StringComparer.OrdinalIgnoreCase),
                "Incremental session must preserve BrowserRuntime.");
            Assert(!Directory.Exists(Path.Combine(incSession.StagingDirectory, "BrowserRuntime")),
                "Incremental staging directory must not contain BrowserRuntime.");

            // Case 2: Installed BrowserRuntime stamp differs -> downloads app + runtime!
            var installFull = Path.Combine(root.FullName, "install-full");
            Directory.CreateDirectory(Path.Combine(installFull, "BrowserRuntime"));
            File.WriteAllText(Path.Combine(installFull, "BrowserRuntime", ".cef-stamp"), "cef-stamp-older-v1");

            using var fullSvc = new AppUpdateService(
                Log.Logger,
                primaryManifestUrl: "http://mirror.invalid/athena-releases/latest/update-manifest.json",
                githubLatestReleaseApiUrl: "https://api.github.com/repos/mehaifeng/AthenaAgent/releases/latest",
                publicSigningKeyPem: pubPem,
                installDirectoryOverride: installFull,
                currentVersionOverride: "1.11.0",
                packageKeyOverride: "linux-x64",
                browserRuntimeValidator: _ => true,
                httpHandler: handler,
                launchUpdaterProcess: false);

            var checkFull = await fullSvc.CheckForUpdatesAsync();
            Assert(checkFull.IsSuccess && checkFull.IsUpdateAvailable && !checkFull.IsIncrementalUpdate,
                "Mismatched .cef-stamp must select full app+runtime update.");
            Assert(checkFull.DownloadBytes == appZipBytes.Length + runtimeZipBytes.Length,
                "Full check must report combined app+runtime download bytes.");

            var applyFull = await fullSvc.PrepareAndLaunchUpdateAsync(checkFull);
            Assert(applyFull.IsSuccess, $"Full prepare failed: {applyFull.ErrorMessage}");
            Assert(appHits == 2 && runtimeHits == 1, $"Runtime upgrade must download both archives (appHits={appHits}, runtimeHits={runtimeHits}).");

            var fullSession = JsonSerializer.Deserialize<UpdateSession>(File.ReadAllText(fullSvc.LastPreparedSessionPath!))!;
            preparedDirs.Add(Path.GetDirectoryName(fullSvc.LastPreparedSessionPath!)!);
            Assert(fullSession.ReplaceBrowserRuntime, "Runtime upgrade session must set ReplaceBrowserRuntime=true.");
            Assert(!fullSession.PreservePaths.Contains("BrowserRuntime", StringComparer.OrdinalIgnoreCase),
                "Runtime upgrade session must not preserve old BrowserRuntime.");
            Assert(File.ReadAllText(Path.Combine(fullSession.StagingDirectory, "BrowserRuntime", ".cef-stamp")) == "cef-stamp-2026-v2",
                "Runtime archive must extract BrowserRuntime/.cef-stamp into staging.");
        }
        finally
        {
            foreach (var dir in preparedDirs) { try { Directory.Delete(dir, recursive: true); } catch { } }
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static async Task VerifyTamperedManifestRejectedAndFallbackWorksAsync()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubPem = signingKey.ExportSubjectPublicKeyInfoPem();

        var manifestBytes = BuildManifestBytes("1.12.0", "1.12.0", "linux-x64", "app.zip", "abc", 10, "s1", "rt.zip", "def", 20);
        var validSig = SignDerBase64(signingKey, manifestBytes);
        var tamperedBytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(manifestBytes).Replace("1.12.0", "1.12.9", StringComparison.Ordinal));

        Assert(AppUpdateService.VerifyManifestSignature(manifestBytes, validSig, pubPem), "Valid DER ECDSA-P256 signature must verify.");
        Assert(!AppUpdateService.VerifyManifestSignature(tamperedBytes, validSig, pubPem), "Tampered manifest must fail signature verification.");

        // HTTP mirror with tampered manifest must be rejected (no fallback configured -> fails closed).
        using var tamperedHandler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith(".sig", StringComparison.Ordinal))
                return TextResponse(validSig);
            return BytesResponse(tamperedBytes, "application/json");
        });
        using var failClosedSvc = new AppUpdateService(
            Log.Logger,
            primaryManifestUrl: "http://mirror.invalid/latest/update-manifest.json",
            githubLatestReleaseApiUrl: null,
            publicSigningKeyPem: pubPem,
            currentVersionOverride: "1.11.0",
            httpHandler: tamperedHandler);
        var rejected = await failClosedSvc.CheckForUpdatesAsync();
        Assert(!rejected.IsSuccess && rejected.ErrorMessage.Contains("signature", StringComparison.OrdinalIgnoreCase),
            $"Tampered HTTP manifest must be rejected (got: {rejected.ErrorMessage}).");

        // Primary mirror down (503) -> automatically falls back to GitHub Release with valid signature!
        var ghReleaseJson = JsonSerializer.Serialize(new
        {
            tag_name = "1.12.0",
            html_url = "https://github.com/mehaifeng/AthenaAgent/releases/tag/1.12.0",
            body = "Release notes from GitHub",
            published_at = "2026-12-01T08:00:00Z",
            assets = new[]
            {
                new { name = "update-manifest.json", browser_download_url = "https://github.invalid/releases/download/1.12.0/update-manifest.json" },
                new { name = "update-manifest.json.sig", browser_download_url = "https://github.invalid/releases/download/1.12.0/update-manifest.json.sig" }
            }
        });
        using var fallbackHandler = new StubHttpHandler(req =>
        {
            var u = req.RequestUri!.AbsoluteUri;
            if (u.StartsWith("http://mirror.invalid/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (u.Contains("api.github.invalid", StringComparison.Ordinal))
                return TextResponse(ghReleaseJson, "application/json");
            if (u.EndsWith("update-manifest.json", StringComparison.Ordinal))
                return BytesResponse(manifestBytes, "application/json");
            if (u.EndsWith("update-manifest.json.sig", StringComparison.Ordinal))
                return TextResponse(validSig);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var fallbackSvc = new AppUpdateService(
            Log.Logger,
            primaryManifestUrl: "http://mirror.invalid/latest/update-manifest.json",
            githubLatestReleaseApiUrl: "https://api.github.invalid/repos/mehaifeng/AthenaAgent/releases/latest",
            publicSigningKeyPem: pubPem,
            currentVersionOverride: "1.11.0",
            packageKeyOverride: "linux-x64",
            httpHandler: fallbackHandler);
        var fbResult = await fallbackSvc.CheckForUpdatesAsync();
        Assert(fbResult.IsSuccess && fbResult.IsUpdateAvailable && fbResult.SourceName == "GitHub",
            $"Fallback to GitHub should succeed when primary mirror returns 503 (got: {fbResult.ErrorMessage}).");
    }

    private static async Task VerifyRangeResumeAndMirror503FailoverAsync()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubPem = signingKey.ExportSubjectPublicKeyInfoPem();

        var root = Directory.CreateTempSubdirectory("athena-update-resume-");
        var preparedDirs = new List<string>();
        try
        {
            var installDir = Path.Combine(root.FullName, "install");
            Directory.CreateDirectory(Path.Combine(installDir, "BrowserRuntime"));
            File.WriteAllText(Path.Combine(installDir, "BrowserRuntime", ".cef-stamp"), "same-stamp");

            var bigPayload = new string('A', 240_000);
            var appZipBytes = BuildZipBytes(new Dictionary<string, string>
            {
                ["Athena.UI.dll"] = bigPayload,
                ["updater/" + (OperatingSystem.IsWindows() ? "Athena.Updater.exe" : "Athena.Updater")] = "updater-bin"
            });
            var appSha = Sha256Hex(appZipBytes);
            var manifestBytes = BuildManifestBytes("1.12.0", "1.12.0", "linux-x64",
                "Athena-app-linux-x64.zip", appSha, appZipBytes.Length,
                "same-stamp", "Athena-runtime-linux-x64.zip", "unused", 100);
            var sigBase64 = SignDerBase64(signingKey, manifestBytes);

            // 1. Test HTTP Range resume after mid-stream truncation on primary mirror.
            var mirrorDownloadAttempts = 0;
            var sawRangeHeader = false;
            var splitAt = appZipBytes.Length / 2;

            using var resumeHandler = new StubHttpHandler(req =>
            {
                var u = req.RequestUri!.AbsoluteUri;
                if (u.EndsWith("/update-manifest.json", StringComparison.Ordinal))
                    return BytesResponse(manifestBytes, "application/json");
                if (u.EndsWith("/update-manifest.json.sig", StringComparison.Ordinal))
                    return TextResponse(sigBase64);
                if (u.EndsWith("/Athena-app-linux-x64.zip", StringComparison.Ordinal))
                {
                    mirrorDownloadAttempts++;
                    if (mirrorDownloadAttempts == 1)
                    {
                        // Deliver first half then truncate stream while advertising full Content-Length.
                        var resp = new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new TruncatedContent(appZipBytes[..splitAt], appZipBytes.Length)
                        };
                        return resp;
                    }

                    var range = req.Headers.Range?.Ranges.FirstOrDefault();
                    if (range?.From is { } from && from == splitAt)
                    {
                        sawRangeHeader = true;
                        var tail = appZipBytes[(int)from..];
                        var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                        {
                            Content = new ByteArrayContent(tail)
                        };
                        resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, appZipBytes.Length - 1, appZipBytes.Length);
                        resp.Content.Headers.ContentLength = tail.Length;
                        return resp;
                    }
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var resumeSvc = new AppUpdateService(
                Log.Logger,
                primaryManifestUrl: "http://mirror.invalid/latest/update-manifest.json",
                githubLatestReleaseApiUrl: null,
                publicSigningKeyPem: pubPem,
                installDirectoryOverride: installDir,
                currentVersionOverride: "1.11.0",
                packageKeyOverride: "linux-x64",
                browserRuntimeValidator: _ => true,
                httpHandler: resumeHandler,
                launchUpdaterProcess: false);

            var check = await resumeSvc.CheckForUpdatesAsync();
            var apply = await resumeSvc.PrepareAndLaunchUpdateAsync(check);
            if (!string.IsNullOrEmpty(resumeSvc.LastPreparedSessionPath))
                preparedDirs.Add(Path.GetDirectoryName(resumeSvc.LastPreparedSessionPath)!);
            Assert(apply.IsSuccess && sawRangeHeader && mirrorDownloadAttempts == 2,
                $"HTTP Range resume must recover from mid-stream truncation (ok={apply.IsSuccess}, range={sawRangeHeader}, attempts={mirrorDownloadAttempts}, err={apply.ErrorMessage}).");

            // 2. Test HTTP 503 on primary mirror package -> automatic failover to GitHub download URL with same SHA-256!
            var fallbackDownloadHits = 0;
            using var failoverHandler = new StubHttpHandler(req =>
            {
                var u = req.RequestUri!.AbsoluteUri;
                if (u == "http://mirror.invalid/latest/update-manifest.json")
                    return BytesResponse(manifestBytes, "application/json");
                if (u == "http://mirror.invalid/latest/update-manifest.json.sig")
                    return TextResponse(sigBase64);
                if (u == "http://mirror.invalid/latest/Athena-app-linux-x64.zip")
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (u == "https://gh-dl.invalid/1.12.0/Athena-app-linux-x64.zip")
                {
                    fallbackDownloadHits++;
                    return BytesResponse(appZipBytes, "application/zip");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var failoverSvc = new AppUpdateService(
                Log.Logger,
                primaryManifestUrl: "http://mirror.invalid/latest/update-manifest.json",
                githubLatestReleaseApiUrl: "https://api.github.invalid/latest",
                publicSigningKeyPem: pubPem,
                installDirectoryOverride: installDir,
                currentVersionOverride: "1.11.0",
                packageKeyOverride: "linux-x64",
                browserRuntimeValidator: _ => true,
                httpHandler: failoverHandler,
                launchUpdaterProcess: false,
                githubDownloadBaseUrl: "https://gh-dl.invalid/");

            var check2 = await failoverSvc.CheckForUpdatesAsync();
            var apply2 = await failoverSvc.PrepareAndLaunchUpdateAsync(check2);
            if (!string.IsNullOrEmpty(failoverSvc.LastPreparedSessionPath))
                preparedDirs.Add(Path.GetDirectoryName(failoverSvc.LastPreparedSessionPath)!);
            Assert(apply2.IsSuccess && fallbackDownloadHits == 1,
                $"Mirror 503 on package must fail over to GitHub download URL (ok={apply2.IsSuccess}, fallbackHits={fallbackDownloadHits}, err={apply2.ErrorMessage}).");
        }
        finally
        {
            foreach (var dir in preparedDirs) { try { Directory.Delete(dir, recursive: true); } catch { } }
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static async Task VerifyFileLevelHttpRangeDeltaAndFallbackAsync()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubPem = signingKey.ExportSubjectPublicKeyInfoPem();

        var root = Directory.CreateTempSubdirectory("athena-update-delta-");
        var preparedDirs = new List<string>();
        try
        {
            var updaterName = OperatingSystem.IsWindows() ? "Athena.Updater.exe" : "Athena.Updater";
            // Use incompressible pseudo-random bytes so Assets/Dep stay large in compressed form
            // and delta savings are dramatic (>90%).
            var rng = new Random(1337);
            var bigAssetsBytes = new byte[220_000];
            var bigDepBytes = new byte[180_000];
            rng.NextBytes(bigAssetsBytes);
            rng.NextBytes(bigDepBytes);
            var updaterBytes = Encoding.UTF8.GetBytes("unchanged-trimmed-updater-binary");
            var newAppDllBytes = Encoding.UTF8.GetBytes("changed-athena-ui-v2-" + new string('X', 2048));
            var newBridgeBytes = Encoding.UTF8.GetBytes("changed-cef-bridge-v2");
            var skippedSkillBytes = Encoding.UTF8.GetBytes("builtin-skill-preserved");

            var (appZipBytes, indexGzBytes) = BuildIndexedZip(new Dictionary<string, (byte[] Data, int Mode)>
            {
                ["Athena.Assets.dll"] = (bigAssetsBytes, 0x1A4),
                ["Athena.UI.dll"] = (newAppDllBytes, 0x1A4),
                ["AthenaData/Skills/demo/SKILL.md"] = (skippedSkillBytes, 0x1A4),
                ["CefBridge/libathena_cef_bridge.so"] = (newBridgeBytes, 0x1A4),
                ["LargeDep.dll"] = (bigDepBytes, 0x1A4),
                [$"updater/{updaterName}"] = (updaterBytes, 0x1ED),
            });

            var appSha = Sha256Hex(appZipBytes);
            var idxSha = Sha256Hex(indexGzBytes);
            var manifestBytes = BuildManifestBytes(
                version: "1.13.5",
                tag: "1.13.5",
                packageKey: "linux-x64",
                appFileName: "Athena-app-linux-x64.zip",
                appSha: appSha,
                appSize: appZipBytes.Length,
                runtimeStamp: "cef-sdk-v2",
                runtimeFileName: "Athena-runtime-linux-x64.tar.gz",
                runtimeSha: "unused",
                runtimeSize: 100_000,
                appIndexFileName: "Athena-app-linux-x64.index.json.gz",
                appIndexSha: idxSha,
                appIndexSize: indexGzBytes.Length);
            var sigBase64 = SignDerBase64(signingKey, manifestBytes);

            // Populate local installDir with unchanged Assets/Dep/updater, old Athena.UI.dll & old bridge, and an obsolete file.
            var installDir = Path.Combine(root.FullName, "install");
            Directory.CreateDirectory(Path.Combine(installDir, "BrowserRuntime"));
            Directory.CreateDirectory(Path.Combine(installDir, "updater"));
            File.WriteAllBytes(Path.Combine(installDir, "Athena.Assets.dll"), bigAssetsBytes);
            File.WriteAllBytes(Path.Combine(installDir, "LargeDep.dll"), bigDepBytes);
            File.WriteAllBytes(Path.Combine(installDir, "updater", updaterName), updaterBytes);
            File.WriteAllBytes(Path.Combine(installDir, "Athena.UI.dll"), Encoding.UTF8.GetBytes("old-athena-ui-v1"));
            File.WriteAllBytes(Path.Combine(installDir, "BrowserRuntime", ".cef-stamp"), Encoding.UTF8.GetBytes("cef-sdk-v2"));
            File.WriteAllBytes(Path.Combine(installDir, "BrowserRuntime", "libathena_cef_bridge.so"), Encoding.UTF8.GetBytes("old-bridge-v1"));
            File.WriteAllBytes(Path.Combine(installDir, "ObsoleteOld.dll"), Encoding.UTF8.GetBytes("removed-in-v2"));
            File.WriteAllText(Path.Combine(installDir, ".athena-installed-files.json"),
                JsonSerializer.Serialize(new { format = 1, version = "1.13.4", files = new[] { "Athena.Assets.dll", "Athena.UI.dll", "LargeDep.dll", "ObsoleteOld.dll", $"updater/{updaterName}" } }));

            // Case 1: Mirror supports HTTP 206 Range -> downloads ONLY changed byte ranges!
            long totalRangeBytesSent = 0;
            var fullZipHits = 0;
            var rangeHits = 0;
            using var rangeHandler = new StubHttpHandler(req =>
            {
                var u = req.RequestUri!.AbsoluteUri;
                if (u.EndsWith("/update-manifest.json", StringComparison.Ordinal))
                    return BytesResponse(manifestBytes, "application/json");
                if (u.EndsWith("/update-manifest.json.sig", StringComparison.Ordinal))
                    return TextResponse(sigBase64);
                if (u.EndsWith("/Athena-app-linux-x64.index.json.gz", StringComparison.Ordinal))
                    return BytesResponse(indexGzBytes, "application/gzip");
                if (u.EndsWith("/Athena-app-linux-x64.zip", StringComparison.Ordinal))
                {
                    var range = req.Headers.Range?.Ranges.FirstOrDefault();
                    if (range is { From: { } from, To: { } to })
                    {
                        rangeHits++;
                        var slice = appZipBytes[(int)from..((int)to + 1)];
                        totalRangeBytesSent += slice.Length;
                        var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                        {
                            Content = new ByteArrayContent(slice)
                        };
                        resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, appZipBytes.Length);
                        resp.Content.Headers.ContentLength = slice.Length;
                        return resp;
                    }
                    fullZipHits++;
                    return BytesResponse(appZipBytes, "application/zip");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var deltaSvc = new AppUpdateService(
                Log.Logger,
                primaryManifestUrl: "http://mirror.invalid/latest/update-manifest.json",
                githubLatestReleaseApiUrl: null,
                publicSigningKeyPem: pubPem,
                installDirectoryOverride: installDir,
                currentVersionOverride: "1.13.4",
                packageKeyOverride: "linux-x64",
                browserRuntimeValidator: _ => true,
                httpHandler: rangeHandler,
                launchUpdaterProcess: false);

            var check = await deltaSvc.CheckForUpdatesAsync();
            Assert(check.IsSuccess && check.IsUpdateAvailable, $"Delta check failed: {check.ErrorMessage}");
            Assert(check.IsIncrementalUpdate && check.IsFileDeltaUpdate, "Delta check must detect file-level incremental update.");
            Assert(check.DownloadBytes is > 0 && check.DownloadBytes < appZipBytes.Length / 10,
                $"Delta DownloadBytes ({check.DownloadBytes}) must be < 10% of full app zip ({appZipBytes.Length}).");

            var apply = await deltaSvc.PrepareAndLaunchUpdateAsync(check);
            if (!string.IsNullOrEmpty(deltaSvc.LastPreparedSessionPath))
                preparedDirs.Add(Path.GetDirectoryName(deltaSvc.LastPreparedSessionPath)!);
            Assert(apply.IsSuccess, $"Delta prepare failed: {apply.ErrorMessage}");
            Assert(fullZipHits == 0 && rangeHits >= 1, $"Delta must use HTTP Range exclusively (rangeHits={rangeHits}, fullZipHits={fullZipHits}).");
            Assert(totalRangeBytesSent < appZipBytes.Length / 10,
                $"Transferred range bytes ({totalRangeBytesSent}) must be far smaller than full zip ({appZipBytes.Length}).");

            var session = JsonSerializer.Deserialize<UpdateSession>(File.ReadAllText(deltaSvc.LastPreparedSessionPath!))!;
            Assert(session.IsDeltaStaging, "Session must mark IsDeltaStaging=true.");
            Assert(File.ReadAllBytes(Path.Combine(session.StagingDirectory, "Athena.UI.dll")).SequenceEqual(newAppDllBytes),
                "Changed Athena.UI.dll must be extracted cleanly into staging.");
            Assert(File.ReadAllBytes(Path.Combine(session.StagingDirectory, "CefBridge", "libathena_cef_bridge.so")).SequenceEqual(newBridgeBytes),
                "Changed CefBridge binary must be staged.");
            Assert(!File.Exists(Path.Combine(session.StagingDirectory, "Athena.Assets.dll")),
                "Unchanged Athena.Assets.dll must not be downloaded into delta staging.");
            Assert(!File.Exists(Path.Combine(session.StagingDirectory, "LargeDep.dll")),
                "Unchanged LargeDep.dll must not be downloaded into delta staging.");
            Assert(File.ReadAllBytes(Path.Combine(session.StagingDirectory, "updater", updaterName)).SequenceEqual(updaterBytes),
                "Unchanged updater must be copied locally from installDir into staging.");
            Assert(session.DeleteRelativePaths.Contains("ObsoleteOld.dll", StringComparer.Ordinal),
                "Removed file from previous manifest must be scheduled in DeleteRelativePaths.");

            // Case 2: Tampered Range payload must fail SHA-256 verification cleanly.
            using var tamperHandler = new StubHttpHandler(req =>
            {
                var u = req.RequestUri!.AbsoluteUri;
                if (u.EndsWith("/update-manifest.json", StringComparison.Ordinal))
                    return BytesResponse(manifestBytes, "application/json");
                if (u.EndsWith("/update-manifest.json.sig", StringComparison.Ordinal))
                    return TextResponse(sigBase64);
                if (u.EndsWith("/Athena-app-linux-x64.index.json.gz", StringComparison.Ordinal))
                    return BytesResponse(indexGzBytes, "application/gzip");
                if (u.EndsWith("/Athena-app-linux-x64.zip", StringComparison.Ordinal) && req.Headers.Range?.Ranges.FirstOrDefault() is { From: { } f, To: { } t })
                {
                    var corrupted = appZipBytes[(int)f..((int)t + 1)].ToArray();
                    corrupted[^1] ^= 0xFF;
                    var resp = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(corrupted) };
                    resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(f, t, appZipBytes.Length);
                    resp.Content.Headers.ContentLength = corrupted.Length;
                    return resp;
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var tamperSvc = new AppUpdateService(
                Log.Logger,
                primaryManifestUrl: "http://mirror.invalid/latest/update-manifest.json",
                githubLatestReleaseApiUrl: null,
                publicSigningKeyPem: pubPem,
                installDirectoryOverride: installDir,
                currentVersionOverride: "1.13.4",
                packageKeyOverride: "linux-x64",
                browserRuntimeValidator: _ => true,
                httpHandler: tamperHandler,
                launchUpdaterProcess: false);
            var tamperCheck = await tamperSvc.CheckForUpdatesAsync();
            var tamperApply = await tamperSvc.PrepareAndLaunchUpdateAsync(tamperCheck);
            Assert(!tamperApply.IsSuccess, "Corrupted Range chunk must fail verification.");

            // Case 3: Mirror ignores Range (returns 200 OK) -> automatically falls back to full app zip and succeeds!
            var fallbackFullHits = 0;
            using var noRangeHandler = new StubHttpHandler(req =>
            {
                var u = req.RequestUri!.AbsoluteUri;
                if (u.EndsWith("/update-manifest.json", StringComparison.Ordinal))
                    return BytesResponse(manifestBytes, "application/json");
                if (u.EndsWith("/update-manifest.json.sig", StringComparison.Ordinal))
                    return TextResponse(sigBase64);
                if (u.EndsWith("/Athena-app-linux-x64.index.json.gz", StringComparison.Ordinal))
                    return BytesResponse(indexGzBytes, "application/gzip");
                if (u.EndsWith("/Athena-app-linux-x64.zip", StringComparison.Ordinal))
                {
                    if (req.Headers.Range == null) fallbackFullHits++;
                    return BytesResponse(appZipBytes, "application/zip");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var noRangeSvc = new AppUpdateService(
                Log.Logger,
                primaryManifestUrl: "http://mirror.invalid/latest/update-manifest.json",
                githubLatestReleaseApiUrl: null,
                publicSigningKeyPem: pubPem,
                installDirectoryOverride: installDir,
                currentVersionOverride: "1.13.4",
                packageKeyOverride: "linux-x64",
                browserRuntimeValidator: _ => true,
                httpHandler: noRangeHandler,
                launchUpdaterProcess: false);
            var fbCheck = await noRangeSvc.CheckForUpdatesAsync();
            var fbApply = await noRangeSvc.PrepareAndLaunchUpdateAsync(fbCheck);
            if (!string.IsNullOrEmpty(noRangeSvc.LastPreparedSessionPath))
                preparedDirs.Add(Path.GetDirectoryName(noRangeSvc.LastPreparedSessionPath)!);
            Assert(fbApply.IsSuccess && fallbackFullHits == 1,
                $"200 OK response to Range must fall back cleanly to full zip (ok={fbApply.IsSuccess}, fullHits={fallbackFullHits}, err={fbApply.ErrorMessage}).");
            var fbSession = JsonSerializer.Deserialize<UpdateSession>(File.ReadAllText(noRangeSvc.LastPreparedSessionPath!))!;
            Assert(!fbSession.IsDeltaStaging, "Fallback to full zip must set IsDeltaStaging=false.");
        }
        finally
        {
            foreach (var dir in preparedDirs) { try { Directory.Delete(dir, recursive: true); } catch { } }
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static void VerifyZipPreservesUnixExecutableMode()
    {
        if (OperatingSystem.IsWindows()) return;

        var root = Directory.CreateTempSubdirectory("athena-zip-mode-");
        try
        {
            var zipPath = Path.Combine(root.FullName, "app.zip");
            var extractDir = Path.Combine(root.FullName, "out");
            using (var fs = File.Create(zipPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("updater/Athena.Updater");
                entry.ExternalAttributes = unchecked((int)((0x8000 | 0x1ED) << 16));
                using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
                w.Write("#!/bin/sh\necho ok\n");
            }

            ZipFile.ExtractToDirectory(zipPath, extractDir, true);
            var extracted = Path.Combine(extractDir, "updater", "Athena.Updater");
            var mode = File.GetUnixFileMode(extracted);
            Assert((mode & UnixFileMode.UserExecute) != 0,
                $"ZipFile.ExtractToDirectory must restore Unix +x for 1.13.4 updater compatibility (got {mode}).");
        }
        finally
        {
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static (byte[] ZipBytes, byte[] IndexGzBytes) BuildIndexedZip(Dictionary<string, (byte[] Data, int Mode)> files)
    {
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (path, (data, mode)) in files.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
                    entry.ExternalAttributes = unchecked((int)((0x8000 | mode) << 16));
                    using var s = entry.Open();
                    s.Write(data, 0, data.Length);
                }
            }
            zipBytes = ms.ToArray();
        }

        // Parse local file headers sequentially from the generated zip to build an exact format-1 index.
        var indexEntries = new List<object>();
        var pos = 0;
        while (pos + 30 <= zipBytes.Length && BitConverter.ToUInt32(zipBytes, pos) == 0x04034B50)
        {
            var method = BitConverter.ToUInt16(zipBytes, pos + 8);
            var compSize = BitConverter.ToUInt32(zipBytes, pos + 18);
            var uncompSize = BitConverter.ToUInt32(zipBytes, pos + 22);
            var nameLen = BitConverter.ToUInt16(zipBytes, pos + 26);
            var extraLen = BitConverter.ToUInt16(zipBytes, pos + 28);
            var name = Encoding.UTF8.GetString(zipBytes, pos + 30, nameLen);
            var dataOffset = pos + 30 + nameLen + extraLen;

            // ZipArchive with non-seekable/data-descriptor flags may zero sizes in LFH; use actual zip central dir via ZipArchive.
            if (compSize == 0 && uncompSize == 0 && files.TryGetValue(name, out var known) && known.Data.Length > 0)
            {
                throw new InvalidOperationException("Unexpected data descriptor in seekable MemoryStream zip.");
            }

            var meta = files[name];
            indexEntries.Add(new
            {
                path = name,
                sha256 = Sha256Hex(meta.Data),
                size = (long)meta.Data.Length,
                offset = (long)dataOffset,
                compressedSize = (long)compSize,
                method = (int)method,
                mode = meta.Mode
            });
            pos = dataOffset + (int)compSize;
        }

        var indexJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = 1,
            archive = "Athena-app-linux-x64.zip",
            archiveSha256 = Sha256Hex(zipBytes),
            archiveSize = (long)zipBytes.Length,
            files = indexEntries
        });

        using var gzMs = new MemoryStream();
        using (var gz = new GZipStream(gzMs, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(indexJson, 0, indexJson.Length);
        }
        return (zipBytes, gzMs.ToArray());
    }

    private static byte[] BuildManifestBytes(
        string version, string tag, string packageKey,
        string appFileName, string appSha, long appSize,
        string runtimeStamp, string runtimeFileName, string runtimeSha, long runtimeSize,
        string? appIndexFileName = null, string? appIndexSha = null, long? appIndexSize = null)
    {
        var pkg = new Dictionary<string, object>
        {
            ["url"] = $"https://github.com/mehaifeng/AthenaAgent/releases/download/{tag}/Athena-{packageKey}.zip",
            ["sha256"] = appSha,
            ["size"] = appSize + runtimeSize,
            ["archiveType"] = "zip",
            ["entryExecutable"] = "Athena.UI",
            ["app"] = new { url = appFileName, sha256 = appSha, size = appSize, archiveType = "zip" },
            ["runtime"] = new { version = "158.0.6", stamp = runtimeStamp, url = runtimeFileName, sha256 = runtimeSha, size = runtimeSize, archiveType = "zip" }
        };
        if (!string.IsNullOrWhiteSpace(appIndexFileName) && !string.IsNullOrWhiteSpace(appIndexSha) && appIndexSize.HasValue)
        {
            pkg["appIndex"] = new { url = appIndexFileName, sha256 = appIndexSha, size = appIndexSize.Value };
        }

        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            version,
            tag,
            publishedAt = "2026-12-01T08:00:00Z",
            releaseNotes = "## Test release",
            releaseNotesUrl = $"https://github.com/mehaifeng/AthenaAgent/releases/tag/{tag}",
            preservePaths = new[] { "AthenaData" },
            packages = new Dictionary<string, object> { [packageKey] = pkg }
        });
        return Encoding.UTF8.GetBytes(json);
    }

    private static string SignDerBase64(ECDsa key, byte[] payload)
    {
        var derSig = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return Convert.ToBase64String(derSig);
    }

    private static byte[] BuildZipBytes(Dictionary<string, string> entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static HttpResponseMessage BytesResponse(byte[] bytes, string mediaType)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        resp.Content.Headers.ContentLength = bytes.Length;
        return resp;
    }

    private static HttpResponseMessage TextResponse(string text, string mediaType = "text/plain")
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, mediaType) };
        return resp;
    }

    private static async Task VerifyAutoCheckConfigPersistenceAndServiceFlowAsync()
    {
        // 1. Default AppConfig enables AutoCheckUpdates, and legacy v8 config.json without the field defaults to true without rewriting on load.
        var fresh = new AppConfig();
        Assert(fresh.AutoCheckUpdates, "AppConfig.AutoCheckUpdates must default to true.");

        var tempDir = Directory.CreateTempSubdirectory("athena-autoupdate-cfg-");
        try
        {
            var pathService = new TempPlatformPathService(tempDir.FullName);
            var cfgPath = pathService.GetConfigFilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);
            var legacyV8Json = """{"configSchemaVersion":8,"theme":"Dark","language":"zh-CN","aiModels":{"computerUse":{}}}""";
            File.WriteAllText(cfgPath, legacyV8Json);

            var configService = new ConfigService(pathService);
            var loaded = configService.Load();
            Assert(loaded.AutoCheckUpdates, "Legacy v8 config.json missing autoCheckUpdates must default to true.");
            Assert(File.ReadAllText(cfgPath) == legacyV8Json,
                "Loading a valid v8 config.json without autoCheckUpdates must not needlessly rewrite disk.");

            loaded.AutoCheckUpdates = false;
            await configService.SaveAsync(loaded);
            var savedText = File.ReadAllText(cfgPath);
            Assert(savedText.Contains("\"autoCheckUpdates\": false", StringComparison.Ordinal),
                $"Saving config must persist autoCheckUpdates=false (got: {savedText}).");
            var reloaded = new ConfigService(pathService).Load();
            Assert(!reloaded.AutoCheckUpdates, "Reloading saved config must preserve AutoCheckUpdates=false.");

            // 2. Service lifecycle: automatic detection, background OS notification dedup, dismiss keeps badge, new version re-prompts, disabling clears & pauses.
            loaded.AutoCheckUpdates = true;
            await configService.SaveAsync(loaded);

            var stubUpdate = new StubUpdateService("1.13.4")
            {
                NextCheckResult = MakeAvailableResult("1.13.4", "1.14.0", "## Highlights\n- Faster startup")
            };
            var stubNotifications = new RecordingSystemNotificationService();
            var stubForeground = new StubForegroundProbe { IsForeground = false };

            using var autoSvc = new AutoUpdateCheckService(
                stubUpdate,
                configService,
                Log.Logger,
                stubNotifications,
                stubForeground,
                localizationService: null,
                startupDelay: TimeSpan.FromMilliseconds(20),
                checkInterval: TimeSpan.FromHours(6),
                reEnableDelay: TimeSpan.FromMilliseconds(20));

            autoSvc.Start();
            await WaitForConditionAsync(() => autoSvc.AvailableUpdate != null, TimeSpan.FromSeconds(5),
                "AutoUpdateCheckService did not detect available update after startup delay.");

            Assert(autoSvc.IsPromptVisible, "Newly detected update must show in-app prompt card.");
            Assert(autoSvc.HasUnreadUpdateBadge, "Newly detected update must enable settings badge.");
            await WaitForConditionAsync(() => stubNotifications.Shown.Count == 1, TimeSpan.FromSeconds(3),
                "Background update detection must post one OS notification.");
            Assert(stubNotifications.Shown[0].Key == AutoUpdateCheckService.UpdateNotificationKey,
                "OS update notification must use the stable deduplication key.");

            // Dismissing the card keeps the badge and withdraws the OS notification; re-checking the same version must not re-show card or re-notify.
            autoSvc.DismissPromptForCurrentVersion();
            Assert(!autoSvc.IsPromptVisible, "Dismissing update prompt must hide floating card.");
            Assert(autoSvc.HasUnreadUpdateBadge, "Dismissing update prompt must retain settings red dot.");
            await WaitForConditionAsync(() => stubNotifications.WithdrawnKeys.Contains(AutoUpdateCheckService.UpdateNotificationKey),
                TimeSpan.FromSeconds(3), "Dismissing update prompt must withdraw OS notification.");

            await autoSvc.CheckNowAsync(isAutomatic: true);
            Assert(!autoSvc.IsPromptVisible, "Re-checking the same dismissed version must not re-pop the prompt card.");
            Assert(stubNotifications.Shown.Count == 1, "Re-checking the same version must not send duplicate OS notifications.");

            // A newer version (1.15.0) must re-show the prompt card and notify once when in background.
            stubUpdate.NextCheckResult = MakeAvailableResult("1.13.4", "1.15.0", "## 1.15.0\n- New features");
            await autoSvc.CheckNowAsync(isAutomatic: true);
            Assert(autoSvc.IsPromptVisible && autoSvc.AvailableUpdate?.LatestVersion == "1.15.0",
                "A newer release version must re-show the prompt card.");
            await WaitForConditionAsync(() => stubNotifications.Shown.Count == 2, TimeSpan.FromSeconds(3),
                "A newer release version in background must send a fresh OS notification.");

            // Turning off AutoCheckUpdates clears state, withdraws OS notification, and skips further automatic checks.
            var checksBeforeDisable = stubUpdate.CheckCallCount;
            loaded.AutoCheckUpdates = false;
            await configService.SaveAsync(loaded);
            Assert(autoSvc.AvailableUpdate == null && !autoSvc.IsPromptVisible && !autoSvc.HasUnreadUpdateBadge,
                "Disabling AutoCheckUpdates must clear auto-update prompt and badge.");
            await autoSvc.CheckNowAsync(isAutomatic: true);
            Assert(stubUpdate.CheckCallCount == checksBeforeDisable,
                "Automatic check must be skipped while AutoCheckUpdates is disabled.");

            // Turning AutoCheckUpdates back on automatically re-checks and surfaces the update.
            loaded.AutoCheckUpdates = true;
            await configService.SaveAsync(loaded);
            await WaitForConditionAsync(() => autoSvc.AvailableUpdate?.LatestVersion == "1.15.0", TimeSpan.FromSeconds(5),
                "Re-enabling AutoCheckUpdates must schedule a fresh check.");

            // Automatic network failure must fail silently without clearing an already-detected update.
            stubUpdate.NextCheckResult = new UpdateCheckResult
            {
                IsSuccess = false,
                CurrentVersion = "1.13.4",
                ErrorMessage = "Simulated timeout"
            };
            var failedAuto = await autoSvc.CheckNowAsync(isAutomatic: true);
            Assert(failedAuto is { IsSuccess: false } && autoSvc.AvailableUpdate?.LatestVersion == "1.15.0",
                "Failed automatic check must fail silently without wiping existing valid update state.");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { /* temporary test dir cleanup */ }
        }
    }

    private static async Task VerifyDesktopForegroundProbeIsCrossThreadSafeAsync()
    {
        var probe = new Athena.UI.Services.Platform.DesktopAppForegroundProbe();
        // Reading IsForeground from a background ThreadPool thread must never throw Avalonia VerifyAccess.
        var backgroundRead = await Task.Run(() => probe.IsForeground);
        Assert(!backgroundRead || backgroundRead, "Background read must complete without throwing.");

        var tempDir = Directory.CreateTempSubdirectory("athena-probe-thread-");
        try
        {
            var configService = new ConfigService(new TempPlatformPathService(tempDir.FullName));
            var stubUpdate = new StubUpdateService("1.13.4")
            {
                NextCheckResult = MakeAvailableResult("1.13.4", "1.14.0", "## Release")
            };
            var stubNotifications = new RecordingSystemNotificationService();
            using var autoSvc = new AutoUpdateCheckService(
                stubUpdate,
                configService,
                Log.Logger,
                stubNotifications,
                probe,
                localizationService: null,
                startupDelay: TimeSpan.FromMilliseconds(15),
                checkInterval: TimeSpan.FromHours(6),
                reEnableDelay: TimeSpan.FromMilliseconds(15));

            autoSvc.Start();
            await WaitForConditionAsync(() => autoSvc.AvailableUpdate?.LatestVersion == "1.14.0",
                TimeSpan.FromSeconds(5),
                "Background timer check with real DesktopAppForegroundProbe must succeed without cross-thread UI errors.");
            Assert(autoSvc.IsPromptVisible, "Prompt card must become visible after background timer check with real DesktopAppForegroundProbe.");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { /* temporary test dir cleanup */ }
        }
    }

    private static async Task VerifyAutoUpdatePromptUiAndDialogFlowAsync()
    {
        var localization = Athena.UI.App.Services?.GetService<ILocalizationService>()
            ?? new LocalizationService();
        var previousLanguage = localization.CurrentLanguage;
        var tempDir = Directory.CreateTempSubdirectory("athena-autoupdate-ui-");

        try
        {
            localization.SwitchLanguage("zh-CN");
            var configService = new ConfigService(new TempPlatformPathService(tempDir.FullName));
            using var configSession = new AppConfigurationSession(configService);
            var stubUpdate = new StubUpdateService("1.13.4")
            {
                NextCheckResult = MakeAvailableResult("1.13.4", "1.14.0", "## 更新说明\n- 支持自动检查更新")
            };
            using var autoSvc = new AutoUpdateCheckService(
                stubUpdate,
                configService,
                Log.Logger,
                notifications: null,
                foregroundProbe: new StubForegroundProbe { IsForeground = true },
                localizationService: localization,
                startupDelay: TimeSpan.FromMinutes(10),
                checkInterval: TimeSpan.FromHours(6),
                reEnableDelay: TimeSpan.FromMinutes(10));

            UpdateCheckResult? openedDialogResult = null;
            using var aboutVm = new AboutViewModel(
                localization,
                stubUpdate,
                configSession,
                autoSvc,
                openUpdateDialogAsync: result =>
                {
                    openedDialogResult = result;
                    return Task.CompletedTask;
                });
            using var modePicker = new ToolApprovalModePickerViewModel(configSession, new StubUserInteractionService(), localization);

            using var shell = new MainWindowViewModel(
                null, configService, null, null, null, localization, null, null,
                null, null, null, null, null, null,
                configurationSession: configSession,
                appSettingsFactory: () => new AppSettingsViewModel(configSession, aboutVm, modePicker, localizationService: localization),
                approvalModePicker: modePicker,
                autoUpdateCheckService: autoSvc,
                updateService: stubUpdate,
                openUpdateDialogAsync: result =>
                {
                    openedDialogResult = result;
                    return Task.CompletedTask;
                });

            var window = new MainWindow { DataContext = shell, Width = 1180, Height = 720 };
            try
            {
                window.Show();
                PumpUi();

                var promptCard = window.FindControl<Border>("UpdatePromptCard")
                    ?? throw new InvalidOperationException("MainWindow 缺少右下角更新提示卡片 UpdatePromptCard。");
                var settingsBadge = window.FindControl<Border>("SettingsUpdateBadge")
                    ?? throw new InvalidOperationException("MainWindow 缺少设置按钮更新红点 SettingsUpdateBadge。");
                var laterButton = window.FindControl<Button>("UpdatePromptLaterButton")
                    ?? throw new InvalidOperationException("UpdatePromptCard 缺少稍后按钮 UpdatePromptLaterButton。");
                var viewButton = window.FindControl<Button>("UpdatePromptViewButton")
                    ?? throw new InvalidOperationException("UpdatePromptCard 缺少查看更新按钮 UpdatePromptViewButton。");

                Assert(!promptCard.IsEffectivelyVisible && !settingsBadge.IsEffectivelyVisible,
                    "未检测到更新时，更新卡片和设置红点都应隐藏。");

                // Trigger automatic detection.
                await autoSvc.CheckNowAsync(isAutomatic: true);
                PumpUi();

                Assert(promptCard.IsEffectivelyVisible, "检测到新版本后，主窗口右下角应显示更新提示卡片。");
                Assert(settingsBadge.IsEffectivelyVisible, "检测到新版本后，左下角设置图标应显示更新红点。");
                var versionBadge = window.FindControl<TextBlock>("UpdatePromptVersionBadge")!;
                Assert(versionBadge.Text == "v1.14.0", $"更新卡片版本号应为 v1.14.0（实际为 {versionBadge.Text}）。");

                // Clicking "Later" hides the card while preserving the settings red dot.
                laterButton.Command!.Execute(null);
                PumpUi();
                Assert(!promptCard.IsEffectivelyVisible, "点击「稍后」后更新提示卡片必须隐藏。");
                Assert(settingsBadge.IsEffectivelyVisible, "点击「稍后」后设置图标红点必须保留。");

                // Open App Settings: General checkbox and About section badge + banner + synchronized checkbox.
                shell.OpenAppSettingsCommand.Execute(null);
                PumpUi();
                var settingsView = window.GetVisualDescendants().OfType<AppSettingsView>().Single();
                var settingsVm = (AppSettingsViewModel)settingsView.DataContext!;
                var generalCheckbox = settingsView.GetVisualDescendants().OfType<CheckBox>()
                    .Single(cb => cb.Name == "AutoCheckUpdatesCheckBox");
                Assert(generalCheckbox.IsChecked == true, "应用设置「通用」页的自动检查更新开关应默认勾选。");

                var aboutSection = settingsVm.Sections.Single(s => ReferenceEquals(s.Content, aboutVm));
                Assert(aboutSection.HasBadge, "有可用更新时，设置侧栏「关于与更新」项应显示红点。");

                settingsVm.SelectedSection = aboutSection;
                PumpUi();
                var aboutView = settingsView.GetVisualDescendants().OfType<AboutView>().Single();
                var aboutBanner = aboutView.FindControl<Border>("AboutAvailableUpdateBanner")!;
                var aboutCheckbox = aboutView.FindControl<CheckBox>("AboutAutoCheckUpdatesCheckBox")!;
                Assert(aboutBanner.IsEffectivelyVisible, "「关于与更新」页应展示待更新提示横幅。");
                Assert(aboutCheckbox.IsChecked == true, "「关于与更新」页的自动检查更新开关应默认勾选。");

                // Toggling in About syncs to General/AppConfig; toggling back keeps both in sync.
                aboutCheckbox.IsChecked = false;
                PumpUi();
                Assert(!configSession.Current.AutoCheckUpdates, "取消勾选「关于与更新」中的开关应同步到全局配置。");
                aboutCheckbox.IsChecked = true;
                PumpUi();
                Assert(configSession.Current.AutoCheckUpdates, "重新勾选开关应同步到全局配置。");

                shell.ReturnToConversationCommand.Execute(null);
                PumpUi();

                // Detect a newer version so the card re-appears, then click "View update" to jump directly to update dialog.
                stubUpdate.NextCheckResult = MakeAvailableResult("1.13.4", "1.14.1", "## 1.14.1\n- 性能优化");
                var checksBeforeJump = stubUpdate.CheckCallCount;
                await autoSvc.CheckNowAsync(isAutomatic: true);
                PumpUi();
                Assert(promptCard.IsEffectivelyVisible, "新版本 1.14.1 应重新显示右下角更新提示卡片。");

                var jumpTask = ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)viewButton.Command!).ExecuteAsync(null);
                await jumpTask;
                PumpUi();
                Assert(openedDialogResult?.LatestVersion == "1.14.1",
                    "点击提示卡片「查看更新」必须携带已检测结果直接跳转到更新弹窗。");
                Assert(stubUpdate.CheckCallCount == checksBeforeJump + 1,
                    "点击「查看更新」直接跳转弹窗时不得重复发起联网检查。");
                Assert(!promptCard.IsEffectivelyVisible, "跳转到更新弹窗后，右下角提示卡片应收起。");
            }
            finally
            {
                window.Close();
                PumpUi();
            }

            // Exercise the real UpdateDialogWindow + UpdateDialogViewModel (apply success + permission denied).
            var shutdownCount = 0;
            var applyResultToReturn = new UpdateApplyResult { IsSuccess = true };
            var dialogUpdateSvc = new StubUpdateService("1.13.4")
            {
                PrepareHandler = (check, progress, ct) =>
                {
                    progress?.Report(new UpdateProgressInfo
                    {
                        Stage = UpdateProgressStage.DownloadingPackage,
                        Progress = 0.5,
                        BytesReceived = 2 * 1024 * 1024,
                        TotalBytes = 4 * 1024 * 1024
                    });
                    return Task.FromResult(applyResultToReturn);
                }
            };
            using var dialogVm = new UpdateDialogViewModel(
                MakeAvailableResult("1.13.4", "1.14.1", "## 1.14.1\n- 性能优化"),
                dialogUpdateSvc,
                localization,
                shutdownApplication: () => shutdownCount++);
            var dialogWindow = new UpdateDialogWindow(dialogVm);
            try
            {
                dialogWindow.Show();
                PumpUi();
                var versionSummary = dialogWindow.FindControl<TextBlock>("UpdateDialogVersionSummary")!;
                var releaseNotes = dialogWindow.FindControl<SelectableTextBlock>("UpdateDialogReleaseNotes")!;
                var errorBanner = dialogWindow.FindControl<Border>("UpdateDialogErrorBanner")!;
                Assert(versionSummary.Text == "v1.13.4 → v1.14.1", $"更新弹窗版本对比文案错误：{versionSummary.Text}");
                Assert(releaseNotes.Text?.Contains("性能优化", StringComparison.Ordinal) == true, "更新弹窗必须展示更新内容。");
                Assert(!errorBanner.IsEffectivelyVisible, "初始状态更新弹窗不应显示错误横幅。");

                // First test permission-denied failure stays in dialog and shows error banner.
                applyResultToReturn = new UpdateApplyResult { IsSuccess = false, IsPermissionDenied = true, ErrorMessage = "Access denied" };
                await dialogVm.ApplyUpdateCommand.ExecuteAsync(null);
                PumpUi();
                Assert(shutdownCount == 0 && errorBanner.IsEffectivelyVisible && dialogVm.HasError,
                    "安装权限不足时应在弹窗内展示错误提示且不关闭应用。");

                // Retry with success shuts down the app to launch updater.
                applyResultToReturn = new UpdateApplyResult { IsSuccess = true };
                await dialogVm.ApplyUpdateCommand.ExecuteAsync(null);
                PumpUi();
                Assert(shutdownCount == 1 && !dialogVm.HasError,
                    "点击「立即更新」成功后应清除错误并触发退出以交由更新程序接管。");
            }
            finally
            {
                dialogWindow.Close();
                PumpUi();
            }
        }
        finally
        {
            localization.SwitchLanguage(previousLanguage);
            try { tempDir.Delete(recursive: true); } catch { /* temporary test dir cleanup */ }
        }
    }

    private static UpdateCheckResult MakeAvailableResult(string currentVersion, string latestVersion, string releaseNotes) =>
        new()
        {
            IsSuccess = true,
            IsUpdateAvailable = true,
            CurrentVersion = currentVersion,
            LatestVersion = latestVersion,
            ReleaseTag = latestVersion,
            PublishedAt = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero),
            ReleaseNotes = releaseNotes,
            ReleaseNotesUrl = $"https://github.com/mehaifeng/AthenaAgent/releases/tag/{latestVersion}",
            ManifestDownloadUrl = "http://mirror.invalid/latest/update-manifest.json",
            SourceName = "Direct Mirror",
            IsIncrementalUpdate = true,
            IsFileDeltaUpdate = true,
            DownloadBytes = 4 * 1024 * 1024
        };

    private static void PumpUi()
    {
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitForConditionAsync(Func<bool> predicate, TimeSpan timeout, string failureMessage)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new InvalidOperationException(failureMessage);
            }
            await Task.Delay(15);
        }
    }

    private sealed class TempPlatformPathService(string rootDir) : IPlatformPathService
    {
        public string GetAppDataDirectory() => rootDir;
        public string GetConfigFilePath() => Path.Combine(rootDir, "config.json");
        public string GetLogDirectory() => Path.Combine(rootDir, "Logs");
        public string GetKnowledgeBaseDirectory() => Path.Combine(rootDir, "KnowledgeBase");
        public string GetHistoryDirectory() => Path.Combine(rootDir, "History");
        public string GetPendingArchiveDirectory() => Path.Combine(rootDir, "PendingArchive");
        public string GetAttachmentDirectory() => Path.Combine(rootDir, "Attachments");
        public string GetImageGenerationSessionDirectory() => Path.Combine(rootDir, "ImageSessions");
        public string GetCronTasksFilePath() => Path.Combine(rootDir, "cron-tasks.json");
        public string GetLegacyScheduledTasksFilePath() => Path.Combine(rootDir, "scheduled-tasks.json");
        public string GetVectorStoreFilePath() => Path.Combine(rootDir, "KnowledgeBase", "vectors.db");
        public string GetWorkspacesDirectory() => Path.Combine(rootDir, "Workspaces");
        public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(rootDir, "Workspaces", workspaceId, "Knowledge");
    }

    private sealed class StubUpdateService(string currentVersion) : IUpdateService
    {
        public int CheckCallCount { get; private set; }
        public UpdateCheckResult? NextCheckResult { get; set; }
        public Func<UpdateCheckResult, IProgress<UpdateProgressInfo>?, CancellationToken, Task<UpdateApplyResult>>? PrepareHandler { get; set; }

        public string GetCurrentVersion() => currentVersion;

        public Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
        {
            CheckCallCount++;
            return Task.FromResult(NextCheckResult ?? new UpdateCheckResult
            {
                IsSuccess = true,
                IsUpdateAvailable = false,
                CurrentVersion = currentVersion,
                LatestVersion = currentVersion
            });
        }

        public Task<UpdateApplyResult> PrepareAndLaunchUpdateAsync(
            UpdateCheckResult checkResult,
            IProgress<UpdateProgressInfo>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (PrepareHandler != null)
            {
                return PrepareHandler(checkResult, progress, cancellationToken);
            }
            return Task.FromResult(new UpdateApplyResult { IsSuccess = true });
        }
    }

    private sealed class RecordingSystemNotificationService : ISystemNotificationService
    {
        public bool IsSupported => true;
        public List<SystemNotificationRequest> Shown { get; } = [];
        public List<string> WithdrawnKeys { get; } = [];

        public Task ShowAsync(SystemNotificationRequest request, CancellationToken cancellationToken = default)
        {
            lock (Shown) Shown.Add(request);
            return Task.CompletedTask;
        }

        public Task WithdrawAsync(string key, CancellationToken cancellationToken = default)
        {
            lock (WithdrawnKeys) WithdrawnKeys.Add(key);
            return Task.CompletedTask;
        }
    }

    private sealed class StubForegroundProbe : IAppForegroundProbe
    {
        public bool IsForeground { get; set; }
    }

    private sealed class StubUserInteractionService : IUserInteractionService
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText, bool showDontAskAgain = true) =>
            Task.FromResult(false);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickFilesAsync(string title, string displayName, IReadOnlyList<string> patterns, bool allowMultiple) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string displayName, IReadOnlyList<string> patterns) =>
            Task.FromResult<string?>(null);
        public Task ShowImagePreviewAsync(ChatAttachment attachment) => Task.CompletedTask;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class TruncatedContent(byte[] partialBytes, long advertisedLength) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(partialBytes, 0, partialBytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = advertisedLength;
            return true;
        }
    }
}
