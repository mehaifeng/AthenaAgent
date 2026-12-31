#pragma warning disable OPENAI001
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.BackgroundJobs;
using Athena.UI.Services.Context;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Media;
using Athena.UI.Services.SubAgents;
using LibHeifSharp;
using OpenAI.Chat;
using OpenAI.Responses;
using Serilog;
using SkiaSharp;

partial class Program
{
    static async Task TestImageMediaNormalizerFormatsAndResizingAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"athena-img-norm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1) Small PNG passthrough
            var pngPath = Path.Combine(tempDir, "sample.png");
            var pngBytes = CreateSolidPngBytes(120, 80, new SKColor(220, 40, 60));
            await File.WriteAllBytesAsync(pngPath, pngBytes);

            AssertTrue(ImageMediaNormalizer.TryNormalizeFileForModel(pngPath, out var pngNorm, out var pngErr),
                $"PNG normalize failed: {pngErr}");
            AssertEqual("image/png", pngNorm!.MimeType, "small PNG should stay image/png");
            AssertEqual(120, pngNorm.Width, "PNG width");
            AssertEqual(80, pngNorm.Height, "PNG height");
            AssertTrue(!pngNorm.WasResized && !pngNorm.WasTranscoded, "small upright PNG should passthrough untouched");

            // 2) Oversized JPEG gets bounded to maxDimension while preserving aspect ratio
            var bigJpgPath = Path.Combine(tempDir, "oversized.jpg");
            var bigJpgBytes = CreateSolidJpegBytes(2400, 1200, new SKColor(30, 140, 210));
            await File.WriteAllBytesAsync(bigJpgPath, bigJpgBytes);

            AssertTrue(ImageMediaNormalizer.TryNormalizeFileForModel(bigJpgPath, out var bigNorm, out var bigErr, maxDimension: 1200),
                $"Oversized JPEG normalize failed: {bigErr}");
            AssertEqual(2400, bigNorm!.OriginalWidth, "original width");
            AssertEqual(1200, bigNorm.OriginalHeight, "original height");
            AssertEqual(1200, bigNorm.Width, "resized width");
            AssertEqual(600, bigNorm.Height, "resized height");
            AssertTrue(bigNorm.WasResized, "oversized image must report WasResized=true");

            // 3) BMP transcodes to standard PNG/JPEG
            var bmpPath = Path.Combine(tempDir, "sample.bmp");
            var bmpBytes = CreateMinimal24BitBmp(64, 48, r: 40, g: 200, b: 90);
            await File.WriteAllBytesAsync(bmpPath, bmpBytes);

            AssertTrue(ImageMediaNormalizer.TryNormalizeFileForModel(bmpPath, out var bmpNorm, out var bmpErr),
                $"BMP normalize failed: {bmpErr}");
            AssertTrue(bmpNorm!.MimeType is "image/png" or "image/jpeg", $"BMP should transcode to PNG/JPEG, got {bmpNorm.MimeType}");
            AssertEqual(64, bmpNorm.Width, "BMP width");
            AssertEqual(48, bmpNorm.Height, "BMP height");
            AssertTrue(bmpNorm.WasTranscoded, "BMP must report WasTranscoded=true");

            // 4) Real HEIC (HEVC) encoded and decoded end-to-end via LibHeifSharp + LibHeif.Native
            var heicPath = Path.Combine(tempDir, "photo.heic");
            var heicBytes = CreateRealHeifBytes(96, 64, HeifCompressionFormat.Hevc, r: 180, g: 60, b: 200);
            await File.WriteAllBytesAsync(heicPath, heicBytes);

            AssertTrue(ImageMediaNormalizer.IsImageFile(heicPath, out var detectedHeic), "HEIC must be detected as image");
            AssertEqual("heic", detectedHeic, "HEIC magic header format");

            AssertTrue(ImageMediaNormalizer.TryNormalizeFileForModel(heicPath, out var heicNorm, out var heicErr),
                $"HEIC normalize failed: {heicErr}");
            AssertTrue(heicNorm!.MimeType is "image/png" or "image/jpeg", $"HEIC should transcode to PNG/JPEG, got {heicNorm.MimeType}");
            AssertEqual(96, heicNorm.Width, "HEIC decoded width");
            AssertEqual(64, heicNorm.Height, "HEIC decoded height");
            AssertTrue(heicNorm.WasTranscoded, "HEIC must report WasTranscoded=true");

