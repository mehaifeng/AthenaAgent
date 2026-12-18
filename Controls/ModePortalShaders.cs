using System;
using Serilog;
using SkiaSharp;

namespace Athena.UI.Controls;

/// <summary>
/// 模式选择门廊统一 SkiaSharp SkSL 运行期着色器（零放大、零跳切、进退完全镜像对称）：
/// - 常驻入口入场态（约 1.56s，退出动效的精确时间镜像）：
///   先由点击处向外柔和浮起与底层主窗口完全同色的 Canvas/Surface/Accent 主题色薄雾，
///   随后雅典娜双像按「沾染主题强调色的雕版高光与彩线 → 排线 → 纸底暗部」由雾中浮现定格；
/// - 静息/悬停态：左右 50/50 羽化模糊中缝拼接 + 暗调静谧底色 + 光标圆形聚光唤醒写实雕版光影与点睛色；
/// - 选中退出态（约 1.82s 三段叠化）：零放大原地唤醒、按「纸底暗部 → 排线 → 雕版高光」融汇为主窗口主题色薄雾并缓韵揭幕；
/// - 返回取消态（约 0.68s）：同款主题色薄雾收回并轻散回当前会话界面。
/// 若在无 GPU/特殊 Skia 环境中编译失败，调用方自动回退原生绘制，不抛出异常。
/// </summary>
internal static class ModePortalShaders
{
    private static readonly object Gate = new();
    private static bool _initialized;
    private static SKRuntimeEffect? _portalEffect;

