using LibHeifSharp;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Athena.UI.Services.Media;

/// <summary>
/// 标准化后的图像载荷：保证格式为所有主流视觉模型普遍接受的 PNG / JPEG / WebP / GIF，
/// 且尺寸与 EXIF 方向已完成约束/摆正。
/// </summary>
public sealed record NormalizedImagePayload(
    byte[] ImageBytes,
    string MimeType,
    int Width,
    int Height,
    int OriginalWidth,
    int OriginalHeight,
    string? SourcePath,
    string Label,
    string OriginalFormat,
    bool WasTranscoded,
    bool WasResized);

/// <summary>
/// 统一跨平台图像识别、解码与归一化管线（复用于本地读图工具、附件导入、模型请求投影与 Computer Use 参考图）。
/// <list type="bullet">
/// <item>常见栅格图（PNG / JPEG / WebP / GIF / BMP / ICO）：通过 <c>SkiaSharp</c> 解码并自动应用 EXIF 旋转。</item>
/// <item>HEIC / HEIF / AVIF：通过 <c>LibHeifSharp</c> + <c>LibHeif.Native</c> 跨平台解码（自动应用旋转与 10-bit HDR 转 8-bit）；
/// 在未安装 Homebrew <c>libheif</c> 的 macOS 上透明回退系统自带 <c>sips</c>。</item>
/// </list>
/// </summary>
public static class ImageMediaNormalizer
{
    public const long DefaultMaxSourceFileBytes = 30L * 1024 * 1024;
    public const int DefaultToolInspectionMaxDimension = 1536;
    public const int DefaultAttachmentModelMaxDimension = 2048;

    private const int DefaultMaxEncodedPngBytes = 1200 * 1024;
    private const int DefaultMaxPassthroughJpegBytes = 2400 * 1024;
    private const int DefaultMaxPassthroughWebpOrGifBytes = 2000 * 1024;
    private const int DefaultJpegQuality = 90;
    private const int ArchivalJpegQuality = 95;