            // Verify decoded pixel color roughly matches encoded magenta/purple (lossy HEVC tolerance).
            using (var decodedCheck = SKBitmap.Decode(heicNorm.ImageBytes))
            {
                AssertTrue(decodedCheck != null && decodedCheck.Width == 96 && decodedCheck.Height == 64, "decoded HEIC output must be valid Skia image");
                var px = decodedCheck!.GetPixel(48, 32);
                AssertTrue(Math.Abs(px.Red - 180) < 35 && Math.Abs(px.Green - 60) < 35 && Math.Abs(px.Blue - 200) < 35,
                    $"decoded HEIC center pixel ({px.Red},{px.Green},{px.Blue}) diverged too far from (180,60,200)");
            }

            // 5) AVIF header sniffing + decode when AV1 encoder is compiled into the bundled libheif
            var avifHeader = new byte[]
            {
                0x00, 0x00, 0x00, 0x1C,
                (byte)'f', (byte)'t', (byte)'y', (byte)'p',
                (byte)'a', (byte)'v', (byte)'i', (byte)'f',
                0x00, 0x00, 0x00, 0x00,
                (byte)'m', (byte)'i', (byte)'f', (byte)'1'
            };
            AssertTrue(ImageMediaNormalizer.TryDetectFormatFromHeader(avifHeader, out var detectedAvifHeader)
                       && detectedAvifHeader == "avif", "AVIF ftyp header must be detected as avif");

            HeifNativeLibraryResolver.EnsureRegistered();
            using (var probeCtx = new HeifContext())
            {
                if (probeCtx.GetEncoderDescriptors(HeifCompressionFormat.Av1).Count > 0)
                {
                    var avifPath = Path.Combine(tempDir, "photo.avif");
                    var avifBytes = CreateRealHeifBytes(80, 60, HeifCompressionFormat.Av1, r: 50, g: 190, b: 120);
                    await File.WriteAllBytesAsync(avifPath, avifBytes);
                    AssertTrue(ImageMediaNormalizer.TryNormalizeFileForModel(avifPath, out var avifNorm, out var avifErr),
                        $"AVIF normalize failed: {avifErr}");
                    AssertEqual(80, avifNorm!.Width, "AVIF decoded width");
                    AssertEqual(60, avifNorm.Height, "AVIF decoded height");
                }
            }