    private const string UnifiedPortalSksl = """
        uniform shader uLeftDark;
        uniform shader uLeftLight;
        uniform shader uRightDark;
        uniform shader uRightLight;
        uniform float2 uRes;
        uniform float2 uImgRes;
        uniform float uThemeMix;       // 0 = Dark, 1 = Light
        uniform float3 uThemeCanvas;   // Main window canvas sRGB (0..1)
        uniform float3 uThemeSurface;  // Main window sidebar surface sRGB (0..1)
        uniform float3 uThemeAccent;   // Main window emphasis accent sRGB (0..1)
        uniform float uSeamOffset;     // -0.020..+0.020 horizontal shift
        uniform float uHoverSide;      // -1 = Left, 0 = None, +1 = Right
        uniform float2 uLeftSpot;      // normalized 0..1 within canvas
        uniform float uLeftRadius;     // px
        uniform float uLeftLit;        // 0..1
        uniform float2 uRightSpot;     // normalized 0..1 within canvas
        uniform float uRightRadius;    // px
        uniform float uRightLit;       // 0..1
        uniform float2 uLeftParallax;  // px
        uniform float2 uRightParallax; // px
        uniform float uLeftScale;      // gently relaxes back to 1.0 on click (zero zoom-in)
        uniform float uRightScale;     // gently relaxes back to 1.0 on click (zero zoom-in)
        uniform float uChosenSide;     // 0 = idle/hover/enter/dismiss, -1 = Peripatos, +1 = Ergasterion
        uniform float2 uOrigin;        // normalized 0..1 click/entry origin
        uniform float uAwaken;         // 0..1 slow atmospheric illumination on chosen half
        uniform float uUnchosenWash;   // 0..1 gentle submersion of unchosen half into theme atmosphere
        uniform float uThemeWash;      // 0..1 organic filigree wash of chosen half into theme atmosphere
        uniform float uVeilLift;       // 0..1 serene radial lift of theme-colored atmospheric veil
        uniform float uEnterFog;       // 0..1 reverse theme-veil breath-in over live main window (1.0 when settled)
        uniform float uEnterReveal;    // 0..1 reverse filigree emergence out of theme mist (1.0 when settled)

        float2 mapHalfUv(float2 fragCoord, float halfStartX, float halfWidth, float focusX, float focusY, float scale, float2 parallax) {
            float2 local = float2((fragCoord.x - halfStartX) / max(1.0, halfWidth), fragCoord.y / max(1.0, uRes.y));
            float2 centered = (local - 0.5) / max(0.5, scale) + 0.5;
            centered -= parallax / float2(max(1.0, halfWidth), max(1.0, uRes.y));

            float boxAspect = halfWidth / max(1.0, uRes.y);
            float imgAspect = uImgRes.x / max(1.0, uImgRes.y);
            float2 uv = centered;
            if (boxAspect > imgAspect) {
                float ratio = imgAspect / boxAspect;
                uv.y = (uv.y - focusY) * ratio + focusY;
            } else {
                float ratio = boxAspect / imgAspect;
                uv.x = (uv.x - focusX) * ratio + focusX;
            }
            return clamp(uv, float2(0.0), float2(1.0)) * uImgRes;
        }

        // Computes graded RGB + engraving filigree priority for a portrait half (dark theme).
        float4 gradePortraitDark(
            half3 cD,
            float isHovered,
            float isOtherHovered,
            float spotMask,
            float isChosen,
            float isUnchosen,
            float radialWave)
        {
            float3 colD = float3(cD);
            float lumD = dot(colD, float3(0.299, 0.587, 0.114));
            float chromaD = clamp((max(colD.r, max(colD.g, colD.b)) - min(colD.r, min(colD.g, colD.b))) * 2.4, 0.0, 1.0);
            float prioD = clamp(lumD * 0.84 + chromaD * 0.72, 0.0, 1.20);

            float3 gD = float3(lumD);
            float dimSatD = mix(0.22, 0.42, isHovered) * mix(1.0, 0.62, isOtherHovered);
            float dimBriD = mix(0.28, 0.38, isHovered) * mix(1.0, 0.54, isOtherHovered);
            float3 mutedD = mix(gD, colD, dimSatD) * dimBriD;
            float3 vividD = clamp(mix(gD, colD, 1.16) * 1.10, 0.0, 1.0);

            // Serene radial awakening: smooth tonal rise softly kissed by the main window accent
            float threshD = mix(1.02, -0.20, radialWave);
            float stratD = smoothstep(threshD - 0.24, threshD + 0.24, prioD);
            float softBloomD = sin(radialWave * 3.14159) * 0.12 * isChosen;
            float litMaskD = max(spotMask, stratD * isChosen);
            float3 awakenedD = clamp(mix(vividD, uThemeAccent, softBloomD * 0.48) + vividD * (softBloomD * 0.20), 0.0, 1.0);
            float3 outD = mix(mutedD, awakenedD, litMaskD);
            outD = mix(outD, mutedD * 0.72, isUnchosen * uUnchosenWash * 0.55);
            return float4(outD, prioD);
        }

        // Computes graded RGB + engraving filigree priority for a portrait half (light theme).
        float4 gradePortraitLight(
            half3 cL,
            float isHovered,
            float isOtherHovered,
            float spotMask,
            float isChosen,
            float isUnchosen,
            float radialWave)
        {
            float3 colL = float3(cL);
            float lumL = dot(colL, float3(0.299, 0.587, 0.114));
            float chromaL = clamp((max(colL.r, max(colL.g, colL.b)) - min(colL.r, min(colL.g, colL.b))) * 2.4, 0.0, 1.0);
            float prioL = clamp((1.0 - lumL) * 0.78 + chromaL * 0.85, 0.0, 1.20);

            float3 gL = float3(lumL);
            float dimSatL = mix(0.18, 0.38, isHovered) * mix(1.0, 0.62, isOtherHovered);
            float dimBriL = mix(0.60, 0.72, isHovered) * mix(1.0, 0.82, isOtherHovered);
            float3 mutedL = mix(float3(0.26, 0.28, 0.32), mix(gL, colL, dimSatL) * dimBriL, 0.78);
            float3 vividL = clamp(mix(gL, colL, 1.15) * 1.02, 0.0, 1.0);

            float threshL = mix(1.02, -0.20, radialWave);
            float stratL = smoothstep(threshL - 0.24, threshL + 0.24, prioL);
            float softBloomL = sin(radialWave * 3.14159) * 0.10 * isChosen;
            float litMaskL = max(spotMask, stratL * isChosen);
            float3 awakenedL = clamp(mix(vividL, uThemeCanvas, softBloomL * 0.28), 0.0, 1.0);
            float3 outL = mix(mutedL, awakenedL, litMaskL);
            outL = mix(outL, mutedL, isUnchosen * uUnchosenWash * 0.40);
            return float4(outL, prioL);
        }

        half4 main(float2 fragCoord) {
            float viewAspect = uRes.x / max(1.0, uRes.y);
            float2 vUv = fragCoord / max(float2(1.0), uRes);
            float clickDist = length((vUv - uOrigin) * float2(viewAspect, 1.0));
            float isSelecting = abs(uChosenSide) > 0.5 ? 1.0 : 0.0;

            float sidebarBand = 1.0 - smoothstep(0.14, 0.27, vUv.x);
            float3 baseThemeRgb = mix(uThemeCanvas, uThemeSurface, sidebarBand * 0.82);

            // Fast path: pure theme-colored mist before portraits begin emerging (or after dismiss wash)
            if (isSelecting < 0.5 && uEnterReveal <= 0.001) {
                float accentWave = sin(clamp(uEnterFog * 0.35, 0.0, 1.0) * 3.14159);
                float accentHalo = exp(-pow(clickDist * 1.10, 2.0)) * accentWave;
                float accentAmt = mix(0.13, 0.08, uThemeMix) * smoothstep(0.0, 0.35, uEnterFog);
                float3 enterAtmosphere = mix(baseThemeRgb, uThemeAccent, clamp(accentHalo * accentAmt, 0.0, 0.16));

                float fogProgress = clamp(uEnterFog * 1.56 - clickDist * 0.26, 0.0, 1.0);
                float fogStart = smoothstep(0.0, 0.14, uEnterFog);
                float fogComplete = smoothstep(0.86, 1.0, uEnterFog);
                float finalAlpha = clamp(max(smoothstep(0.0, 1.0, fogProgress) * fogStart, fogComplete), 0.0, 1.0);
                return half4(half3(enterAtmosphere * finalAlpha), half(finalAlpha));
            }

            float seamX = uRes.x * (0.5 + uSeamOffset);
            float halfW = uRes.x * 0.57;
            float seamBand = max(72.0, uRes.x * 0.075);
            float blend = smoothstep(seamX - seamBand, seamX + seamBand, fragCoord.x);

            float leftHovered = uHoverSide < -0.5 ? 1.0 : 0.0;
            float rightHovered = uHoverSide > 0.5 ? 1.0 : 0.0;

            float leftChosen = uChosenSide < -0.5 ? 1.0 : 0.0;
            float rightChosen = uChosenSide > 0.5 ? 1.0 : 0.0;
            float leftUnchosen = rightChosen;
            float rightUnchosen = leftChosen;

            float radialWave = smoothstep(0.0, 1.0, clamp(uAwaken * 1.42 - clickDist * 0.36, 0.0, 1.0));

            float4 resL = float4(0.0);
            if (blend < 0.999) {
                float2 uvL = mapHalfUv(fragCoord, 0.0, halfW, 0.44, 0.36, uLeftScale, uLeftParallax);
                float dL = length(fragCoord - uLeftSpot * uRes);
                float spotL = (1.0 - smoothstep(uLeftRadius * 0.28, max(1.0, uLeftRadius), dL)) * uLeftLit;
                if (uThemeMix <= 0.001) {
                    resL = gradePortraitDark(uLeftDark.eval(uvL).rgb, leftHovered, rightHovered, spotL, leftChosen, leftUnchosen, radialWave);
                } else if (uThemeMix >= 0.999) {
                    resL = gradePortraitLight(uLeftLight.eval(uvL).rgb, leftHovered, rightHovered, spotL, leftChosen, leftUnchosen, radialWave);
                } else {
                    float4 dRes = gradePortraitDark(uLeftDark.eval(uvL).rgb, leftHovered, rightHovered, spotL, leftChosen, leftUnchosen, radialWave);
                    float4 lRes = gradePortraitLight(uLeftLight.eval(uvL).rgb, leftHovered, rightHovered, spotL, leftChosen, leftUnchosen, radialWave);
                    resL = mix(dRes, lRes, uThemeMix);
                }
            }

            float4 resR = float4(0.0);
            if (blend > 0.001) {
                float2 uvR = mapHalfUv(fragCoord, uRes.x - halfW, halfW, 0.56, 0.36, uRightScale, uRightParallax);
                float dR = length(fragCoord - uRightSpot * uRes);
                float spotR = (1.0 - smoothstep(uRightRadius * 0.28, max(1.0, uRightRadius), dR)) * uRightLit;
                if (uThemeMix <= 0.001) {
                    resR = gradePortraitDark(uRightDark.eval(uvR).rgb, rightHovered, leftHovered, spotR, rightChosen, rightUnchosen, radialWave);
                } else if (uThemeMix >= 0.999) {
                    resR = gradePortraitLight(uRightLight.eval(uvR).rgb, rightHovered, leftHovered, spotR, rightChosen, rightUnchosen, radialWave);
                } else {
                    float4 dRes = gradePortraitDark(uRightDark.eval(uvR).rgb, rightHovered, leftHovered, spotR, rightChosen, rightUnchosen, radialWave);
                    float4 lRes = gradePortraitLight(uRightLight.eval(uvR).rgb, rightHovered, leftHovered, spotR, rightChosen, rightUnchosen, radialWave);
                    resR = mix(dRes, lRes, uThemeMix);
                }
            }

            // Soft feathered blend across the blurred central seam band
            float3 color = mix(resL.rgb, resR.rgb, blend);
            float filigree = clamp(mix(resL.a, resR.a, blend) / 1.15, 0.0, 1.0);

            // Harmonize seam mist & subtle vignettes with the active main window theme color
            float3 defaultMist = mix(float3(0.039, 0.043, 0.055), float3(0.86, 0.84, 0.80), uThemeMix);
            float3 mistTint = mix(defaultMist, uThemeCanvas, 0.58);
            float chromeFade = (1.0 - clamp(uUnchosenWash * 1.15, 0.0, 1.0)) * smoothstep(0.32, 1.0, uEnterReveal);
            float seamDist = abs(fragCoord.x - seamX);
            float mist = exp(-pow(seamDist / (seamBand * 0.62), 2.0));
            color = mix(color, mistTint, mist * 0.34 * chromeFade);

            float vFade = smoothstep(0.12, 0.28, vUv.y) * (1.0 - smoothstep(0.72, 0.88, vUv.y));
            float hairline = smoothstep(1.4, 0.0, seamDist) * vFade * 0.22 * chromeFade;
            float3 defaultLine = mix(float3(0.84, 0.74, 0.54), float3(0.14, 0.17, 0.23), uThemeMix);
            float3 lineCol = mix(defaultLine, uThemeAccent, 0.35);
            color = mix(color, lineCol, hairline);

            // Deeper, high-contrast bottom vignette for crisp typography legibility
            float vigKeep = (1.0 - clamp(uAwaken * 0.92, 0.0, 1.0)) * smoothstep(0.24, 1.0, uEnterReveal);
            float topVig = (1.0 - smoothstep(0.0, 0.24, vUv.y)) * 0.52 * vigKeep;
            float botVig = smoothstep(0.54, 1.0, vUv.y) * 0.88 * vigKeep;
            float3 defaultVig = mix(float3(0.024, 0.027, 0.036), float3(0.95, 0.935, 0.905), uThemeMix);
            float3 vigCol = mix(defaultVig, uThemeCanvas, 0.60);
            color = mix(color, vigCol, clamp(topVig + botVig, 0.0, 0.91));

            float finalAlpha = 1.0;
            if (isSelecting > 0.5) {
                // Slow, natural theme-color-bridged exit transition (Portal -> MainWindow)
                float accentWave = sin(clamp(uAwaken * 0.22 + uThemeWash * 0.78, 0.0, 1.0) * 3.14159);
                float accentHalo = exp(-pow(clickDist * 1.10, 2.0)) * accentWave;
                float accentAmt = mix(0.13, 0.08, uThemeMix) * (1.0 - uVeilLift * 0.82);
                float3 themeAtmosphere = mix(baseThemeRgb, uThemeAccent, clamp(accentHalo * accentAmt, 0.0, 0.16));

                float chosenMask = leftChosen > 0.5 ? (1.0 - blend) : blend;

                float unchosenEdge = leftChosen > 0.5 ? (1.0 - vUv.x) : vUv.x;
                float unchosenProgress = clamp(uUnchosenWash * 1.32 - unchosenEdge * 0.28, 0.0, 1.0);
                float unchosenMix = smoothstep(0.0, 1.0, unchosenProgress);
                float3 unchosenWashed = mix(color, themeAtmosphere, unchosenMix);

                float outerBias = clamp(clickDist * 0.20, 0.0, 0.22) * smoothstep(0.0, 0.26, uThemeWash);
                float washSweep = mix(-0.10, 1.38, uThemeWash) + outerBias;
                float filigreeRemain = smoothstep(washSweep - 0.44, washSweep + 0.06, filigree * 0.84 + 0.08);
                float washTail = 1.0 - smoothstep(0.86, 1.0, uThemeWash);
                float portraitKeep = filigreeRemain * washTail;

                float watermarkTintAmt = smoothstep(0.24, 0.86, uThemeWash) * 0.46;
                float3 accentWatermark = mix(themeAtmosphere, uThemeAccent, mix(0.54, 0.36, uThemeMix));
                float3 harmonizedPortrait = mix(color, accentWatermark, watermarkTintAmt);
                float3 chosenWashed = mix(themeAtmosphere, harmonizedPortrait, portraitKeep);

                color = mix(unchosenWashed, chosenWashed, chosenMask);

                float liftProgress = clamp(uVeilLift * 1.34 - clickDist * 0.26, 0.0, 1.0);
                float liftTail = 1.0 - smoothstep(0.88, 1.0, uVeilLift);
                finalAlpha = clamp((1.0 - smoothstep(0.0, 1.0, liftProgress)) * liftTail, 0.0, 1.0);
            } else if (uEnterFog < 0.999 || uEnterReveal < 0.999) {
                // Exact time-mirror reverse of the exit transition (MainWindow -> Portal, and Dismiss back):
                // 1) MainWindow's exact theme-colored mist breathes in softly from the entry button outward (alpha 0 -> 1).
                // 2) Both Athena engravings emerge out of the mist filigree-first (accent-tinted highlights -> hatching -> substrate).
                float revWash = 1.0 - uEnterReveal;
                float accentWave = sin(clamp(uEnterFog * 0.35 + uEnterReveal * 0.65, 0.0, 1.0) * 3.14159);
                float accentHalo = exp(-pow(clickDist * 1.10, 2.0)) * accentWave;
                float accentAmt = mix(0.13, 0.08, uThemeMix) * smoothstep(0.0, 0.35, uEnterFog);
                float3 enterAtmosphere = mix(baseThemeRgb, uThemeAccent, clamp(accentHalo * accentAmt, 0.0, 0.16));

                float outerBias = clamp(clickDist * 0.16, 0.0, 0.22) * smoothstep(0.0, 0.26, revWash);
                float washSweep = mix(-0.10, 1.38, revWash) + outerBias;
                float filigreeKeep = smoothstep(washSweep - 0.44, washSweep + 0.06, filigree * 0.84 + 0.08);
                float revealGate = smoothstep(0.0, 0.14, uEnterReveal);
                float portraitShow = clamp(filigreeKeep * revealGate, 0.0, 1.0);

                float watermarkTintAmt = smoothstep(0.24, 0.86, revWash) * 0.46;
                float3 accentWatermark = mix(enterAtmosphere, uThemeAccent, mix(0.54, 0.36, uThemeMix));
                float3 harmonizedPortrait = mix(color, accentWatermark, watermarkTintAmt);
                color = mix(enterAtmosphere, harmonizedPortrait, portraitShow);

                float fogProgress = clamp(uEnterFog * 1.56 - clickDist * 0.26, 0.0, 1.0);
                float fogStart = smoothstep(0.0, 0.14, uEnterFog);
                float fogComplete = smoothstep(0.86, 1.0, uEnterFog);
                finalAlpha = clamp(max(smoothstep(0.0, 1.0, fogProgress) * fogStart, fogComplete), 0.0, 1.0);
            }

            // Premultiplied alpha output required by SkiaSharp
            return half4(half3(color * finalAlpha), half(finalAlpha));
        }
        """;

    public static SKRuntimeEffect? PortalEffect
    {
        get
        {
            EnsureInitialized();
            return _portalEffect;
        }
    }

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
            _portalEffect = Compile(UnifiedPortalSksl, nameof(PortalEffect));
        }
    }

    private static SKRuntimeEffect? Compile(string sksl, string name)
    {
        try
        {
            var effect = SKRuntimeEffect.CreateShader(sksl, out var error);
            if (effect == null)
            {
                Log.Warning("ModePortalShaders failed to compile {Shader}: {Error}", name, error);
            }
            return effect;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "ModePortalShaders exception compiling {Shader}", name);
            return null;
        }
    }
}
