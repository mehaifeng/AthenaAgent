using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Athena.UI.Services;
using Athena.UI.Services.ComputerUse;
using Athena.UI.Models;
using Microsoft.Data.Sqlite;
using Serilog;

internal static class BrowserRuntimeTests
{
    public static async Task RunAsync(string runtimeDirectory)
    {
        var root = Directory.CreateTempSubdirectory("athena-browser-persistence-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var site = new Uri($"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/");
        port.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(site.AbsoluteUri);
        listener.Start();
        var server = ServeAsync(listener, token);
        try
        {
            var unstagedDirectory = Path.Combine(root.FullName, "UnstagedRuntime");
            var unstaged = new BrowserRuntime(unstagedDirectory, root.FullName);
            try
            {
                await unstaged.PrepareAsync(token);
                throw new InvalidOperationException("Browser startup must diagnose a missing runtime.");
            }
            catch (FileNotFoundException exception)
            {
                var expectedBridge = Path.Combine(unstagedDirectory, OperatingSystem.IsWindows() ? "athena_cef_bridge.dll"
                    : OperatingSystem.IsMacOS() ? "libathena_cef_bridge.dylib" : "libathena_cef_bridge.so");
                Assert(exception.FileName == expectedBridge
                    && exception.Message.Contains("dotnet run", StringComparison.Ordinal),
                    "The missing-runtime error must give the bridge path and the source launch command.");
            }

            var dataDirectory = Path.Combine(root.FullName, "UserBrowserData");
            // Phase 1 runs in an isolated child process so CEF initializes cleanly, exercises all
            // real Chromium 158 capabilities, and flushes cookies + localStorage on real cef_shutdown().
            await RunWorkerAsync("phase1", runtimeDirectory, dataDirectory, site, token);

            // Relocate the runtime installation directory while preserving the same user data directory.
            var movedRuntimeDirectory = Path.Combine(root.FullName, "UpdatedInstall", "BrowserRuntime");
            CopyDirectoryPreservingSymlinks(runtimeDirectory, movedRuntimeDirectory);

            // Phase 2 runs in a fresh OS process to verify real restart persistence and clearing.
            await RunWorkerAsync("phase2", movedRuntimeDirectory, dataDirectory, site, token);

            Console.WriteLine("[PASS] Bundled CEF runtime uses shared persistent cookies and site data with searchable, separately clearable history");
        }
        finally
        {
            listener.Stop();
            await server;
            try { root.Delete(recursive: true); }
            catch (IOException) { /* Best-effort cleanup of temp CEF profile files on Windows. */ }
        }
    }

    internal static async Task RunWorkerPhaseAsync(string phase)
    {
        var runtimeDirectory = Environment.GetEnvironmentVariable("ATHENA_BROWSER_WORKER_RUNTIME")
            ?? throw new InvalidOperationException("Missing ATHENA_BROWSER_WORKER_RUNTIME.");
        var dataDirectory = Environment.GetEnvironmentVariable("ATHENA_BROWSER_WORKER_DATA")
            ?? throw new InvalidOperationException("Missing ATHENA_BROWSER_WORKER_DATA.");
        var site = new Uri(Environment.GetEnvironmentVariable("ATHENA_BROWSER_WORKER_SITE")
            ?? throw new InvalidOperationException("Missing ATHENA_BROWSER_WORKER_SITE."));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        try
        {
            if (phase == "phase1")
            {
                await using var browser = new EmbeddedBrowser(runtimeDirectory, dataDirectory);
                var login = await browser.OpenAsync(new Uri(site, "login"), token);
                await WaitForAsync(() => IsTrue(login, "document.title === 'Signed in' && localStorage.getItem('fixture') === 'ready'", token), token);

                var agent = await browser.OpenTaskAsync(new Uri(site, "session"), token);
                await WaitForAsync(() => IsTrue(agent, "document.body?.textContent.includes('Logged in')", token), token);
                Assert(agent.Id != login.Id, "The task must have its own tab while sharing the signed-in browser profile.");

                await VerifyTabDomainOperationsAsync(browser, login, agent, site, token);
                await VerifyConcurrentSqliteAndAsyncHistoryAsync(browser, agent, dataDirectory, site, token);
                await ReplayInteractionsAsync(browser, agent, dataDirectory, token);
                await VerifyConcurrentBrowserInputAsync(browser, site, token);
                await VerifyTakeoverAsync(browser, site, token);
                await VerifyActiveTimeLimitAsync(browser, site, token);
                await VerifyShadowDialogInputAsync(browser, site, token);
                await VerifyHorizontalScrollingAsync(browser, site, token);
                await VerifyFastTaskTabCloseAsync(browser, site, token);
                await VerifyResizeImmunityAsync(browser, site, token);
                await VerifyViewportPreservationAcrossHiddenOpenAsync(browser, site, token);
                await VerifyBatchExecutionAndExtractionAsync(browser, site, token);
                await VerifyMultiTabTaskSessionAsync(browser, site, token);
                await VerifyInnerScrollAndInteractionLockAsync(browser, site, token);
                await VerifyCanvasDragPathAndPlaintextEditableAsync(browser, site, token);
            }
            else if (phase == "phase2")
            {
                await using var restarted = new EmbeddedBrowser(runtimeDirectory, dataDirectory);
                var page = await restarted.OpenAsync(new Uri(site, "session"), token);
                await WaitForAsync(() => IsTrue(page,
                    "document.body?.textContent.includes('Logged in') && localStorage.getItem('fixture') === 'ready'", token), token);
                var loginHistory = await restarted.SearchHistoryAsync("Signed in", token);
                var taskHistory = await restarted.SearchHistoryAsync("/session", token);
                Assert(loginHistory.Any(entry => entry.Url.EndsWith("/login", StringComparison.Ordinal))
                    && taskHistory.Any(entry => entry.Url.EndsWith("/session", StringComparison.Ordinal)),
                    "Committed visits and titles must survive a real process restart and an install-directory change.");
                await restarted.ClearHistoryAsync(token);
                Assert((await restarted.SearchHistoryAsync("", token)).Count == 0
                    && await IsTrue(page, "document.body?.textContent.includes('Logged in')", token),
                    "Clearing history must preserve the current login.");
                await restarted.ClearSiteDataAsync(token);
                var cleared = await restarted.OpenAsync(new Uri(site, "session"), token);
                await WaitForAsync(() => IsTrue(cleared,
                    "document.body?.textContent.includes('Logged out') && localStorage.getItem('fixture') === null", token), token);
            }
            else
            {
                throw new InvalidOperationException($"Unknown browser persistence worker phase: {phase}");
            }
        }
        finally
        {
            await CefNativeBridge.ShutdownProcessAsync();
        }
    }

    private static async Task RunWorkerAsync(string phase, string runtimeDirectory, string dataDirectory, Uri site, CancellationToken token)
    {
        var assembly = Assembly.GetExecutingAssembly().Location;
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(assembly);
        start.Environment.Remove("ATHENA_HEADLESS_ONLY");
        start.Environment.Remove("ATHENA_BROWSER_SMOKE");
        start.Environment["ATHENA_BROWSER_PERSISTENCE_WORKER"] = phase;
        start.Environment["ATHENA_BROWSER_WORKER_RUNTIME"] = runtimeDirectory;
        start.Environment["ATHENA_BROWSER_WORKER_DATA"] = dataDirectory;
        start.Environment["ATHENA_BROWSER_WORKER_SITE"] = site.AbsoluteUri;

        using var proc = Process.Start(start) ?? throw new InvalidOperationException($"Failed to launch CEF worker ({phase}).");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(token);
        var stderrTask = proc.StandardError.ReadToEndAsync(token);
        await proc.WaitForExitAsync(token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (!string.IsNullOrWhiteSpace(stdout))
            Console.Write(stdout);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"CEF persistence worker ({phase}) failed with exit code {proc.ExitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
    }

    private static void CopyDirectoryPreservingSymlinks(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var entry in new DirectoryInfo(sourceDir).EnumerateFileSystemInfos())
        {
            var targetPath = Path.Combine(destDir, entry.Name);
            if (entry.LinkTarget is { } linkTarget)
            {
                if (entry is DirectoryInfo)
                    Directory.CreateSymbolicLink(targetPath, linkTarget);
                else
                    File.CreateSymbolicLink(targetPath, linkTarget);
            }
            else if (entry is DirectoryInfo subDir)
            {
                CopyDirectoryPreservingSymlinks(subDir.FullName, targetPath);
            }
            else if (entry is FileInfo file)
            {
                file.CopyTo(targetPath, overwrite: true);
            }
        }
    }

    private static async Task VerifyTabDomainOperationsAsync(
        EmbeddedBrowser browser, ChromeBrowserPage login, ChromeBrowserPage agent, Uri site, CancellationToken token)
    {
        var extra = await browser.NewTabAsync(new Uri(site, "session"), token);
        await WaitForAsync(() => IsTrue(extra, "document.body?.textContent.includes('Logged in')", token), token);
        Assert(browser.AllTabs().Count >= 3, "AllTabs must include both browsing and task tabs in order.");

        // Mute / unmute round-trip on real CEF browser host
        await browser.SetTabMutedAsync(extra, true, token);
        Assert(extra.IsMuted, "SetTabMutedAsync(true) must mute the tab.");
        await browser.SetTabMutedAsync(extra, false, token);
        Assert(!extra.IsMuted, "SetTabMutedAsync(false) must unmute the tab.");

        // MoveTab ordering
        Assert(browser.MoveTab(extra.Id, 0) && browser.AllTabs()[0].Id == extra.Id,
            "MoveTab must reorder tabs deterministically.");

        // Batch close
        var extra2 = await browser.NewTabAsync(EmbeddedBrowser.Blank, token);
        await browser.CloseTabsAsync([extra, extra2], token);
        var remainingIds = browser.AllTabs().Select(t => t.Id).ToHashSet();
        Assert(!remainingIds.Contains(extra.Id) && !remainingIds.Contains(extra2.Id)
            && remainingIds.Contains(login.Id) && remainingIds.Contains(agent.Id),
            "CloseTabsAsync must close the targeted tabs while preserving others.");
        browser.Select(agent);
        Console.WriteLine("[PASS] CEF tabs support ordered listing, drag reordering, audio mute toggling, and batch close");
    }

    private static async Task VerifyConcurrentSqliteAndAsyncHistoryAsync(
        EmbeddedBrowser browser, ChromeBrowserPage agent, string dataDirectory, Uri site, CancellationToken token)
    {
        if (OperatingSystem.IsMacOS())
            Assert(CefNativeBridge.IsFrameworkPreloaded,
                "macOS must preload Chromium Embedded Framework before worker threads/SQLite start to avoid PartitionAlloc malloc_zone unregister races.");

        var stressDb = Path.Combine(dataDirectory, "sqlite-cef-stress.db");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var workers = Enumerable.Range(0, 6).Select(workerId => Task.Run(() =>
        {
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = stressDb,
                Pooling = false,
                DefaultTimeout = 5
            }.ConnectionString;
            for (var round = 0; round < 20 && !stop.IsCancellationRequested; round++)
            {
                using var conn = new SqliteConnection(connStr);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS StressUpsert(Key TEXT PRIMARY KEY, Val TEXT NOT NULL, Ts INTEGER NOT NULL);
                    INSERT INTO StressUpsert(Key, Val, Ts) VALUES ($k, $v, $t)
                    ON CONFLICT(Key) DO UPDATE SET Val = CASE WHEN excluded.Val = '' THEN StressUpsert.Val ELSE excluded.Val END, Ts = excluded.Ts;
                    """;
                cmd.Parameters.AddWithValue("$k", $"worker-{workerId}-key-{round % 4}");
                cmd.Parameters.AddWithValue("$v", $"payload-{workerId}-{round}");
                cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                try { cmd.ExecuteNonQuery(); }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
                {
                    // SQLITE_BUSY / SQLITE_LOCKED under intentional 6-thread contention is expected;
                    // the invariant under test is zero allocator traps / deadlocks in libsqlite3mc.
                }
            }
        }, token)).ToArray();

        // Concurrently navigate and update document.title so OnCefEvent queues async BrowserHistory writes
        // while the 6 SQLite workers hammer libsqlite3mc upserts.
        var markerTitle = $"AsyncHistory-{Guid.NewGuid():N}";
        await agent.NavigateAsync(new Uri(site, "session?stress=1"), token);
        await WaitForAsync(() => IsTrue(agent, "document.body?.textContent.includes('Logged in')", token), token);
        await Evaluate(agent, $"document.title = '{markerTitle}'; true", token);
        await WaitForAsync(async () => (await browser.SearchHistoryAsync(markerTitle, token)).Count > 0, token);
        await Task.WhenAll(workers);
        await agent.NavigateAsync(new Uri(site, "session"), token);
        await WaitForAsync(() => IsTrue(agent, "document.body?.textContent.includes('Logged in')", token), token);
        Console.WriteLine("[PASS] Preloaded CEF framework and async history queue stay free of SQLite allocator traps and main-thread deadlocks");
    }

    private static async Task ReplayInteractionsAsync(EmbeddedBrowser browser, ChromeBrowserPage page, string directory, CancellationToken token)
    {
        var source = Path.Combine(directory, "upload.txt");
        await File.WriteAllTextAsync(source, "upload fixture", token);
        var destination = Path.Combine(directory, "download.txt");
        var downloadDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.DownloadCompleted += (_, success, _) => downloadDone.TrySetResult(success);
        void Respond(BrowserInteraction request)
        {
            var answer = request.Kind switch
            {
                "file" => (object)new { files = new[] { source } },
                "download" => new { path = destination },
                "dialog" => new { accept = true, text = "accepted fixture" },
                "permission" => new { accept = false },
                _ => new { }
            };
            _ = request.RespondAsync(answer, token);
        }
        browser.InteractionRequested += Respond;
        try
        {
            await Evaluate(page, "document.getElementById('uploaded').click(); true", token);
            await WaitForAsync(() => IsTrue(page, "document.getElementById('upload-state').textContent === 'upload fixture'", token), token);
            await Evaluate(page, "document.getElementById('download').click(); true", token);
            Assert(await downloadDone.Task.WaitAsync(token) && await File.ReadAllTextAsync(destination, token) == "download fixture",
                "The chosen path must receive the real Chromium download.");
            await Evaluate(page, "setTimeout(() => document.title = prompt('Enter text'), 0); true", token);
            await WaitForAsync(() => IsTrue(page, "document.title === 'accepted fixture'", token), token);
            await Evaluate(page, "navigator.geolocation.getCurrentPosition(() => window.permission = 'granted', () => window.permission = 'denied'); true", token);
            await WaitForAsync(() => IsTrue(page, "window.permission === 'denied'", token), token);
        }
        finally { browser.InteractionRequested -= Respond; }
        Console.WriteLine("[PASS] The browser forwards file selection, downloads, JavaScript prompts and site permissions");
    }

    private static async Task VerifyTakeoverAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        var config = new HeadlessConfigService(new AppConfig());
        await using var service = new ComputerUseService(config, Log.Logger, browser, new ModelRoleProbeService());
        var observing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returnOldClick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes = 0;
        var run = service.RunAsync(ComputerUseTarget.FromBrowserAddress(new Uri(site, "session").AbsoluteUri)!,
            async (frame, previous, _, cancellation) =>
            {
                if (Interlocked.Increment(ref passes) == 1)
                {
                    observing.TrySetResult();
                    await returnOldClick.Task; // Simulate an endpoint that answers after cancellation.
                    return new ComputerUseAction("click", X: 20, Y: 20);
                }
                Assert(previous.Contains("user returned control", StringComparison.OrdinalIgnoreCase)
                    && frame.Tree.Contains("Human updated page", StringComparison.Ordinal), "Resume must observe the actual user-edited page.");
                return new ComputerUseAction("finish", Success: true, Summary: "Resumed");
            }, token);
        await observing.Task.WaitAsync(token);
        var page = browser.TaskPage!;
        service.RequestBrowserTakeover();
        await service.WithManualBrowserInputAsync(page, async () =>
        {
            await Evaluate(page, "document.title = 'Human updated page'; true", token);
        }, token);
        returnOldClick.TrySetResult();
        Assert(service.IsBrowserPaused && Volatile.Read(ref passes) == 1, "Pausing must prevent a re-observation before resume.");
        await service.ResumeBrowserAsync(token);
        var result = await run.WaitAsync(token);
        Assert(result.Success && result.Message == "Resumed"
            && await IsTrue(page, "!window.staleClick", token), "The stale agent action must remain discarded after resume.");
        Console.WriteLine("[PASS] Manual takeover invalidates an in-flight model decision and resumes with a fresh observation");
    }

    private static async Task VerifyConcurrentBrowserInputAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        var config = new HeadlessConfigService(new AppConfig());
        await using var service = new ComputerUseService(config, Log.Logger, browser, new ModelRoleProbeService());
        var localization = new LocalizationService();
        using var model = new Athena.UI.ViewModels.EmbeddedBrowserViewModel(browser, service, localization, new BrowserTestUrlOpener());
        var observing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDecision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes = 0;
        var run = service.RunAsync(ComputerUseTarget.FromBrowserAddress(new Uri(site, "session").AbsoluteUri)!,
            async (frame, previous, _, cancellation) =>
            {
                if (Interlocked.Increment(ref passes) == 1)
                {
                    observing.TrySetResult(cancellation);
                    await finishDecision.Task.WaitAsync(token);
                    return new ComputerUseAction("click", X: 20, Y: 20);
                }
                Assert(previous.Contains("user interacted", StringComparison.OrdinalIgnoreCase)
                    && frame.Tree.Contains("Manual input during task", StringComparison.Ordinal),
                    "After manual input, the next model observation must see the changed page.");
                return new("finish", Success: true, Summary: "Continued");
            }, token);
        try
        {
            var decisionToken = await observing.Task.WaitAsync(token);
            var page = browser.TaskPage!;
            await Evaluate(page, "navigator.geolocation.getCurrentPosition(() => window.permission = 'granted', () => window.permission = 'denied'); true", token);
            await WaitForAsync(() => IsTrue(page, "window.permission === 'denied'", token), token);
            Assert(service.IsBrowserTaskRunning && !decisionToken.IsCancellationRequested && model.Prompt is null,
                "An ungranted website permission must return denied without blocking or pausing the task.");
            await model.WithManualInputAsync(page, async () =>
            {
                await Evaluate(page, "document.title = 'Manual input during task'; true", token);
            }, token);
            Assert(service.IsBrowserTaskRunning && !decisionToken.IsCancellationRequested && model.Notice == localization.GetString("Browser.ManualInput"),
                "Manual input must send a notice while leaving the in-flight model request and task running.");
            finishDecision.TrySetResult();
            var result = await run.WaitAsync(token);
            Assert(result.Success && result.Message == "Continued" && passes == 2
                && await IsTrue(page, "!window.staleClick", token),
                "The task must advance automatically without applying the stale click.");
        }
        finally { finishDecision.TrySetResult(); }
        Console.WriteLine("[PASS] Website permissions resolve without a pause, and manual input re-observes the page while the task continues");
    }

    private static async Task VerifyActiveTimeLimitAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        var config = new HeadlessConfigService(new AppConfig());
        await using var service = new ComputerUseService(config, Log.Logger, browser, new ModelRoleProbeService());
        var observing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ComputerUsePhase? lastPhase = null;
        service.ProgressChanged += progress => lastPhase = progress.Phase;
        var limit = TimeSpan.FromSeconds(3);
        var run = service.RunAsync(ComputerUseTarget.FromBrowserAddress(new Uri(site, "session").AbsoluteUri)!,
            async (_, _, _, cancellation) =>
            {
                observing.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
                throw new InvalidOperationException("The waiting model must be cancelled.");
            }, token, browserTimeLimit: limit);
        await observing.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        service.RequestBrowserTakeover();
        await Task.Delay(limit + TimeSpan.FromMilliseconds(250), token);
        Assert(service.IsBrowserPaused && !run.IsCompleted, "Time spent in manual takeover must not consume the task time limit.");
        await service.ResumeBrowserAsync(token);
        var result = await run.WaitAsync(limit + TimeSpan.FromSeconds(2), token);
        Assert(lastPhase == ComputerUsePhase.TimedOut && !result.Success
            && result.Message.Contains("active time limit", StringComparison.Ordinal), "Expiry must be reported separately from a user stop.");
        Console.WriteLine("[PASS] Browser task time limits pause during takeover and report expiry after resume");
    }

    private static async Task VerifyShadowDialogInputAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        var page = await browser.OpenTaskAsync(new Uri(site, "shadow-search"), token);
        var viewport = new BrowserViewportSize(469, 761, 2);
        await page.ResizeAsync(viewport, token);
        await using var session = new BrowserComputerUseSession(browser, page);
        var frame = await session.ObserveAsync(token);
        Assert(frame.Width == viewport.PixelWidth && frame.Height == viewport.PixelHeight,
            "The model must observe the physical-pixel viewport.");
        await session.ActAsync(frame, new ComputerUseAction("type_text", Text: "Array.map"), 120, 64, token);
        Assert(await IsTrue(page, """
            document.activeElement.id === 'search' &&
            document.activeElement.shadowRoot.activeElement.value === 'Array.map'
            """, token), "2× model coordinates must map to the visible field inside the shadow-root dialog.");
        Console.WriteLine("[PASS] A 2× hidden browser observation maps model pixels to the editable field inside a shadow-root dialog");
    }

    private static async Task VerifyHorizontalScrollingAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        var viewport = new BrowserViewportSize(320, 220, 2);
        browser.SetPreferredViewport(viewport);
        var config = new HeadlessConfigService(new AppConfig());
        await using var service = new ComputerUseService(config, Log.Logger, browser, new ModelRoleProbeService());
        var target = ComputerUseTarget.FromBrowserAddress(new Uri(site, "horizontal-scroll").AbsoluteUri)!;
        var result = await service.RunAsync(target, async (frame, _, step, cancellation) =>
        {
            var page = browser.TaskPage!;
            Assert(frame.Width == viewport.PixelWidth && frame.Height == viewport.PixelHeight,
                "A wider document must still produce a screenshot of just the narrow viewport.");
            switch (step)
            {
                case 0:
                    Assert(frame.Tree.Contains("Horizontal page scroll available: right.", StringComparison.Ordinal)
                        && !frame.Tree.Contains("Middle column", StringComparison.Ordinal)
                        && frame.Elements.All(element => element.Label is not "Page target" and not "Panel target"),
                        "The initial observation must report rightward overflow and omit the offscreen text and controls.");
                    return ComputerUsePlanner.ReadBrowserAction("""{"action":"scroll","direction":"right"}""");
                case 1:
                    Assert(await IsTrue(page, "scrollX > innerWidth * 0.7 && scrollX < innerWidth", cancellation)
                        && frame.Tree.Contains("Middle column", StringComparison.Ordinal)
                        && frame.Tree.Contains("Horizontal page scroll available: left, right.", StringComparison.Ordinal),
                        "A rightward step must overlap the previous viewport and reveal the middle column.");
                    return new("click", Element: frame.Elements.Single(element => element.Label == "Page target").Index);
                case 2:
                    Assert(await IsTrue(page, "window.pageClicked === true", cancellation),
                        "The next screenshot must provide clickable coordinates after the page scrolls.");
                    return ComputerUsePlanner.ReadBrowserAction("""{"action":"scroll","direction":"left"}""");
                case 3:
                    Assert(await IsTrue(page, "scrollX === 0", cancellation), "A leftward scroll must return to the starting position.");
                    return ComputerUsePlanner.ReadBrowserAction("""{"action":"scroll","direction":"right","x":100,"y":330}""");
                case 4:
                    Assert(await IsTrue(page, "scrollX === 0 && rail.scrollLeft > rail.clientWidth * 0.7 && rail.scrollLeft < rail.clientWidth", cancellation),
                        "A targeted scroll must overlap the nested panel's previous viewport and leave the page in place.");
                    return new("click", Element: frame.Elements.Single(element => element.Label == "Panel target").Index);
                case 5:
                    Assert(await IsTrue(page, "window.panelClicked === true", cancellation),
                        "The newly visible control inside the panel must be clickable.");
                    return new("finish", Success: true, Summary: "Both targets clicked");
                default:
                    throw new InvalidOperationException("Unexpected horizontal scrolling step.");
            }
        }, token);
        Assert(result.Success && result.Message == "Both targets clicked", result.Message);
        Console.WriteLine("[PASS] Narrow 2× viewport scrolls the page and nested panel horizontally with overlap, then clicks newly visible controls");
    }

    private static async Task VerifyFastTaskTabCloseAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        for (var i = 0; i < 3; i++)
        {
            var tab = await browser.OpenTaskAsync(new Uri(site, "session"), token);
            var sw = Stopwatch.StartNew();
            await browser.CloseTabAsync(tab, token);
            sw.Stop();
            Assert(sw.ElapsedMilliseconds < 2000,
                $"Closing a CEF task tab must complete promptly without hitting the 5s timeout (took {sw.ElapsedMilliseconds} ms).");
            Assert(browser.AllTabs().All(t => t.Id != tab.Id), "Closed task tab must be removed from AllTabs.");
        }
        Console.WriteLine("[PASS] CEF task tabs close promptly without hitting the 5s confirmation timeout");
    }

    private static async Task VerifyResizeImmunityAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        var narrow = new BrowserViewportSize(460, 600, 1);
        var wide = new BrowserViewportSize(920, 640, 1);
        browser.SetPreferredViewport(narrow);
        var page = await browser.OpenTaskAsync(new Uri(site, "responsive-resize"), token);
        await page.ResizeAsync(narrow, token);
        await using var session = new BrowserComputerUseSession(browser, page);

        var frameBeforeResize = await session.ObserveAsync(token);
        Assert(frameBeforeResize.Elements.Any(e => e.Label == "Book Now" && e.X < 250 && e.Y < 200),
            "Before resize, the responsive button must sit near the top-left of the narrow viewport.");
        session.SetThinkingCursor("准备点击");
        Assert(page.Cursor is { State: ComputerUseCursorState.Thinking }, "Thinking cursor must be active before resize.");

        // Simulate user dragging the right browser splitter wider AFTER observation.
        await page.ResizeAsync(wide, token);
        Assert(page.Cursor is not null, "Resizing the browser viewport must preserve the active virtual cursor.");

        // 1. Raw-pixel click (no semantic ref/selector) MUST still be rejected after viewport resize.
        var rawDecision = new BrowserPlanDecision(BrowserDecisionKind.Act,
            [new BrowserStepAction("click", X: 60, Y: 60)], Intention: "raw click");
        var rawOutcome = await session.ExecuteBatchAsync(frameBeforeResize, rawDecision, () => false, null, token);
        Assert(!rawOutcome.AllSucceeded && rawOutcome.Report.Contains("The browser viewport changed.", StringComparison.Ordinal)
            && await IsTrue(page, "!window.responsiveClicked", token),
            "Pure raw-pixel clicks must still be rejected after viewport resize.");

        // 2. Semantic ref click MUST survive viewport resize via live DOM re-resolution and land on the reflowed button!
        var btnRef = frameBeforeResize.Elements.Single(e => e.Label == "Book Now").Token;
        var semanticDecision = new BrowserPlanDecision(BrowserDecisionKind.Act,
            [new BrowserStepAction("click", Ref: btnRef)], Intention: "click reflowed button");
        var semanticOutcome = await session.ExecuteBatchAsync(frameBeforeResize, semanticDecision, () => false, null, token);
        Assert(semanticOutcome.AllSucceeded && await IsTrue(page, "window.responsiveClicked === true", token),
            $"Semantic ref click must survive responsive viewport reflow: {semanticOutcome.Report}");
        Assert(page.Cursor is { HighlightRect: { Left: > 0.5 } },
            "Live DOM resolution must track the target element's new highlight rectangle on the widened layout.");
        Console.WriteLine("[PASS] Semantic ref clicks survive responsive viewport resizing with live cursor tracking while raw-pixel clicks remain safely guarded");
    }

    private static async Task VerifyViewportPreservationAcrossHiddenOpenAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        // 1. Before any visible layout, reporting an unmeasured hidden surface with a HiDPI scale must carry
        //    the display scale forward without clobbering existing dimensions.
        browser.SetPreferredViewport(new BrowserViewportSize(800, 720, 1));
        browser.UpdateSurface(parentHandle: 0, size: null, visible: false, displayedPage: null, displayScale: 1.5);
        Assert(browser.PreferredViewport == new BrowserViewportSize(800, 720, 1.5),
            $"Hidden unmeasured surface must propagate HiDPI scale without changing dimensions (got {browser.PreferredViewport}).");

        // 2. Once a real surface size is measured, later collapsing/hiding with null bounds must NOT reset
        //    PreferredViewport back to 800x720.
        var measured = new BrowserViewportSize(540, 820, 1.5);
        browser.UpdateSurface(parentHandle: 0, size: measured, visible: true, displayedPage: null, displayScale: 1.5);
        browser.UpdateSurface(parentHandle: 0, size: null, visible: false, displayedPage: null, displayScale: 1.5);
        Assert(browser.PreferredViewport == measured,
            $"Hiding the browser surface with 0x0 bounds must preserve the last measured viewport {measured} (got {browser.PreferredViewport}).");

        // 3. Opening a task tab while hidden must observe the preserved HiDPI viewport rather than stale 800x720@1.
        var page = await browser.OpenTaskAsync(new Uri(site, "responsive-resize"), token);
        await using var session = new BrowserComputerUseSession(browser, page);
        var frame = await session.ObserveAsync(token);
        Assert(frame.Width == measured.PixelWidth && frame.Height == measured.PixelHeight,
            $"Task tab opened while hidden must preserve measured HiDPI viewport {measured.PixelWidth}x{measured.PixelHeight} (got {frame.Width}x{frame.Height}).");

        // 4. SetInitialViewportSizeIfUnset must never overwrite an already-established ViewportSize.
        var revBefore = page.ViewportRevision;
        page.SetInitialViewportSizeIfUnset(new BrowserViewportSize(800, 720, 1));
        Assert(page.ViewportSize == measured && page.ViewportRevision == revBefore,
            "SetInitialViewportSizeIfUnset must not overwrite an existing viewport or bump ViewportRevision.");

        Console.WriteLine("[PASS] Hidden/unmeasured browser surface updates preserve measured viewport & HiDPI scale across task tab opens");
    }

    private static async Task VerifyBatchExecutionAndExtractionAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        var viewport = new BrowserViewportSize(900, 680, 1);
        browser.SetPreferredViewport(viewport);
        var page = await browser.OpenTaskAsync(new Uri(site, "batch-12306"), token);
        await page.ResizeAsync(viewport, token);
        await using var session = new BrowserComputerUseSession(browser, page);

        var frame = await session.ObserveAsync(token);
        var fromRef = frame.Elements.Single(e => e.Label.Contains("出发地", StringComparison.Ordinal)).Token;
        var searchRef = frame.Elements.Single(e => e.Label == "查询").Token;

        var batch = new BrowserPlanDecision(BrowserDecisionKind.Act,
        [
            new BrowserStepAction("type_text", Ref: fromRef, Text: "jiaxing", Clear: true),
            new BrowserStepAction("wait", Selector: "#panel_cities", TargetText: "嘉兴南", WaitMs: 3000),
            new BrowserStepAction("click", Selector: "#panel_cities", TargetText: "嘉兴南"),
            new BrowserStepAction("click", Ref: searchRef),
            new BrowserStepAction("wait", Selector: "#result-table tr", TargetText: "G3391", WaitMs: 3000),
            new BrowserStepAction("extract", ExtractKind: "table", Selector: "#result-table")
        ], Intention: "查询嘉兴南车次");

        var result = await session.ExecuteBatchAsync(frame, batch, () => false, null, token);
        Assert(result.AllSucceeded && result.ExecutedCount == 6,
            $"6-step batch must complete in one turn: {result.Report}");
        Assert(await IsTrue(page, "window.selectedStationCode === 'EPH'", token),
            "Autocomplete selection inside the batch must commit the station code.");
        Assert(result.ExtractedData is { } table
            && table.Contains("G566", StringComparison.Ordinal)
            && table.Contains("G3391", StringComparison.Ordinal)
            && table.Contains("¥816", StringComparison.Ordinal),
            $"Table extraction must return all rendered rows directly: {result.ExtractedData}");

        // Verify mid-batch human superseding immediately halts remaining steps
        var calls = 0;
        var halted = await session.ExecuteBatchAsync(frame,
            new BrowserPlanDecision(BrowserDecisionKind.Act,
            [
                new BrowserStepAction("wait", WaitMs: 100),
                new BrowserStepAction("wait", WaitMs: 100)
            ]),
            isSuperseded: () => Interlocked.Increment(ref calls) > 1,
            onPhase: null,
            token);
        Assert(halted.StoppedForHuman && halted.ExecutedCount == 1,
            "Mid-batch user interruption must halt remaining steps immediately.");
        Console.WriteLine("[PASS] Single-turn 6-step batch completes autocomplete, wait, query, and table extraction, and halts cleanly on human takeover");
    }

    private static async Task VerifyMultiTabTaskSessionAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        var viewport = new BrowserViewportSize(800, 620, 1);
        browser.SetPreferredViewport(viewport);
        var first = await browser.OpenTaskAsync(new Uri(site, "session"), token);
        await first.ResizeAsync(viewport, token);
        await using var session = new BrowserComputerUseSession(browser, first);
        var frame1 = await session.ObserveAsync(token);

        // Verify tab(new) followed by a raw-pixel click in the SAME batch stops cleanly for fresh observation
        // instead of throwing "Observe the page before sending input."!
        var openSecond = await session.ExecuteBatchAsync(frame1,
            new BrowserPlanDecision(BrowserDecisionKind.Act,
            [
                new BrowserStepAction("tab", TabOp: "new", Url: new Uri(site, "batch-12306").AbsoluteUri),
                new BrowserStepAction("click", X: 120, Y: 120)
            ]),
            () => false, null, token);
        Assert(openSecond.AllSucceeded && openSecond.StoppedForNavigation && openSecond.ExecutedCount == 1
            && browser.Tabs(true).Count == 2,
            $"tab(new) + stale raw click must stop cleanly for observation without throwing: {openSecond.Report}");
        var secondId = browser.TaskPage!.Id;
        Assert(secondId != first.Id, "The newly opened task tab must become active.");
        await browser.TaskPage.ResizeAsync(viewport, token);

        var frame2 = await session.ObserveAsync(token);
        Assert(frame2.Tree.Contains("Open task tabs:", StringComparison.Ordinal),
            "Observation must expose the multi-tab summary when multiple task tabs are open.");

        var switchAndClose = await session.ExecuteBatchAsync(frame2,
            new BrowserPlanDecision(BrowserDecisionKind.Act,
            [
                new BrowserStepAction("tab", TabOp: "switch", TabId: first.Id),
                new BrowserStepAction("tab", TabOp: "close", TabId: secondId)
            ]),
            () => false, null, token);
        Assert(switchAndClose.AllSucceeded && browser.Tabs(true).Count == 1 && browser.TaskPage!.Id == first.Id,
            $"Multi-tab switch and close must leave the original tab active: {switchAndClose.Report}");
        Console.WriteLine("[PASS] Browser Computer Use supports multi-tab new, switch, and close within one task session without unobserved-viewport crashes");
    }

    private static async Task VerifyInnerScrollAndInteractionLockAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        var viewport = new BrowserViewportSize(800, 620, 1);
        browser.SetPreferredViewport(viewport);
        var page = await browser.OpenTaskAsync(new Uri(site, "inner-scroll"), token);
        await page.ResizeAsync(viewport, token);
        await using var session = new BrowserComputerUseSession(browser, page);
        var frame = await session.ObserveAsync(token);

        // Scroll inside an inner overflow:auto container while window.scrollY remains 0.
        // Fingerprint and EffectDiff must recognize inner container scrolling so stagnation guard never falsely aborts!
        var scrollResult = await session.ExecuteBatchAsync(frame,
            new BrowserPlanDecision(BrowserDecisionKind.Act,
            [new BrowserStepAction("scroll", Direction: "down", X: 260, Y: 260, Amount: "320")],
            Intention: "滚动内部列表"),
            () => false, null, token);
        Assert(scrollResult.AllSucceeded && scrollResult.HadAnyEffect
            && (scrollResult.Report.Contains("scrolled inner container", StringComparison.Ordinal)
                || scrollResult.Report.Contains("visible content updated", StringComparison.Ordinal)),
            $"Inner container scroll must register as observable page progress: {scrollResult.Report}");

        // Verify ViewModel interaction lock state tracks AI running -> paused takeover -> resumed -> finished!
        var config = new HeadlessConfigService(new AppConfig());
        await using var service = new ComputerUseService(config, Log.Logger, browser, new ModelRoleProbeService());
        var localization = new LocalizationService();
        using var vm = new Athena.UI.ViewModels.EmbeddedBrowserViewModel(browser, service, localization, new BrowserTestUrlOpener());
        var observing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = service.RunAsync(ComputerUseTarget.FromBrowserAddress(new Uri(site, "inner-scroll").AbsoluteUri)!,
            async (_, _, _, ct) =>
            {
                observing.TrySetResult();
                await release.Task.WaitAsync(ct);
                return new ComputerUseAction("finish", Success: true, Summary: "Done");
            }, token);
        await observing.Task.WaitAsync(token);
        Assert(vm.IsTaskInteractionLocked, "Interaction shield lock must be active while AI runs on a task tab.");
        service.RequestBrowserTakeover();
        Assert(!vm.IsTaskInteractionLocked && vm.IsTaskPaused, "Interaction shield lock must unlock immediately when paused for takeover.");
        await service.ResumeBrowserAsync(token);
        Assert(vm.IsTaskInteractionLocked && !vm.IsTaskPaused, "Interaction shield lock must re-engage when task resumes.");
        release.TrySetResult();
        var done = await run.WaitAsync(token);
        Assert(done.Success && !vm.IsTaskInteractionLocked, "Interaction shield lock must unlock when task finishes.");
        Console.WriteLine("[PASS] Inner SPA container scroll updates page fingerprint, and AI interaction lock toggles cleanly across run/pause/resume/finish");
    }

    private static async Task VerifyCanvasDragPathAndPlaintextEditableAsync(EmbeddedBrowser browser, Uri site, CancellationToken token)
    {
        var viewport = new BrowserViewportSize(720, 520, 1);
        browser.SetPreferredViewport(viewport);
        var page = await browser.OpenTaskAsync(new Uri(site, "canvas-draw"), token);
        await page.ResizeAsync(viewport, token);
        await using var session = new BrowserComputerUseSession(browser, page);

        var frame = await session.ObserveAsync(token);
        Assert(frame.VisualFingerprint is not null, "Browser observations must include a visual fingerprint for canvas progress tracking.");
        var hexControl = frame.Elements.FirstOrDefault(e => e.Label.Contains("Hex color", StringComparison.OrdinalIgnoreCase));
        Assert(hexControl is not null && hexControl.Role == "textbox",
            "contenteditable='plaintext-only' controls must be discovered with role 'textbox' in page observations.");

        var batch = new BrowserPlanDecision(BrowserDecisionKind.Act,
        [
            new BrowserStepAction("type_text", Ref: hexControl!.Token, Text: "#283893", Clear: true, PressEnter: true),
            // Click the VERY LEFT edge (caret index 0) of a contenteditable='plaintext-only' width box ("250px") to verify OS-agnostic clearing on macOS!
            new BrowserStepAction("type_text", X: 144, Y: 24, Text: "45", Clear: true, PressEnter: true),
            new BrowserStepAction("drag", X: 140, Y: 160, ToX: 340, ToY: 160),
            new BrowserStepAction("drag_path", Points:
            [
                new ComputerUsePoint(160, 220),
                new ComputerUsePoint(240, 290),
                new ComputerUsePoint(340, 230),
                new ComputerUsePoint(410, 310)
            ])
        ], Intention: "设色设宽并绘制路径");

        var result = await session.ExecuteBatchAsync(frame, batch, () => false, null, token);
        Assert(result.AllSucceeded && result.ExecutedCount == 4 && result.HadAnyEffect,
            $"Canvas batch (plaintext-only hex + left-edge width + drag + drag_path) must succeed: {result.Report}");
        Assert(await IsTrue(page, "window.committedColor === '#283893'", token),
            "Clearing & typing '#283893' into contenteditable='plaintext-only' must commit cleanly.");
        Assert(await IsTrue(page, "window.committedWidth === '45'", token),
            $"Clearing from left-edge caret-0 on '250px' must replace completely with '45' (got '{await Evaluate(page, "window.committedWidth", token)}').");
        Assert(await IsTrue(page, "window.strokeCount === 2 && window.moveCount >= 10 && window.nonWhitePixels > 50", token),
            "Real CDP drag and drag_path must paint continuous visible strokes onto the HTML5 <canvas>.");

        var frameAfter = await session.ObserveAsync(token);
        var visualDiff = DesktopFrameAnalyzer.Compare(frame.VisualFingerprint, frameAfter.VisualFingerprint);
        Assert(visualDiff.VisuallyChanged, "Visual diff must detect painted <canvas> pixels.");
        Console.WriteLine("[PASS] Browser Computer Use paints continuous drag/drag_path strokes on HTML5 <canvas> and edits contenteditable='plaintext-only' inputs");
    }

    private static async Task<JsonElement> Evaluate(ChromeBrowserPage page, string expression, CancellationToken token)
    {
        var result = await page.Driver.CallAsync("Runtime.evaluate", new { expression, returnByValue = true, userGesture = true }, token);
        return result.GetProperty("result").TryGetProperty("value", out var value) ? value : default;
    }

    private static async Task<bool> IsTrue(ChromeBrowserPage page, string expr, CancellationToken token)
    {
        try { return (await Evaluate(page, expr, token)).ValueKind == JsonValueKind.True; }
        catch (ChromeDevToolsException ex) when (ex.IsNavigation) { return false; }
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, CancellationToken token)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (await condition()) return;
            await Task.Delay(100, token);
        }
        throw new InvalidOperationException("The browser did not reach the expected test state.");
    }

    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static async Task ServeAsync(HttpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var request = await listener.GetContextAsync().WaitAsync(token);
                try
                {
                    using var response = request.Response;
                    var path = request.Request.Url?.AbsolutePath;
                    var html = "";
                    if (path == "/login")
                    {
                        response.AppendHeader("Set-Cookie", "authentication=fixture; Path=/; Max-Age=600; HttpOnly; SameSite=Lax");
                        html = "<title>Signed in</title><script>localStorage.setItem('fixture','ready')</script><p>Signed in";
                    }
                else if (path == "/download")
                {
                    response.AppendHeader("Content-Disposition", "attachment; filename=fixture.txt");
                    response.ContentType = "text/plain";
                    html = "download fixture";
                }
                else if (path == "/shadow-search")
                {
                    html = """
                        <!doctype html><title>Shadow search</title><div id="search"></div>
                        <script>
                          const root = document.getElementById('search').attachShadow({mode: 'open'});
                          root.innerHTML = '<dialog><input aria-label="Search" style="position:fixed;left:20px;top:20px;width:180px"></dialog>';
                          root.querySelector('dialog').showModal();
                        </script>
                        """;
                }
                else if (path == "/responsive-resize")
                {
                    html = """
                        <!doctype html><meta charset=utf-8><title>Responsive Resize</title>
                        <style>
                          body { margin: 0; position: relative; width: 100vw; height: 100vh; }
                          #action-btn { position: absolute; left: 20px; top: 40px; width: 120px; height: 42px; }
                          @media (min-width: 700px) {
                            #action-btn { left: 640px; top: 420px; }
                          }
                        </style>
                        <button id="action-btn" onclick="window.responsiveClicked=true">Book Now</button>
                        """;
                }
                else if (path == "/batch-12306")
                {
                    html = """
                        <!doctype html><meta charset=utf-8><title>Batch 12306 Fixture</title>
                        <input id="from" aria-label="出发地" value="旧值" style="width:180px;height:32px">
                        <button id="search-btn" style="height:32px">查询</button>
                        <div id="panel_cities" style="display:none;margin-top:8px;border:1px solid #999;padding:6px"></div>
                        <table id="result-table" style="margin-top:16px"><tbody></tbody></table>
                        <script>
                          const from = document.getElementById('from');
                          const panel = document.getElementById('panel_cities');
                          const tbody = document.querySelector('#result-table tbody');
                          from.addEventListener('input', () => {
                            if (from.value.toLowerCase().includes('jiaxing')) {
                              setTimeout(() => {
                                panel.style.display = 'block';
                                panel.innerHTML = '<div class="city" data-code="JXH" style="cursor:pointer;padding:4px">嘉兴</div><div class="city" data-code="EPH" style="cursor:pointer;padding:4px">嘉兴南</div>';
                                panel.querySelectorAll('.city').forEach(el => {
                                  el.onclick = () => {
                                    from.value = el.textContent;
                                    window.selectedStationCode = el.dataset.code;
                                    panel.style.display = 'none';
                                  };
                                });
                              }, 140);
                            }
                          });
                          document.getElementById('search-btn').onclick = () => {
                            setTimeout(() => {
                              tbody.innerHTML =
                                '<tr><th>车次</th><th>区间</th><th>二等座</th></tr>' +
                                '<tr><td>G566</td><td>嘉兴南→南京南</td><td>¥176</td></tr>' +
                                '<tr><td>G3391</td><td>南京南→简阳南</td><td>¥816</td></tr>' +
                                '<tr><td>G2189</td><td>嘉兴南→成都东</td><td>¥1041</td></tr>';
                            }, 140);
                          };
                        </script>
                        """;
                }
                else if (path == "/canvas-draw")
                {
                    html = """
                        <!doctype html><meta charset=utf-8><title>Canvas Draw Fixture</title>
                        <style>
                          body { margin: 0; font-family: sans-serif; background: #fff; }
                          #hex { position:absolute; left:12px; top:12px; padding:4px 8px; border:1px solid #888; width:100px; }
                          #lw { position:absolute; left:140px; top:12px; padding:4px 8px; border:1px solid #888; width:90px; }
                          #pad { display:block; margin:56px 40px 10px; border:1px solid #ccc; background:#fff; }
                        </style>
                        <div id="hex" contenteditable="plaintext-only" aria-label="Hex color">#000000</div>
                        <div id="lw" contenteditable="plaintext-only" aria-label="Line width">250px</div>
                        <canvas id="pad" width="520" height="360"></canvas>
                        <script>
                          const hex = document.getElementById('hex');
                          const lw = document.getElementById('lw');
                          const canvas = document.getElementById('pad');
                          const ctx = canvas.getContext('2d');
                          ctx.fillStyle = '#ffffff';
                          ctx.fillRect(0, 0, canvas.width, canvas.height);
                          window.committedColor = '#000000';
                          window.committedWidth = '250px';
                          window.strokeCount = 0;
                          window.moveCount = 0;
                          window.nonWhitePixels = 0;
                          hex.addEventListener('keydown', (e) => {
                            if (e.key === 'Enter') {
                              e.preventDefault();
                              window.committedColor = (hex.textContent || '').trim();
                            }
                          });
                          lw.addEventListener('keydown', (e) => {
                            if (e.key === 'Enter') {
                              e.preventDefault();
                              window.committedWidth = (lw.textContent || '').trim();
                            }
                          });
                          let drawing = false;
                          const toPt = (e) => {
                            const r = canvas.getBoundingClientRect();
                            return [e.clientX - r.left, e.clientY - r.top];
                          };
                          canvas.addEventListener('mousedown', (e) => {
                            drawing = true;
                            const [x, y] = toPt(e);
                            ctx.strokeStyle = window.committedColor;
                            ctx.lineWidth = 14;
                            ctx.lineCap = 'round';
                            ctx.lineJoin = 'round';
                            ctx.beginPath();
                            ctx.moveTo(x, y);
                          });
                          canvas.addEventListener('mousemove', (e) => {
                            if (!drawing) return;
                            window.moveCount++;
                            const [x, y] = toPt(e);
                            ctx.lineTo(x, y);
                            ctx.stroke();
                          });
                          canvas.addEventListener('mouseup', () => {
                            if (!drawing) return;
                            drawing = false;
                            window.strokeCount++;
                            const d = ctx.getImageData(0, 0, canvas.width, canvas.height).data;
                            let cnt = 0;
                            for (let i = 0; i < d.length; i += 4)
                              if (d[i] < 245 || d[i+1] < 245 || d[i+2] < 245) cnt++;
                            window.nonWhitePixels = cnt;
                          });
                        </script>
                        """;
                }
                else if (path == "/inner-scroll")
                {
                    var items = string.Join("", Enumerable.Range(1, 40).Select(i =>
                        $"<div class='row' style='height:44px;border-bottom:1px solid #ddd;display:flex;align-items:center;padding:0 12px'>Flight Row #{i} — ¥{500 + i * 10}</div>"));
                    html = $$"""
                        <!doctype html><meta charset=utf-8><title>Inner Scroll SPA</title>
                        <style>
                          html, body { margin:0; height:100%; overflow:hidden; font-family:sans-serif; }
                          #scroller { width:520px; height:360px; margin:40px; overflow-y:auto; border:1px solid #999; }
                        </style>
                        <div id="scroller">{{items}}</div>
                        """;
                }
                else if (path == "/horizontal-scroll")
                {
                    html = """
                        <!doctype html><title>Horizontal scroll</title>
                        <style>
                          body { margin: 0 }
                          main { position: relative; width: 880px; height: 200px; background: white }
                          #rail { position: fixed; left: 16px; top: 140px; width: 160px; height: 62px;
                                  overflow-x: auto; overflow-y: hidden; background: #eef }
                        </style>
                        <main>
                          <p style="position:absolute;left:385px;top:0">Middle column</p>
                          <button style="position:absolute;left:430px;top:56px" onclick="window.pageClicked=true">Page target</button>
                        </main>
                        <section id="rail">
                          <div style="width:600px;height:42px;position:relative">
                            <button style="position:absolute;left:230px;top:8px" onclick="window.panelClicked=true">Panel target</button>
                          </div>
                        </section>
                        """;
                }
                else
                {
                    var login = request.Request.Cookies["authentication"]?.Value == "fixture" ? "Logged in" : "Logged out";
                    html = """
                        <!doctype html><meta charset=utf-8><title>Session page</title>
                        <button style="position:absolute;left:4px;top:4px" onclick="window.staleClick = true">Stale</button>
                        <input id="uploaded" type="file" style="margin:50px 0 0">
                        <output id="upload-state"></output>
                        <a id="download" href="/download">Download</a>
                        <script>
                          uploaded.onchange = async () => document.getElementById('upload-state').textContent = await uploaded.files[0].text();
                        </script>
                        <p>
                        """ + login;
                }
                response.ContentType ??= "text/html; charset=utf-8";
                await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(html), token);
                }
                catch (HttpListenerException) when (!token.IsCancellationRequested) { }
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or OperationCanceledException) { }
    }
}