            // 6) Extensionless image detected via magic bytes
            var noExtPath = Path.Combine(tempDir, "mystery_image");
            await File.WriteAllBytesAsync(noExtPath, pngBytes);
            AssertTrue(ImageMediaNormalizer.IsImageFile(noExtPath, out var detectedNoExt), "extensionless PNG should be detected by magic bytes");
            AssertEqual("png", detectedNoExt, "extensionless PNG header format");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    static async Task TestReadSystemFileLocalImageInspectionAsync()
    {
        using var harness = new TestHarness();
        var cfg = CreateReadUnrestrictedConfig();
        var fs = new FileSystemService(new FakeConfigService(cfg), harness.PathService, Log.Logger);
        var kb = new StubKnowledgeBaseService(harness.PathService.GetKnowledgeBaseDirectory());
        var functions = new FileSystemFunctions(fs, kb, Log.Logger);

        var pngPath = Path.Combine(harness.Root, "chart.png");
        var heicPath = Path.Combine(harness.Root, "IMG_6999.HEIC");
        var txtPath = Path.Combine(harness.Root, "note.txt");
        await File.WriteAllBytesAsync(pngPath, CreateSolidPngBytes(140, 100, new SKColor(20, 180, 90)));
        await File.WriteAllBytesAsync(heicPath, CreateRealHeifBytes(128, 96, HeifCompressionFormat.Hevc, r: 90, g: 120, b: 220));
        await File.WriteAllTextAsync(txtPath, "hello line 1\nhello line 2\n");

        // 1) Normal PNG image read returns compact JSON metadata + VisualOutputs (zero base64 in JSON)
        var pngRes = await functions.ReadSystemFileAsync(pngPath);
        AssertTrue(pngRes.Success, $"PNG read failed: {pngRes.Message}");
        AssertEqual(1, pngRes.VisualOutputs.Count, "PNG read must attach 1 ToolVisualOutput");
        AssertEqual("image/png", pngRes.VisualOutputs[0].MimeType, "PNG VisualOutput mime");
        AssertEqual(140, pngRes.VisualOutputs[0].Width, "PNG VisualOutput width");
        var pngJson = pngRes.ToJson();
        AssertTrue(pngJson.Contains("\"kind\":\"image\"", StringComparison.Ordinal) && pngJson.Length < 1024,
            $"Tool JSON must stay compact metadata only (no base64), len={pngJson.Length}: {pngJson}");

        // 2) HEIC image read decodes transparently via LibHeifSharp and attaches standard PNG/JPEG VisualOutput
        var heicRes = await functions.ReadSystemFileAsync(heicPath);
        AssertTrue(heicRes.Success, $"HEIC read failed: {heicRes.Message}");
        AssertEqual(1, heicRes.VisualOutputs.Count, "HEIC read must attach 1 ToolVisualOutput");
        AssertTrue(heicRes.VisualOutputs[0].MimeType is "image/png" or "image/jpeg",
            $"HEIC VisualOutput must be standard PNG/JPEG, got {heicRes.VisualOutputs[0].MimeType}");
        AssertEqual(128, heicRes.VisualOutputs[0].OriginalWidth, "HEIC original width");

        // 3) Text line selectors are rejected cleanly on images
        var selectorRes = await functions.ReadSystemFileAsync(pngPath, startLine: 1, endLine: 10);
        AssertTrue(!selectorRes.Success && selectorRes.Message.Contains("only 'path'", StringComparison.Ordinal),
            $"line selectors on image should fail clearly, got: {selectorRes.Message}");

        // 4) Degraded no-image mode denies image inspection
        using (ToolExecutionContext.EnterMediaContext(new ToolConversationMediaContext(
                   AllowImageAccess: false,
                   WorkspaceDirectory: harness.Root,
                   ActiveScopeDirectories: [harness.Root],
                   LatestUserTurnImageAttachments: [],
                   ConversationImageAttachments: [])))
        {
            var degradedRes = await functions.ReadSystemFileAsync(pngPath);
            AssertTrue(!degradedRes.Success && degradedRes.VisualOutputs.Count == 0,
                $"degraded no-image mode must refuse image read, got Success={degradedRes.Success}");
        }

        // 5) PTC suppression returns metadata with zero VisualOutputs
        using (ToolExecutionContext.EnterVisualOutputsSuppressed())
        {
            var ptcRes = await functions.ReadSystemFileAsync(pngPath);
            AssertTrue(ptcRes.Success && ptcRes.VisualOutputs.Count == 0
                       && ptcRes.Message.Contains("execute_program", StringComparison.Ordinal),
                $"PTC suppressed image read must return metadata only with 0 VisualOutputs, got: {ptcRes.Message}");
        }

        // 6) Plain text read remains unaffected
        var txtRes = await functions.ReadSystemFileAsync(txtPath);
        AssertTrue(txtRes.Success && txtRes.VisualOutputs.Count == 0 && txtRes.ToJson().Contains("1 | hello line 1", StringComparison.Ordinal),
            $"text read regression: {txtRes.ToJson()}");
    }

