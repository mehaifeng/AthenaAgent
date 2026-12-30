using System;
using System.Runtime.InteropServices;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Athena.UI.Styles;

internal static class EmptyConversationLogo
{
    public const string ResourceKey = "App.EmptyConversationLogo";
    public const string TintAccentResourceKey = "App.EmptyConversationLogoTintAccent";

    private const int BitmapWidth = 512;
    internal const double TintStrength = 0.58;
    private static readonly Lazy<WriteableBitmap> Original = new(() =>
    {
        using var stream = AssetLoader.Open(new Uri("avares://Athena.Assets/Assets/EmptyConversationLogo.png"));
        return WriteableBitmap.DecodeToWidth(stream, BitmapWidth, BitmapInterpolationMode.HighQuality);
    });

    internal static (double Red, double Green, double Blue) ComputeTintShift(Color accent)
    {
        var brightness = Brightness(accent.R, accent.G, accent.B);
        return (
            (accent.R - brightness) * TintStrength,
            (accent.G - brightness) * TintStrength,
            (accent.B - brightness) * TintStrength);
    }

    public static Bitmap Create(Color? accent)
    {
        var source = Original.Value;
        if (accent is not { } color) return source;

        var bitmap = new WriteableBitmap(source.PixelSize, source.Dpi, PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        try
        {
            using var frame = bitmap.Lock();
            source.CopyPixels(frame);
            ApplyTint(frame, color);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static void ApplyTint(ILockedFramebuffer frame, Color accent)
    {
        // Use the accent's hue while keeping the original weighted RGB brightness.
        // The tint peaks in the midtones and tapers to zero at black and white.
        var (red, green, blue) = ComputeTintShift(accent);
        var row = new byte[frame.Size.Width * 4];
        for (var y = 0; y < frame.Size.Height; y++)
        {
            var address = IntPtr.Add(frame.Address, y * frame.RowBytes);
            Marshal.Copy(address, row, 0, row.Length);
            for (var i = 0; i < row.Length; i += 4)
            {
                if (row[i + 3] == 0) continue;
                var tone = Brightness(row[i], row[i + 1], row[i + 2]) / 255;
                var weight = 4 * tone * (1 - tone);
                row[i] = Shift(row[i], red * weight);
                row[i + 1] = Shift(row[i + 1], green * weight);
                row[i + 2] = Shift(row[i + 2], blue * weight);
            }
            Marshal.Copy(row, 0, address, row.Length);
        }
    }

    private static double Brightness(byte red, byte green, byte blue) => 0.2126 * red + 0.7152 * green + 0.0722 * blue;

    private static byte Shift(byte channel, double amount) =>
        (byte)Math.Clamp(Math.Round(channel + amount), 0, 255);
}
