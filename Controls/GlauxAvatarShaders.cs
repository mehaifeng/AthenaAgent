using System;
using Serilog;
using SkiaSharp;

namespace Athena.UI.Controls;

/// <summary>
/// SkSL 着色器集合：对 Glaux 全不透明 RGB 通道打包精灵图（R=线条、G=剪影、B=虹膜、A=255）按主题色实时着色。
/// 着色器编译失败时返回 null，由 <see cref="GlauxAvatarControl"/> 退化到 CPU 着色路径。
/// </summary>
internal static class GlauxAvatarShaders
{
    private static readonly Lazy<SKRuntimeEffect?> TintEffectLazy = new(CompileTintEffect);

    internal static SKRuntimeEffect? TintEffect => TintEffectLazy.Value;

    /// <summary>
    /// 在单帧原生 texel 坐标系中由画布总变换驱动 Mipmap / 双三次滤波，
    /// 并将全不透明 RGB 通道合成为标准预乘输出：
    /// 底层剪影 (G * uFillColor) → 虹膜 (B * uEyeColor) → 线条 (R * uLineColor)。
    /// </summary>
    private const string TintSksl = """
uniform shader uSprite;
uniform float4 uFillColor;
uniform float4 uEyeColor;
uniform float4 uLineColor;
uniform float uDrawFill;
uniform float uDrawEye;
uniform float uDrawLine;

half4 main(float2 coord) {
    half4 sample = uSprite.eval(coord);
    half lineA = clamp(sample.r, 0.0, 1.0) * half(uDrawLine);
    half silA  = clamp(sample.g, 0.0, 1.0) * half(uDrawFill);
    half eyeA  = clamp(sample.b, 0.0, 1.0) * half(uDrawEye);

    half4 acc = half4(half3(uFillColor.rgb) * silA, silA);

    half4 eyePremul = half4(half3(uEyeColor.rgb) * eyeA, eyeA);
    acc = eyePremul + acc * (1.0 - eyeA);

    half4 linePremul = half4(half3(uLineColor.rgb) * lineA, lineA);
    acc = linePremul + acc * (1.0 - lineA);

    return acc;
}
""";

    private static SKRuntimeEffect? CompileTintEffect()
    {
        try
        {
            var effect = SKRuntimeEffect.CreateShader(TintSksl, out var error);
            if (effect == null)
            {
                Log.Warning("GlauxAvatarShaders failed to compile SkSL tint shader: {Error}", error);
            }
            return effect;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "GlauxAvatarShaders encountered an exception while compiling SkSL shader");
            return null;
        }
    }
}