    static async Task TestAgentLoopToolVisualInjectionAndSlidingWindowAsync()
    {
        var capturedRounds = new List<List<OpenAI.Chat.ChatMessage>>();
        var samplePng = CreateSolidPngBytes(64, 64, new SKColor(240, 100, 30));

        // 3 tool rounds reading 7 + 7 = 14 images total (> MaxActiveToolVisualImages = 12) -> round 3 clears round 1's images!
        var transport = new CapturingScriptedTransport("chat", capturedRounds, [
            _ => YieldBatchReadImagesAsync(
                ["c0", "c1", "c2", "c3", "c4", "c5", "c6"],
                ["p0.png", "p1.png", "p2.png", "p3.png", "p4.png", "p5.png", "p6.png"]),
            _ => YieldBatchReadImagesAsync(
                ["c7", "c8", "c9", "c10", "c11", "c12", "c13"],
                ["p7.png", "p8.png", "p9.png", "p10.png", "p11.png", "p12.png", "p13.png"]),
            _ => YieldPlainTextAsync("saw all images")
        ]);

        var registry = new DelegateRegistry((name, args, _) =>
        {
            var doc = JsonDocument.Parse(args);
            var p = doc.RootElement.GetProperty("path").GetString()!;
            var vis = new ToolVisualOutput(p, Path.GetFileName(p), "image/png", samplePng, 64, 64, 64, 64);
            return Task.FromResult(FunctionResult.SuccessResult(
                "Image loaded for visual inspection.",
                new { path = p, kind = "image" },
                visualOutputs: [vis]));
        });

        var (request, context) = BuildTestLoopRequest(transport, registry, ToolApprovalMode.Off, maxParallel: 4);
        var outcome = await new AgentLoopEngine().RunAsync(request, NullAgentLoopObserver.Instance, CancellationToken.None);

        AssertTrue(outcome.Succeeded && outcome.FinalText == "saw all images", $"expected success, got: {outcome.FinalText}");
        AssertEqual(3, capturedRounds.Count, "expected 3 model rounds");

        // Round 2: must contain ToolChatMessages followed by ONE transient UserChatMessage carrying 7 ImageParts
        var r2 = capturedRounds[1];
        AssertTrue(r2[^1] is UserChatMessage, $"round 2 must end with transient visual UserChatMessage, got {r2[^1].GetType().Name}");
        var r2Visual = (UserChatMessage)r2[^1];
        var r2ImageParts = r2Visual.Content.Where(p => p.Kind == ChatMessageContentPartKind.Image).ToList();
        AssertEqual(7, r2ImageParts.Count, "round 2 transient visual message must carry 7 ImageParts");
        AssertTrue(r2[^2] is ToolChatMessage, "transient visual UserChatMessage must appear strictly after all ToolChatMessages");

        // Verify Responses API translation handles the transient visual message cleanly with 7 InputImage parts
        var responseItems = ResponsesCallHelpers.BuildInputItems(r2);
        var lastRespMsg = responseItems[^1] as MessageResponseItem;
        AssertTrue(lastRespMsg != null && lastRespMsg.Content.Count(p => p.Kind == ResponseContentPartKind.InputImage) == 7,
            "ResponsesCallHelpers.BuildInputItems must project all 7 tool visual images as InputImage parts");

        // Round 3: adding 7 more images (total 14 > cap 12) must clear Round 1's visual message to text-only placeholder
        var r3 = capturedRounds[2];
        var allR3ImageParts = r3.OfType<UserChatMessage>()
            .SelectMany(m => m.Content)
            .Count(p => p.Kind == ChatMessageContentPartKind.Image);
        AssertEqual(7, allR3ImageParts, "sliding cap must clear older round's 7 images and retain only the newest 7 images");
        var clearedNotice = r3.OfType<UserChatMessage>()
            .SelectMany(m => m.Content)
            .Where(p => p.Kind == ChatMessageContentPartKind.Text)
            .Select(p => p.Text)
            .FirstOrDefault(t => t != null && t.Contains("Earlier tool visual output cleared", StringComparison.Ordinal));
        AssertTrue(clearedNotice != null, "evicted visual message must be replaced with a clear text notice");

        // Context & ApprovalUserRequests invariants: transient visual messages never enter persisted context or ApprovalUserRequests!
        AssertEqual(1, context.ApprovalUserRequests.Count, "transient tool visual messages must NEVER enter ApprovalUserRequests");
        AssertEqual("read files", context.ApprovalUserRequests[0], "ApprovalUserRequests must contain only original user request");
        AssertTrue(context.Messages.Count(m => m.Role == "user") == 1, "transient tool visual messages must NEVER persist into context.Messages");
    }

    static async Task TestAgentLoopToolVisualMergesWithBoundaryMessageAsync()
    {
        var capturedRounds = new List<List<OpenAI.Chat.ChatMessage>>();
        var samplePng = CreateSolidPngBytes(48, 48, new SKColor(10, 120, 240));
        await using var bg = new BackgroundJobService(Log.Logger);
        var injector = new BackgroundJobBoundaryInjector(bg, "conv-merge");

        var transport = new CapturingScriptedTransport("chat", capturedRounds, [
            _ => YieldBatchReadImagesAsync(["c0"], ["merged.png"]),
            _ => YieldPlainTextAsync("merged ok")
        ]);

        var registry = new DelegateRegistry(async (name, args, ct) =>
        {
            // Trigger a background job completion during the same round as read_system_file(image)
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bg.StartJob("conv-merge", BackgroundJobKind.ShellCommand, "bg-step", (_, _) =>
            {
                done.TrySetResult();
                return Task.FromResult(new BackgroundJobCompletion(BackgroundJobState.Succeeded, "bg finished", ExitCode: 0));
            });
            await done.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            await Task.Delay(50, ct);

            var vis = new ToolVisualOutput("/tmp/merged.png", "merged.png", "image/png", samplePng, 48, 48, 48, 48);
            return FunctionResult.SuccessResult("Image loaded.", new { path = "/tmp/merged.png" }, visualOutputs: [vis]);
        });

        var (request, context) = BuildTestLoopRequest(transport, registry, ToolApprovalMode.Off, maxParallel: 1, injector: injector);
        var outcome = await new AgentLoopEngine().RunAsync(request, NullAgentLoopObserver.Instance, CancellationToken.None);

        AssertTrue(outcome.Succeeded && outcome.FinalText == "merged ok", $"expected merged ok, got: {outcome.FinalText}");
        var r2 = capturedRounds[1];
        // Verify there are NO adjacent UserChatMessages anywhere in Round 2
        for (var i = 1; i < r2.Count; i++)
        {
            AssertTrue(!(r2[i - 1] is UserChatMessage && r2[i] is UserChatMessage),
                $"found adjacent UserChatMessages at indices {i - 1} and {i}");
        }

        var lastUser = r2[^1] as UserChatMessage;
        AssertTrue(lastUser != null, "round 2 must end with merged UserChatMessage");
        var mergedText = string.Concat(lastUser!.Content.Where(p => p.Kind == ChatMessageContentPartKind.Text).Select(p => p.Text));
        AssertTrue(mergedText.Contains("<background_job_completed", StringComparison.Ordinal)
                   && mergedText.Contains("merged.png", StringComparison.Ordinal),
            $"merged UserChatMessage must carry both boundary notice and visual header, got: {mergedText}");
        AssertEqual(1, lastUser.Content.Count(p => p.Kind == ChatMessageContentPartKind.Image),
            "merged UserChatMessage must retain the image part");
        AssertEqual(1, context.ApprovalUserRequests.Count, "neither background notice nor visual message may enter ApprovalUserRequests");
    }