    /// <summary>主流多模态接口可直接接受的图片扩展名。</summary>
    public static readonly IReadOnlySet<string> DirectModelImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif"
    };

    /// <summary>由 <c>LibHeifSharp</c> 负责解码的 ISO-BMFF 容器格式。</summary>
    public static readonly IReadOnlySet<string> HeifContainerExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".heic", ".heif", ".hif", ".avif"
    };

    /// <summary>全部可识别为本地图片的扩展名（含需转码的 HEIC/HEIF/AVIF/BMP/ICO）。</summary>
    public static readonly IReadOnlySet<string> SupportedImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".ico", ".heic", ".heif", ".hif", ".avif"
    };

    /// <summary>按扩展名判定是否为受支持的图片格式。</summary>
    public static bool IsSupportedImageExtension(string? pathOrExtension)
    {
        var ext = NormalizeExtension(pathOrExtension);
        return !string.IsNullOrEmpty(ext) && SupportedImageExtensions.Contains(ext);
    }

    /// <summary>按扩展名判定是否为可直接透传给视觉模型的常见图片格式。</summary>
    public static bool IsDirectModelImageExtension(string? pathOrExtension)
    {
        var ext = NormalizeExtension(pathOrExtension);
        return !string.IsNullOrEmpty(ext) && DirectModelImageExtensions.Contains(ext);
    }

    /// <summary>按扩展名判定是否需要 HEIF/AVIF 容器解码。</summary>
    public static bool IsHeifContainerExtension(string? pathOrExtension)
    {
        var ext = NormalizeExtension(pathOrExtension);
        return !string.IsNullOrEmpty(ext) && HeifContainerExtensions.Contains(ext);
    }

    /// <summary>
    /// 结合扩展名与文件头魔数判断给定本地文件是否为图片（不依赖单一后缀，容忍改后缀或无后缀图片）。
    /// </summary>
    public static bool IsImageFile(string fullPath, out string detectedFormat)
    {
        detectedFormat = string.Empty;
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        var ext = NormalizeExtension(fullPath);
        if (File.Exists(fullPath))
        {
            try
            {
                Span<byte> header = stackalloc byte[32];
                using var stream = File.OpenRead(fullPath);
                var read = stream.Read(header);
                if (read > 0 && TryDetectFormatFromHeader(header[..read], out var headerFormat))
                {
                    detectedFormat = headerFormat;
                    return true;
                }
            }
            catch
            {
                // 无法嗅探文件头时退回后缀判定。
            }
        }

        if (!string.IsNullOrEmpty(ext) && SupportedImageExtensions.Contains(ext))
        {
            detectedFormat = ext.TrimStart('.').ToLowerInvariant();
            return true;
        }

        return false;
    }

    /// <summary>嗅探字节头中的常见图片格式（PNG / JPEG / GIF / WEBP / BMP / HEIC / HEIF / AVIF）。</summary>
    public static bool TryDetectFormatFromHeader(ReadOnlySpan<byte> header, out string format)
    {
        format = string.Empty;
        if (header.Length >= 8
            && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
            && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
        {
            format = "png";
            return true;
        }

        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
        {
            format = "jpeg";
            return true;
        }

        if (header.Length >= 6
            && header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F'
            && header[3] == (byte)'8' && (header[4] == (byte)'7' || header[4] == (byte)'9')
            && header[5] == (byte)'a')
        {
            format = "gif";
            return true;
        }

        if (header.Length >= 12
            && header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
            && header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
        {
            format = "webp";
            return true;
        }

        if (header.Length >= 2 && header[0] == (byte)'B' && header[1] == (byte)'M')
        {
            format = "bmp";
            return true;
        }

        // ISO Base Media File Format: bytes 4..7 == "ftyp", major brand at 8..11 (and compatible brands at 16+)
        if (header.Length >= 12
            && header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p')
        {
            var major = System.Text.Encoding.ASCII.GetString(header.Slice(8, 4));
            if (IsAvifBrand(major))
            {
                format = "avif";
                return true;
            }
            if (IsHeifBrand(major))
            {
                format = "heic";
                return true;
            }
            // 检查 compatible brands（从偏移 16 开始，每 4 字节一个）
            for (var offset = 16; offset + 4 <= header.Length; offset += 4)
            {
                var brand = System.Text.Encoding.ASCII.GetString(header.Slice(offset, 4));
                if (IsAvifBrand(brand))
                {
                    format = "avif";
                    return true;
                }
                if (IsHeifBrand(brand))
                {
                    format = "heic";
                    return true;
                }
            }
        }

        return false;
    }

    public static string TryGetDirectImageMimeType(string? pathOrExtension)
    {
        return NormalizeExtension(pathOrExtension) switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => "application/octet-stream"
        };
    }

    /// <summary>
    /// 读取并归一化本地图片，供视觉模型直接查看（长边缩放 + 格式转为 PNG/JPEG/WebP/GIF + EXIF 摆正）。
    /// </summary>
    public static bool TryNormalizeFileForModel(
        string fullPath,
        out NormalizedImagePayload? payload,
        out string? error,
        int maxDimension = DefaultToolInspectionMaxDimension,
        long maxSourceFileBytes = DefaultMaxSourceFileBytes,
        string? label = null,
        bool allowWebpAndGifPassthrough = false)
    {
        payload = null;
        error = null;

        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            error = $"Image file not found: '{fullPath}'.";
            return false;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Could not inspect image '{Path.GetFileName(fullPath)}': {ex.Message}";
            return false;
        }

        if (info.Length <= 0)
        {
            error = $"Image file is empty: '{Path.GetFileName(fullPath)}'.";
            return false;
        }

        if (info.Length > maxSourceFileBytes)
        {
            error = $"Image file '{Path.GetFileName(fullPath)}' ({info.Length / (1024 * 1024)} MB) exceeds the {maxSourceFileBytes / (1024 * 1024)} MB limit.";
            return false;
        }

        byte[] rawBytes;
        try
        {
            rawBytes = File.ReadAllBytes(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Could not read image '{Path.GetFileName(fullPath)}': {ex.Message}";
            return false;
        }

        var ext = NormalizeExtension(fullPath);
        var displayLabel = string.IsNullOrWhiteSpace(label) ? Path.GetFileName(fullPath) : label.Trim();
        return TryNormalizeBytesForModel(
            rawBytes,
            ext,
            displayLabel,
            fullPath,
            out payload,
            out error,
            maxDimension,
            allowWebpAndGifPassthrough);
    }

    /// <summary>
    /// 将原始图片字节归一化为模型可直接消费的标准图像载荷。
    /// </summary>
    public static bool TryNormalizeBytesForModel(
        byte[] rawBytes,
        string? sourceExtension,
        string label,
        string? sourcePath,
        out NormalizedImagePayload? payload,
        out string? error,
        int maxDimension = DefaultToolInspectionMaxDimension,
        bool allowWebpAndGifPassthrough = false)
    {
        payload = null;
        error = null;

        if (rawBytes is null || rawBytes.Length == 0)
        {
            error = $"Image '{label}' is empty.";
            return false;
        }

        var ext = NormalizeExtension(sourceExtension);
        TryDetectFormatFromHeader(rawBytes.AsSpan(0, Math.Min(32, rawBytes.Length)), out var headerFormat);
        var originalFormat = !string.IsNullOrEmpty(headerFormat)
            ? headerFormat
            : ext.TrimStart('.').ToLowerInvariant();
        var isHeif = headerFormat is "heic" or "heif" or "avif" || HeifContainerExtensions.Contains(ext);

        SKBitmap? decoded = null;
        try
        {
            if (!TryDecodeToBitmap(rawBytes, isHeif, out decoded, out var hasAlpha, out var wasRotated, out var decodeError)
                || decoded is null)
            {
                error = decodeError ?? $"Could not decode image '{label}'.";
                return false;
            }

            var origW = decoded.Width;
            var origH = decoded.Height;
            var maxSide = Math.Max(origW, origH);
            var needsResize = maxDimension > 0 && maxSide > maxDimension;

            // 满足原样透传条件时直接保留原始字节，零重编码开销。
            if (!needsResize && !wasRotated && !isHeif)
            {
                if ((headerFormat == "png" || ext == ".png") && rawBytes.Length <= DefaultMaxEncodedPngBytes)
                {
                    payload = new(rawBytes, "image/png", origW, origH, origW, origH, sourcePath, label,
                        string.IsNullOrEmpty(originalFormat) ? "png" : originalFormat, WasTranscoded: false, WasResized: false);
                    return true;
                }

                if ((headerFormat == "jpeg" || ext is ".jpg" or ".jpeg") && rawBytes.Length <= DefaultMaxPassthroughJpegBytes)
                {
                    payload = new(rawBytes, "image/jpeg", origW, origH, origW, origH, sourcePath, label,
                        string.IsNullOrEmpty(originalFormat) ? "jpeg" : originalFormat, WasTranscoded: false, WasResized: false);
                    return true;
                }

                if (allowWebpAndGifPassthrough && rawBytes.Length <= DefaultMaxPassthroughWebpOrGifBytes)
                {
                    if (headerFormat == "webp" || ext == ".webp")
                    {
                        payload = new(rawBytes, "image/webp", origW, origH, origW, origH, sourcePath, label, "webp",
                            WasTranscoded: false, WasResized: false);
                        return true;
                    }
                    if (headerFormat == "gif" || ext == ".gif")
                    {
                        payload = new(rawBytes, "image/gif", origW, origH, origW, origH, sourcePath, label, "gif",
                            WasTranscoded: false, WasResized: false);
                        return true;
                    }
                }
            }

            var targetW = origW;
            var targetH = origH;
            if (needsResize)
            {
                var scale = maxDimension / (double)maxSide;
                targetW = Math.Max(1, (int)Math.Round(origW * scale));
                targetH = Math.Max(1, (int)Math.Round(origH * scale));
            }

            SKBitmap? resized = null;
            try
            {
                var source = decoded;
                if (targetW != origW || targetH != origH)
                {
                    resized = decoded.Resize(
                        new SKImageInfo(targetW, targetH, decoded.ColorType, decoded.AlphaType),
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                    if (resized is not null)
                        source = resized;
                }

                if (!TryEncodeStandard(source, hasAlpha, preferHighQualityArchival: false, out var encodedBytes, out var mimeType))
                {
                    error = $"Failed to encode normalized image '{label}'.";
                    return false;
                }

                var wasTranscoded = isHeif
                    || wasRotated
                    || !string.Equals(TryGetDirectImageMimeType(ext), mimeType, StringComparison.OrdinalIgnoreCase);

                payload = new NormalizedImagePayload(
                    encodedBytes!,
                    mimeType!,
                    source.Width,
                    source.Height,
                    origW,
                    origH,
                    sourcePath,
                    label,
                    string.IsNullOrEmpty(originalFormat) ? "image" : originalFormat,
                    wasTranscoded,
                    WasResized: source.Width != origW || source.Height != origH);
                return true;
            }
            finally
            {
                resized?.Dispose();
            }
        }
        finally
        {
            decoded?.Dispose();
        }
    }

    /// <summary>
    /// 用于附件导入期：把 HEIC / HEIF / AVIF / BMP / ICO 等非通用格式以全分辨率高质量解码为标准 PNG 或 JPEG，
    /// 保留完整分辨率供脚本与 CV 工具后续分析，同时保证 Avalonia 预览与所有视觉模型开箱即用。
    /// </summary>
    public static bool TryDecodeToStandardArchivalImage(
        byte[] rawBytes,
        string? sourceExtension,
        string label,
        out byte[]? encodedBytes,
        out string? extension,
        out string? mimeType,
        out int width,
        out int height,
        out string? error)
    {
        encodedBytes = null;
        extension = null;
        mimeType = null;
        width = 0;
        height = 0;
        error = null;

        if (rawBytes is null || rawBytes.Length == 0)
        {
            error = $"Image '{label}' is empty.";
            return false;
        }

        var ext = NormalizeExtension(sourceExtension);
        TryDetectFormatFromHeader(rawBytes.AsSpan(0, Math.Min(32, rawBytes.Length)), out var headerFormat);
        var isHeif = headerFormat is "heic" or "heif" or "avif" || HeifContainerExtensions.Contains(ext);

        SKBitmap? decoded = null;
        try
        {
            if (!TryDecodeToBitmap(rawBytes, isHeif, out decoded, out var hasAlpha, out _, out var decodeError)
                || decoded is null)
            {
                error = decodeError ?? $"Could not decode image '{label}'.";
                return false;
            }

            width = decoded.Width;
            height = decoded.Height;

            if (!TryEncodeStandard(decoded, hasAlpha, preferHighQualityArchival: true, out encodedBytes, out mimeType))
            {
                error = $"Failed to encode decoded image '{label}'.";
                return false;
            }

            extension = string.Equals(mimeType, "image/png", StringComparison.OrdinalIgnoreCase) ? ".png" : ".jpg";
            return true;
        }
        finally
        {
            decoded?.Dispose();
        }
    }

    private static bool TryEncodeStandard(
        SKBitmap bitmap,
        bool hasAlpha,
        bool preferHighQualityArchival,
        out byte[]? bytes,
        out string? mimeType)
    {
        bytes = null;
        mimeType = null;

        using var skImage = SKImage.FromBitmap(bitmap);
        if (skImage is null) return false;

        if (hasAlpha)
        {
            using var alphaPng = skImage.Encode(SKEncodedImageFormat.Png, 100);
            if (alphaPng is not null && alphaPng.Size > 0)
            {
                bytes = alphaPng.ToArray();
                mimeType = "image/png";
                return true;
            }
        }

        if (!preferHighQualityArchival)
        {
            // 中小无损图优先 PNG（文字/UI 截图更锐利），超出体积预算时再转高质量 JPEG。
            using var pngData = skImage.Encode(SKEncodedImageFormat.Png, 100);
            if (pngData is not null && pngData.Size > 0 && pngData.Size <= DefaultMaxEncodedPngBytes)
            {
                bytes = pngData.ToArray();
                mimeType = "image/png";
                return true;
            }
        }
        else if (bitmap.Width * (long)bitmap.Height <= 2_000_000)
        {
            using var pngData = skImage.Encode(SKEncodedImageFormat.Png, 100);
            if (pngData is not null && pngData.Size > 0 && pngData.Size <= 4 * 1024 * 1024)
            {
                bytes = pngData.ToArray();
                mimeType = "image/png";
                return true;
            }
        }

        var jpegQuality = preferHighQualityArchival ? ArchivalJpegQuality : DefaultJpegQuality;
        using var jpegData = skImage.Encode(SKEncodedImageFormat.Jpeg, jpegQuality);
        if (jpegData is not null && jpegData.Size > 0)
        {
            bytes = jpegData.ToArray();
            mimeType = "image/jpeg";
            return true;
        }

        using var fallbackPng = skImage.Encode(SKEncodedImageFormat.Png, 100);
        if (fallbackPng is not null && fallbackPng.Size > 0)
        {
            bytes = fallbackPng.ToArray();
            mimeType = "image/png";
            return true;
        }

        return false;
    }

    private static bool TryDecodeToBitmap(
        byte[] rawBytes,
        bool isHeif,
        out SKBitmap? bitmap,
        out bool hasAlpha,
        out bool wasRotated,
        out string? error)
    {
        bitmap = null;
        hasAlpha = false;
        wasRotated = false;
        error = null;

        if (isHeif)
        {
            if (TryDecodeHeifViaLibHeif(rawBytes, out bitmap, out hasAlpha, out var heifError))
                return true;

            // macOS 无 Homebrew libheif 时，回退系统内置 sips。
            if (OperatingSystem.IsMacOS() && TryDecodeViaMacOsSips(rawBytes, out bitmap, out hasAlpha))
                return true;

            // 最后尝试 SkiaSharp 或本机可选解码器（例如 Linux 下 AV1/AVIF 未编入内置 libheif 时）。
            if (TryDecodeViaSkia(rawBytes, out bitmap, out hasAlpha, out wasRotated))
                return true;

            if (TryDecodeViaOptionalCliFallback(rawBytes, out bitmap, out hasAlpha))
                return true;

            error = heifError ?? "Failed to decode HEIF/HEIC/AVIF image.";
            return false;
        }

        if (TryDecodeViaSkia(rawBytes, out bitmap, out hasAlpha, out wasRotated))
            return true;

        // 扩展名误标但实际是 HEIC/AVIF 时再补试一次 LibHeifSharp。
        if (TryDecodeHeifViaLibHeif(rawBytes, out bitmap, out hasAlpha, out _))
            return true;

        error = "Could not decode image bytes. The file may be corrupted or in an unsupported format.";
        return false;
    }

    private static bool TryDecodeViaSkia(
        byte[] rawBytes,
        out SKBitmap? bitmap,
        out bool hasAlpha,
        out bool wasRotated)
    {
        bitmap = null;
        hasAlpha = false;
        wasRotated = false;

        try
        {
            using var data = SKData.CreateCopy(rawBytes);
            using var codec = SKCodec.Create(data);
            if (codec == null)
                return false;

            var origin = codec.EncodedOrigin;
            var decoded = SKBitmap.Decode(codec);
            if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
            {
                decoded?.Dispose();
                return false;
            }

            if (origin != SKEncodedOrigin.TopLeft && origin != SKEncodedOrigin.Default)
            {
                var oriented = ApplyExifOrientation(decoded, origin);
                if (!ReferenceEquals(oriented, decoded))
                {
                    decoded.Dispose();
                    decoded = oriented;
                    wasRotated = true;
                }
            }

            hasAlpha = decoded.AlphaType != SKAlphaType.Opaque && HasMeaningfulAlpha(decoded);
            bitmap = decoded;
            return true;
        }
        catch
        {
            bitmap?.Dispose();
            bitmap = null;
            return false;
        }
    }

    private static bool TryDecodeHeifViaLibHeif(
        byte[] rawBytes,
        out SKBitmap? bitmap,
        out bool hasAlpha,
        out string? error)
    {
        bitmap = null;
        hasAlpha = false;
        error = null;

        try
        {
            HeifNativeLibraryResolver.EnsureRegistered();
            using var context = new HeifContext(rawBytes);
            using var handle = context.GetPrimaryImageHandle();
            var alpha = handle.HasAlphaChannel;

            var options = new HeifDecodingOptions
            {
                ConvertHdrToEightBit = true,
                IgnoreTransformations = false
            };

            var chroma = alpha ? HeifChroma.InterleavedRgba32 : HeifChroma.InterleavedRgb24;
            using var heifImage = handle.Decode(HeifColorspace.Rgb, chroma, options);
            var plane = heifImage.GetPlane(HeifChannel.Interleaved);
            var width = plane.Width;
            var height = plane.Height;
            if (width <= 0 || height <= 0 || plane.Scan0 == IntPtr.Zero)
            {
                error = "LibHeif decoded an empty image plane.";
                return false;
            }

            var skInfo = new SKImageInfo(
                width,
                height,
                SKColorType.Rgba8888,
                alpha ? SKAlphaType.Unpremul : SKAlphaType.Opaque);
            var skBitmap = new SKBitmap(skInfo);
            var dstBase = skBitmap.GetPixels();
            var dstStride = skBitmap.RowBytes;

            if (alpha)
            {
                var copyBytes = width * 4;
                var rowBuf = new byte[copyBytes];
                for (var y = 0; y < height; y++)
                {
                    Marshal.Copy(IntPtr.Add(plane.Scan0, y * plane.Stride), rowBuf, 0, copyBytes);
                    Marshal.Copy(rowBuf, 0, IntPtr.Add(dstBase, y * dstStride), copyBytes);
                }
            }
            else
            {
                var srcRowBytes = width * 3;
                var srcRow = new byte[srcRowBytes];
                var dstRow = new byte[width * 4];
                for (var y = 0; y < height; y++)
                {
                    Marshal.Copy(IntPtr.Add(plane.Scan0, y * plane.Stride), srcRow, 0, srcRowBytes);
                    for (int x = 0, si = 0, di = 0; x < width; x++, si += 3, di += 4)
                    {
                        dstRow[di] = srcRow[si];
                        dstRow[di + 1] = srcRow[si + 1];
                        dstRow[di + 2] = srcRow[si + 2];
                        dstRow[di + 3] = 255;
                    }
                    Marshal.Copy(dstRow, 0, IntPtr.Add(dstBase, y * dstStride), dstRow.Length);
                }
            }

            hasAlpha = alpha && HasMeaningfulAlpha(skBitmap);
            bitmap = skBitmap;
            return true;
        }
        catch (DllNotFoundException ex)
        {
            bitmap?.Dispose();
            bitmap = null;
            error = $"Native libheif library not available: {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            bitmap?.Dispose();
            bitmap = null;
            error = $"Failed to decode HEIF/HEIC/AVIF via libheif: {ex.Message}";
            return false;
        }
    }

    private static bool TryDecodeViaMacOsSips(byte[] rawBytes, out SKBitmap? bitmap, out bool hasAlpha)
    {
        bitmap = null;
        hasAlpha = false;
        if (!OperatingSystem.IsMacOS()) return false;

        string? tempDir = null;
        try
        {
            tempDir = Path.Combine(Path.GetTempPath(), $"athena-img-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var inPath = Path.Combine(tempDir, "input.heic");
            var outPath = Path.Combine(tempDir, "output.png");
            File.WriteAllBytes(inPath, rawBytes);

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "/usr/bin/sips",
                ArgumentList = { "-s", "format", "png", inPath, "--out", outPath },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (process == null) return false;
            if (!process.WaitForExit(15_000) || process.ExitCode != 0 || !File.Exists(outPath))
                return false;

            var pngBytes = File.ReadAllBytes(outPath);
            return TryDecodeViaSkia(pngBytes, out bitmap, out hasAlpha, out _);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (tempDir != null)
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    /// <summary>
    /// 当内置 <c>libheif</c> 缺少特定子编解码器（如 Linux 下 AV1/AVIF）时，静默尝试本机可选 CLI 工具兜底。
    /// </summary>
    private static bool TryDecodeViaOptionalCliFallback(byte[] rawBytes, out SKBitmap? bitmap, out bool hasAlpha)
    {
        bitmap = null;
        hasAlpha = false;
        string? tempDir = null;
        try
        {
            tempDir = Path.Combine(Path.GetTempPath(), $"athena-img-cli-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var inPath = Path.Combine(tempDir, "input.img");
            var outPath = Path.Combine(tempDir, "output.png");
            File.WriteAllBytes(inPath, rawBytes);

            var candidates = new (string Executable, string[] Args)[]
            {
                ("heif-convert", [inPath, outPath]),
                ("ffmpeg", ["-v", "error", "-y", "-i", inPath, "-frames:v", "1", outPath])
            };

            foreach (var (exe, args) in candidates)
            {
                try
                {
                    if (File.Exists(outPath)) File.Delete(outPath);
                    var psi = new ProcessStartInfo
                    {
                        FileName = exe,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    foreach (var arg in args) psi.ArgumentList.Add(arg);

                    using var process = Process.Start(psi);
                    if (process == null) continue;
                    if (!process.WaitForExit(15_000) || process.ExitCode != 0 || !File.Exists(outPath))
                        continue;

                    var pngBytes = File.ReadAllBytes(outPath);
                    if (TryDecodeViaSkia(pngBytes, out bitmap, out hasAlpha, out _))
                        return true;
                }
                catch
                {
                    // 该可选命令未安装或不可用时继续尝试下一个。
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (tempDir != null)
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    private static SKBitmap ApplyExifOrientation(SKBitmap source, SKEncodedOrigin origin)
    {
        var swapAxes = origin is SKEncodedOrigin.LeftTop
            or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom
            or SKEncodedOrigin.LeftBottom;

        var targetW = swapAxes ? source.Height : source.Width;
        var targetH = swapAxes ? source.Width : source.Height;
        var result = new SKBitmap(new SKImageInfo(targetW, targetH, source.ColorType, source.AlphaType));

        using var canvas = new SKCanvas(result);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Scale(-1, 1);
                canvas.Translate(-source.Width, 0);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(source.Width, source.Height);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Scale(1, -1);
                canvas.Translate(0, -source.Height);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Translate(source.Height, 0);
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                canvas.Translate(0, -source.Height);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(source.Height, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(0, source.Width);
                canvas.RotateDegrees(270);
                canvas.Scale(1, -1);
                canvas.Translate(0, -source.Height);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, source.Width);
                canvas.RotateDegrees(270);
                break;
            default:
                result.Dispose();
                return source;
        }

        canvas.DrawBitmap(source, 0, 0);
        canvas.Flush();
        return result;
    }

    private static bool HasMeaningfulAlpha(SKBitmap bitmap)
    {
        // 快速采样判断是否存在非不透明像素，避免不透明 RGBA 图全部被迫走大体积 PNG。
        var w = bitmap.Width;
        var h = bitmap.Height;
        var stepX = Math.Max(1, w / 32);
        var stepY = Math.Max(1, h / 32);
        for (var y = 0; y < h; y += stepY)
        {
            for (var x = 0; x < w; x += stepX)
            {
                if (bitmap.GetPixel(x, y).Alpha < 250)
                    return true;
            }
        }
        return false;
    }

    private static bool IsHeifBrand(string brand) =>
        brand is "heic" or "heix" or "hevc" or "hevx" or "heim" or "heis" or "hevm" or "hevs" or "mif1" or "msf1";

    private static bool IsAvifBrand(string brand) =>
        brand is "avif" or "avis";

    private static string NormalizeExtension(string? pathOrExtension)
    {
        if (string.IsNullOrWhiteSpace(pathOrExtension))
            return string.Empty;
        var trimmed = pathOrExtension.Trim();
        var ext = trimmed.StartsWith('.') && !trimmed.Contains(Path.DirectorySeparatorChar) && !trimmed.Contains('/')
            ? trimmed
            : Path.GetExtension(trimmed);
        return ext.ToLowerInvariant();
    }
}
