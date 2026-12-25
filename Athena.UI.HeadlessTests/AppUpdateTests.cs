using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Athena.UI.Models;
using Athena.UI.Services;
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
        Console.WriteLine("[PASS] AppUpdateService verifies ECDSA-P256 signed manifests, file-level HTTP Range delta updates, fallback, and Unix +x zip extraction");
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