    static async Task TestAgentLoopToolVisualProactiveAndReactiveFallbackAsync()
    {
        var samplePng = CreateSolidPngBytes(64, 64, new SKColor(200, 180, 40));

        // ── Subtest A: Proactive fallback when ModelMetadata.InputModalities explicitly excludes "image" ──
        {
            var captured = new List<List<OpenAI.Chat.ChatMessage>>();
            var fallbackCalls = 0;
            var transport = new CapturingScriptedTransport("chat", captured, [
                _ => YieldBatchReadImagesAsync(["c0"], ["wing.png"]),
                _ => YieldPlainTextAsync("it is a butterfly wing")
            ]);
            var registry = new DelegateRegistry((_, _, _) =>
            {
                var vis = new ToolVisualOutput("/tmp/wing.png", "wing.png", "image/png", samplePng, 64, 64, 64, 64);
                return Task.FromResult(FunctionResult.SuccessResult("Image loaded.", new { path = "/tmp/wing.png" }, visualOutputs: [vis]));
            });

            var (baseReq, context) = BuildTestLoopRequest(transport, registry, ToolApprovalMode.Off, maxParallel: 1);
            var textOnlyMeta = baseReq.Runtime.ModelMetadata with
            {
                InputModalities = new HashSet<string>(["text"], StringComparer.OrdinalIgnoreCase)
            };
            var req = new AgentLoopRequest
            {
                Runtime = baseReq.Runtime with { ModelMetadata = textOnlyMeta },
                Messages = baseReq.Messages,
                Context = baseReq.Context,
                FunctionRegistry = baseReq.FunctionRegistry,
                Policy = baseReq.Policy,
                GetRetryOptions = baseReq.GetRetryOptions,
                GetApprovalMode = baseReq.GetApprovalMode,
                GetSensitiveLocations = baseReq.GetSensitiveLocations,
                GetMaxParallelToolCalls = baseReq.GetMaxParallelToolCalls,
                RebuildMessages = baseReq.RebuildMessages,
                EnterToolScope = baseReq.EnterToolScope,
                InitialDelegatedTask = baseReq.InitialDelegatedTask,
                DescribeToolImagesAsync = (_, imgs, _) =>
                {
                    Interlocked.Increment(ref fallbackCalls);
                    return Task.FromResult<string?>($"A butterfly wing pattern ({imgs.Count} image).");
                }
            };

            var outcome = await new AgentLoopEngine().RunAsync(req, NullAgentLoopObserver.Instance, CancellationToken.None);
            AssertTrue(outcome.Succeeded && outcome.FinalText == "it is a butterfly wing", "proactive fallback turn should succeed");
            AssertEqual(1, fallbackCalls, "proactive fallback must invoke ImageRecognition once");

            var r2 = captured[1];
            var anyImageParts = r2.SelectMany(m => m.Content).Any(p => p.Kind == ChatMessageContentPartKind.Image);
            AssertTrue(!anyImageParts, "text-only model must NEVER receive binary ImagePart");
            var toolMsg = context.Messages.First(m => m.Role == "tool" && m.ToolCallId == "c0");
            AssertTrue(toolMsg.Content!.Contains("butterfly wing pattern", StringComparison.Ordinal)
                       && toolMsg.Content.Contains("image_recognition_fallback", StringComparison.Ordinal),
                $"ToolChatMessage should carry proactive visualDescription, got: {toolMsg.Content}");
        }

        // ── Subtest B: Reactive fallback when unknown model rejects image with HTTP 400, then stays in fallback for round 3 ──
        {
            var captured = new List<List<OpenAI.Chat.ChatMessage>>();
            var fallbackCalls = 0;
            var transport = new CapturingScriptedTransport("chat", captured, [
                _ => YieldBatchReadImagesAsync(["r1"], ["first.png"]),
                _ => throw new InvalidOperationException("HTTP 400: vision is not supported for this model"),
                _ => YieldBatchReadImagesAsync(["r2"], ["second.png"]),
                _ => YieldPlainTextAsync("recovered reactively and stayed text-only")
            ]);
            var registry = new DelegateRegistry((_, args, _) =>
            {
                var p = JsonDocument.Parse(args).RootElement.GetProperty("path").GetString()!;
                var vis = new ToolVisualOutput(p, Path.GetFileName(p), "image/png", samplePng, 64, 64, 64, 64);
                return Task.FromResult(FunctionResult.SuccessResult("Image loaded.", new { path = p }, visualOutputs: [vis]));
            });

            var (baseReq, context) = BuildTestLoopRequest(transport, registry, ToolApprovalMode.Off, maxParallel: 1);
            var req = new AgentLoopRequest
            {
                Runtime = baseReq.Runtime,
                Messages = baseReq.Messages,
                Context = baseReq.Context,
                FunctionRegistry = baseReq.FunctionRegistry,
                Policy = baseReq.Policy,
                GetRetryOptions = baseReq.GetRetryOptions,
                GetApprovalMode = baseReq.GetApprovalMode,
                GetSensitiveLocations = baseReq.GetSensitiveLocations,
                GetMaxParallelToolCalls = baseReq.GetMaxParallelToolCalls,
                RebuildMessages = baseReq.RebuildMessages,
                EnterToolScope = baseReq.EnterToolScope,
                InitialDelegatedTask = baseReq.InitialDelegatedTask,
                DescribeToolImagesAsync = (_, imgs, _) =>
                {
                    var n = Interlocked.Increment(ref fallbackCalls);
                    return Task.FromResult<string?>($"Observed #{n}: {imgs[0].Label}");
                }
            };

            var outcome = await new AgentLoopEngine().RunAsync(req, NullAgentLoopObserver.Instance, CancellationToken.None);
            AssertTrue(outcome.Succeeded && outcome.FinalText == "recovered reactively and stayed text-only",
                $"reactive fallback should recover and finish cleanly, got: {outcome.FinalText}");
            AssertEqual(2, fallbackCalls, "expected 1 reactive fallback for first.png + 1 proactive fallback for second.png");

            // Attempt 2 (captured[1]) had the rejected image; retry Attempt 3 (captured[2]) must have ZERO image parts and carry the fallback text
            AssertTrue(captured[1].SelectMany(m => m.Content).Any(p => p.Kind == ChatMessageContentPartKind.Image),
                "optimistic unknown-model attempt must send image first");
            AssertTrue(!captured[2].SelectMany(m => m.Content).Any(p => p.Kind == ChatMessageContentPartKind.Image),
                "reactive retry must strip all image parts");
            var retryText = string.Concat(captured[2][^1].Content.Where(p => p.Kind == ChatMessageContentPartKind.Text).Select(p => p.Text));
            AssertTrue(retryText.Contains("Observed #1: first.png", StringComparison.Ordinal),
                $"reactive retry must deliver ImageRecognition description, got: {retryText}");

            // Round 4 (captured[3]) after reading second.png must already stay in proactive fallback with ZERO image parts!
            AssertTrue(!captured[3].SelectMany(m => m.Content).Any(p => p.Kind == ChatMessageContentPartKind.Image),
                "subsequent rounds after reactive fallback must stay text-only");
            var r2Tool = context.Messages.First(m => m.Role == "tool" && m.ToolCallId == "r2");
            AssertTrue(r2Tool.Content!.Contains("Observed #2: second.png", StringComparison.Ordinal),
                $"second.png should be described directly inside ToolChatMessage, got: {r2Tool.Content}");
        }
    }

