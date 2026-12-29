using System;
using Serilog;
using SkiaSharp;

namespace Athena.UI.Controls;

/// <summary>
/// SkSL 着色器集合：对 Glaux 通道打包精灵图（未预乘 RGBA：R=线条、B=虹膜、A=剪影）按主题色实时着色。
/// 着色器编译失败时返回 null，由 <see cref="GlauxAvatarControl"/> 优雅退化到 CPU 着色缓存。
/// </summary>
internal static class GlauxAvatarShaders
{
    private static readonly Lazy<SKRuntimeEffect?> TintEffectLazy = new(CompileTintEffect);

    internal static SKRuntimeEffect? TintEffect => TintEffectLazy.Value;

    /// <summary>
    /// 将未预乘通道打包精灵图实时合成为标准预乘输出：
    /// 底层剪影 (A * uFillColor) → 虹膜 (B * uEyeColor) → 线条 (R * uLineColor)。
    /// uDrawFill / uDrawEye / uDrawLine 允许单套着色器兼顾：
    /// 完整动作帧 (1,1,1)、悬停入口小图标 (0,1,1)、常驻身体 (1,0,1) 与常驻独立眼球 (0,1,0)。
    /// </summary>
    private const string TintSksl = """
uniform shader uSprite;
uniform float4 uFillColor;
uniform float4 uEyeColor;
uniform float4 uLineColor;
uniform float uDrawFill;
uniform float uDrawEye;
uniform float uDrawLine;
uniform float uFrameOffset;
uniform float uInvScale;

half4 main(float2 coord) {
    float2 tex = float2(uFrameOffset + coord.x * uInvScale, coord.y * uInvScale);
    half4 sample = uSprite.eval(tex);
    half lineA = clamp(sample.r, 0.0, 1.0) * half(uDrawLine);
    half eyeA  = clamp(sample.b, 0.0, 1.0) * half(uDrawEye);
    half silA  = clamp(sample.a, 0.0, 1.0) * half(uDrawFill);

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