    static async Task TestAttachmentStoreHeicAndBmpImportAsync()
    {
        using var harness = new TestHarness();
        var store = new AttachmentStoreService(harness.PathService, Log.Logger);
        var srcDir = Path.Combine(harness.Root, "src-attachments");
        Directory.CreateDirectory(srcDir);

        // 1) Real HEIC import becomes AttachmentKind.Image with standard PNG/JPEG stored file
        var heicSrc = Path.Combine(srcDir, "IMG_6999.HEIC");
        await File.WriteAllBytesAsync(heicSrc, CreateRealHeifBytes(160, 120, HeifCompressionFormat.Hevc, r: 70, g: 130, b: 190));

        var heicAtt = await store.ImportLocalFileAsync(heicSrc, loadPreview: false);
        AssertEqual(AttachmentKind.Image, heicAtt.Kind, "HEIC attachment must be classified as AttachmentKind.Image");
        AssertEqual("IMG_6999.HEIC", heicAtt.FileName, "original FileName should be preserved");
        AssertTrue(heicAtt.MimeType is "image/png" or "image/jpeg", $"stored HEIC mime must be standard PNG/JPEG, got {heicAtt.MimeType}");
        AssertEqual(160, heicAtt.Width, "HEIC attachment width");
        AssertEqual(120, heicAtt.Height, "HEIC attachment height");
        AssertTrue(File.Exists(heicAtt.StoredPath) && (heicAtt.StoredPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || heicAtt.StoredPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)),
            $"HEIC StoredPath must be a standard image file on disk, got {heicAtt.StoredPath}");

        // 2) BMP import becomes AttachmentKind.Image
        var bmpSrc = Path.Combine(srcDir, "diagram.bmp");
        await File.WriteAllBytesAsync(bmpSrc, CreateMinimal24BitBmp(90, 70, r: 210, g: 90, b: 30));
        var bmpAtt = await store.ImportLocalFileAsync(bmpSrc, loadPreview: false);
        AssertEqual(AttachmentKind.Image, bmpAtt.Kind, "BMP attachment must be classified as AttachmentKind.Image");
        AssertEqual(90, bmpAtt.Width, "BMP attachment width");
        AssertEqual(70, bmpAtt.Height, "BMP attachment height");

        // 3) Corrupt HEIC falls back safely to AttachmentKind.Unknown without crashing
        var corruptHeicSrc = Path.Combine(srcDir, "broken.heic");
        await File.WriteAllBytesAsync(corruptHeicSrc, "not a valid heic file"u8.ToArray());
        var corruptAtt = await store.ImportLocalFileAsync(corruptHeicSrc, loadPreview: false);
        AssertEqual(AttachmentKind.Unknown, corruptAtt.Kind, "corrupt HEIC must fall back to AttachmentKind.Unknown");
        AssertTrue(File.Exists(corruptAtt.StoredPath), "corrupt HEIC raw file should still be preserved");
    }

    // ── Helpers for LocalImageInspectionTests ──

    private static byte[] CreateSolidPngBytes(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] CreateSolidJpegBytes(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    private static byte[] CreateMinimal24BitBmp(int width, int height, byte r, byte g, byte b)
    {
        var rowStride = ((width * 3) + 3) & ~3;
        var pixelSize = rowStride * height;
        var fileSize = 54 + pixelSize;
        using var ms = new MemoryStream(fileSize);
        using var bw = new BinaryWriter(ms);
        // BITMAPFILEHEADER
        bw.Write((byte)'B');
        bw.Write((byte)'M');
        bw.Write(fileSize);
        bw.Write(0);
        bw.Write(54);
        // BITMAPINFOHEADER
        bw.Write(40);
        bw.Write(width);
        bw.Write(height);
        bw.Write((short)1);
        bw.Write((short)24);
        bw.Write(0);
        bw.Write(pixelSize);
        bw.Write(2835);
        bw.Write(2835);
        bw.Write(0);
        bw.Write(0);
        var row = new byte[rowStride];
        for (var x = 0; x < width; x++)
        {
            row[x * 3] = b;
            row[x * 3 + 1] = g;
            row[x * 3 + 2] = r;
        }
        for (var y = 0; y < height; y++)
            bw.Write(row);
        return ms.ToArray();
    }

    private static byte[] CreateRealHeifBytes(int width, int height, HeifCompressionFormat format, byte r, byte g, byte b)
    {
        HeifNativeLibraryResolver.EnsureRegistered();
        using var context = new HeifContext();
        var descriptors = context.GetEncoderDescriptors(format);
        AssertTrue(descriptors.Count > 0, $"LibHeif.Native must provide an encoder for {format}");

        using var heifImage = new HeifImage(width, height, HeifColorspace.Rgb, HeifChroma.InterleavedRgb24);
        heifImage.AddPlane(HeifChannel.Interleaved, width, height, 8);
        var plane = heifImage.GetPlane(HeifChannel.Interleaved);
        var row = new byte[width * 3];
        for (var x = 0; x < width; x++)
        {
            row[x * 3] = r;
            row[x * 3 + 1] = g;
            row[x * 3 + 2] = b;
        }
        for (var y = 0; y < height; y++)
            Marshal.Copy(row, 0, IntPtr.Add(plane.Scan0, y * plane.Stride), row.Length);

        using var encoder = context.GetEncoder(descriptors[0]);
        encoder.SetLossyQuality(90);
        context.EncodeImage(heifImage, encoder);
        using var ms = new MemoryStream();
        context.WriteToStream(ms);
        return ms.ToArray();
    }

    private static async IAsyncEnumerable<NormalizedUpdate> YieldBatchReadImagesAsync(string[] callIds, string[] paths)
    {
        for (var i = 0; i < callIds.Length; i++)
        {
            var args = JsonSerializer.Serialize(new { path = paths[i] });
            yield return new NormalizedUpdate(
                ToolCallIndex: i,
                ToolCallId: callIds[i],
                ToolCallName: "read_system_file",
                ToolCallArgumentsDelta: args,
                ToolCallCompleted: true);
        }
        yield return new NormalizedUpdate(FinishReason: TransportFinishReason.ToolCalls);
        await Task.CompletedTask;
    }

    private sealed class CapturingScriptedTransport(
        string id,
        List<List<OpenAI.Chat.ChatMessage>> captured,
        IReadOnlyList<Func<CancellationToken, IAsyncEnumerable<NormalizedUpdate>>> rounds) : ICompletionTransport
    {
        private int _round;

        public string TransportId => id;

        public async IAsyncEnumerable<NormalizedUpdate> StreamUpdatesAsync(
            EffectiveRequestRuntimeSnapshot runtime,
            IReadOnlyList<OpenAI.Chat.ChatMessage> messages,
            int maxOutputTokens,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            captured.Add(messages.ToList());
            var idx = Interlocked.Increment(ref _round) - 1;
            var seq = rounds[idx](cancellationToken);
            await foreach (var item in seq.WithCancellation(cancellationToken))
                yield return item;
        }

        public void AppendAssistantWithTools(List<OpenAI.Chat.ChatMessage> messages, string content, IReadOnlyList<ToolCallInfo> toolCalls, string? reasoningContent)
        {
            var msg = new AssistantChatMessage(content ?? string.Empty);
            foreach (var c in toolCalls)
                msg.ToolCalls.Add(ChatToolCall.CreateFunctionToolCall(c.Id, c.FunctionName, BinaryData.FromString(c.Arguments)));
            messages.Add(msg);
        }

        public void AppendToolResult(List<OpenAI.Chat.ChatMessage> messages, string callId, string resultJson)
            => messages.Add(new ToolChatMessage(callId, resultJson));

        public bool IsToolCallArgumentsComplete(string? arguments) => true;
    }

    private sealed class StubKnowledgeBaseService(string kbPath) : IKnowledgeBaseService
    {
        public string KnowledgeBasePath => kbPath;
        public Task CreateFileAsync(string relativePath, string content, string[]? tags = null) => Task.CompletedTask;
        public Task<List<KnowledgeSearchResult>> SearchAsync(string query, int maxResults = 5) => Task.FromResult(new List<KnowledgeSearchResult>());
        public Task<List<SimilarKnowledgeFile>> FindSimilarFilesAsync(string content, double minSimilarity, int maxResults = 3) => Task.FromResult(new List<SimilarKnowledgeFile>());
        public Task<List<DuplicateFileCluster>> DetectDuplicateClustersAsync(double minSimilarity) => Task.FromResult(new List<DuplicateFileCluster>());
        public Task<bool> FileExistsAsync(string relativePath) => Task.FromResult(false);
        public Task RefreshVectorCacheAsync() => Task.CompletedTask;
        public Task<VectorIndexRebuildResult> RebuildVectorIndexAsync()
            => Task.FromResult(new VectorIndexRebuildResult { EmbeddingConfigured = true });
    }
}
