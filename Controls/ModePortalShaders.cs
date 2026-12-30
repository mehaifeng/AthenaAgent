using System;
using Serilog;
using SkiaSharp;

namespace Athena.UI.Controls;

/// <summary>
/// 模式选择门廊统一 SkiaSharp SkSL 运行期着色器：
/// - 默认双模式（uShowPolis = 0）：Peripatos × Ergasterion 左右 50/50 羽化中缝拼接（与原双模式 Framing 完全一致，不采样第三栏）；
/// - 启用游戏模式时（uShowPolis = 1）：Peripatos × Ergasterion × Polis 三栏动态手风琴边界；
/// - 进退完全镜像对称的主题色薄雾过渡（零放大、零跳切）；
/// - 无 GPU/特殊 Skia 环境中编译失败时调用方优雅回退纯色绘制。
/// </summary>
internal static class ModePortalShaders
{
    private static readonly object Gate = new();
    private static bool _initialized;
    private static SKRuntimeEffect? _portalEffect;
    private static SKRuntimeEffect? _mistEffect;
    private static SKRuntimeEffect? _darkPortalEffect;
    private static SKRuntimeEffect? _lightPortalEffect;

    // 零纹理轻量薄雾着色器：入场前期（uEnterReveal <= 0.001）与退场末期无需绑定任何配图采样器，
    // 在软件 Skia / 低端 GPU 上将单帧耗时从秒级降至毫秒级。
    private const string MistOnlySksl = """
        uniform float2 uRes;
        uniform float uThemeMix;
        uniform float3 uThemeCanvas;
        uniform float3 uThemeSurface;
        uniform float3 uThemeAccent;
        uniform float2 uOrigin;
        uniform float uEnterFog;

        half4 main(float2 fragCoord) {
            float viewAspect = uRes.x / max(1.0, uRes.y);
            float2 vUv = fragCoord / max(float2(1.0), uRes);
            float clickDist = length((vUv - uOrigin) * float2(viewAspect, 1.0));
            float sidebarBand = 1.0 - smoothstep(0.14, 0.27, vUv.x);
            float3 baseThemeRgb = mix(uThemeCanvas, uThemeSurface, sidebarBand * 0.82);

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
        """;

    private static string BuildSingleThemePortalSksl(bool isLight)
    {
        var themeLiteral = isLight ? "1.0" : "0.0";
        var grader = isLight
            ? """
              float4 gradePortrait(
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
                  float dimSatL = mix(0.18, 0.40, isHovered) * mix(1.0, 0.60, isOtherHovered);
                  float dimBriL = mix(0.60, 0.74, isHovered) * mix(1.0, 0.80, isOtherHovered);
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
              """
            : """
              float4 gradePortrait(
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
                  float dimSatD = mix(0.22, 0.44, isHovered) * mix(1.0, 0.60, isOtherHovered);
                  float dimBriD = mix(0.28, 0.40, isHovered) * mix(1.0, 0.52, isOtherHovered);
                  float3 mutedD = mix(gD, colD, dimSatD) * dimBriD;
                  float3 vividD = clamp(mix(gD, colD, 1.16) * 1.10, 0.0, 1.0);

                  float threshD = mix(1.02, -0.20, radialWave);
                  float stratD = smoothstep(threshD - 0.24, threshD + 0.24, prioD);
                  float softBloomD = sin(radialWave * 3.14159) * 0.12 * isChosen;
                  float litMaskD = max(spotMask, stratD * isChosen);
                  float3 awakenedD = clamp(mix(vividD, uThemeAccent, softBloomD * 0.48) + vividD * (softBloomD * 0.20), 0.0, 1.0);
                  float3 outD = mix(mutedD, awakenedD, litMaskD);
                  outD = mix(outD, mutedD * 0.72, isUnchosen * uUnchosenWash * 0.55);
                  return float4(outD, prioD);
              }
              """;

        return $$"""
        uniform shader uLeft;
        uniform shader uMid;
        uniform shader uRight;
        uniform float2 uRes;
        uniform float2 uLeftRes;
        uniform float2 uMidRes;
        uniform float2 uRightRes;
        uniform float3 uThemeCanvas;
        uniform float3 uThemeSurface;
        uniform float3 uThemeAccent;
        uniform float uShowPolis;
        uniform float uSeam1;
        uniform float uSeam2;
        uniform float uHoverIdx;
        uniform float2 uSpot0;
        uniform float uRadius0;
        uniform float uLit0;
        uniform float2 uSpot1;
        uniform float uRadius1;
        uniform float uLit1;
        uniform float2 uSpot2;
        uniform float uRadius2;
        uniform float uLit2;
        uniform float2 uParallax0;
        uniform float2 uParallax1;
        uniform float2 uParallax2;
        uniform float uScale0;
        uniform float uScale1;
        uniform float uScale2;
        uniform float uChosenIdx;
        uniform float2 uOrigin;
        uniform float uAwaken;
        uniform float uUnchosenWash;
        uniform float uThemeWash;
        uniform float uVeilLift;
        uniform float uEnterFog;
        uniform float uEnterReveal;

        float2 mapPanelUv(float2 fragCoord, float panelCenterX, float refWidth, float focusX, float focusY, float scale, float2 parallax, float2 imgRes) {
            float halfStartX = panelCenterX - refWidth * 0.5;
            float2 local = float2((fragCoord.x - halfStartX) / max(1.0, refWidth), fragCoord.y / max(1.0, uRes.y));
            float2 centered = (local - 0.5) / max(0.5, scale) + 0.5;
            centered -= parallax / float2(max(1.0, refWidth), max(1.0, uRes.y));

            float boxAspect = refWidth / max(1.0, uRes.y);
            float imgAspect = imgRes.x / max(1.0, imgRes.y);
            float2 uv = centered;
            if (boxAspect > imgAspect) {
                float ratio = imgAspect / boxAspect;
                uv.y = (uv.y - focusY) * ratio + focusY;
            } else {
                float ratio = boxAspect / imgAspect;
                uv.x = (uv.x - focusX) * ratio + focusX;
            }
            return clamp(uv, float2(0.0), float2(1.0)) * imgRes;
        }

        {{grader}}

        half4 main(float2 fragCoord) {
            float themeMix = {{themeLiteral}};
            float viewAspect = uRes.x / max(1.0, uRes.y);
            float2 vUv = fragCoord / max(float2(1.0), uRes);
            float clickDist = length((vUv - uOrigin) * float2(viewAspect, 1.0));
            float isSelecting = uChosenIdx >= -0.5 ? 1.0 : 0.0;

            float sidebarBand = 1.0 - smoothstep(0.14, 0.27, vUv.x);
            float3 baseThemeRgb = mix(uThemeCanvas, uThemeSurface, sidebarBand * 0.82);

            float showPolis = uShowPolis > 0.5 ? 1.0 : 0.0;
            float seam1X = uRes.x * uSeam1;
            float seam2X = uRes.x * uSeam2;
            float seamBand = showPolis > 0.5
                ? max(44.0, uRes.x * 0.048)
                : max(72.0, uRes.x * 0.075);

            float t1 = smoothstep(seam1X - seamBand, seam1X + seamBand, fragCoord.x);
            float t2 = showPolis > 0.5
                ? smoothstep(seam2X - seamBand, seam2X + seamBand, fragCoord.x)
                : 0.0;
            float w0 = 1.0 - t1;
            float w1 = t1 * (1.0 - t2);
            float w2 = t2;

            float hasHover = uHoverIdx >= -0.5 ? 1.0 : 0.0;
            float hov0 = abs(uHoverIdx - 0.0) < 0.25 ? 1.0 : 0.0;
            float hov1 = abs(uHoverIdx - 1.0) < 0.25 ? 1.0 : 0.0;
            float hov2 = abs(uHoverIdx - 2.0) < 0.25 ? 1.0 : 0.0;

            float ch0 = abs(uChosenIdx - 0.0) < 0.25 ? 1.0 : 0.0;
            float ch1 = abs(uChosenIdx - 1.0) < 0.25 ? 1.0 : 0.0;
            float ch2 = abs(uChosenIdx - 2.0) < 0.25 ? 1.0 : 0.0;

            float radialWave = smoothstep(0.0, 1.0, clamp(uAwaken * 1.42 - clickDist * 0.36, 0.0, 1.0));
            float refWidth = showPolis > 0.5
                ? max(uRes.x * 0.45, uRes.y * 0.58)
                : uRes.x * 0.57;

            float4 res0 = float4(0.0);
            if (w0 > 0.001) {
                float center0 = showPolis > 0.5 ? seam1X * 0.5 : refWidth * 0.5;
                float focusX0 = showPolis > 0.5 ? 0.48 : 0.44;
                float2 uv0 = mapPanelUv(fragCoord, center0, refWidth, focusX0, 0.36, uScale0, uParallax0, uLeftRes);
                float d0 = length(fragCoord - uSpot0 * uRes);
                float spot0 = (1.0 - smoothstep(uRadius0 * 0.28, max(1.0, uRadius0), d0)) * uLit0;
                float un0 = isSelecting * (1.0 - ch0);
                res0 = gradePortrait(uLeft.eval(uv0).rgb, hov0, hasHover * (1.0 - hov0), spot0, ch0, un0, radialWave);
            }

            float4 res1 = float4(0.0);
            if (w1 > 0.001) {
                float center1 = showPolis > 0.5 ? (seam1X + seam2X) * 0.5 : (uRes.x - refWidth * 0.5);
                float focusX1 = showPolis > 0.5 ? 0.54 : 0.56;
                float2 uv1 = mapPanelUv(fragCoord, center1, refWidth, focusX1, 0.36, uScale1, uParallax1, uMidRes);
                float d1 = length(fragCoord - uSpot1 * uRes);
                float spot1 = (1.0 - smoothstep(uRadius1 * 0.28, max(1.0, uRadius1), d1)) * uLit1;
                float un1 = isSelecting * (1.0 - ch1);
                res1 = gradePortrait(uMid.eval(uv1).rgb, hov1, hasHover * (1.0 - hov1), spot1, ch1, un1, radialWave);
            }

            float4 res2 = float4(0.0);
            if (w2 > 0.001) {
                float center2 = (seam2X + uRes.x) * 0.5;
                float2 uv2 = mapPanelUv(fragCoord, center2, refWidth, 0.52, 0.38, uScale2, uParallax2, uRightRes);
                float d2 = length(fragCoord - uSpot2 * uRes);
                float spot2 = (1.0 - smoothstep(uRadius2 * 0.28, max(1.0, uRadius2), d2)) * uLit2;
                float un2 = isSelecting * (1.0 - ch2);
                res2 = gradePortrait(uRight.eval(uv2).rgb, hov2, hasHover * (1.0 - hov2), spot2, ch2, un2, radialWave);
            }

            float wSum = max(0.0001, w0 + w1 + w2);
            float3 color = (res0.rgb * w0 + res1.rgb * w1 + res2.rgb * w2) / wSum;
            float filigree = clamp(((res0.a * w0 + res1.a * w1 + res2.a * w2) / wSum) / 1.15, 0.0, 1.0);

            float3 defaultMist = mix(float3(0.039, 0.043, 0.055), float3(0.86, 0.84, 0.80), themeMix);
            float3 mistTint = mix(defaultMist, uThemeCanvas, 0.58);
            float chromeFade = (1.0 - clamp(uUnchosenWash * 1.15, 0.0, 1.0)) * smoothstep(0.32, 1.0, uEnterReveal);
            float seamDist1 = abs(fragCoord.x - seam1X);
            float seamDist2 = abs(fragCoord.x - seam2X);
            float nearestSeam = showPolis > 0.5 ? min(seamDist1, seamDist2) : seamDist1;
            float mist = exp(-pow(nearestSeam / (seamBand * 0.62), 2.0));
            color = mix(color, mistTint, mist * 0.34 * chromeFade);

            float vFade = smoothstep(0.12, 0.28, vUv.y) * (1.0 - smoothstep(0.72, 0.88, vUv.y));
            float hairline = smoothstep(1.4, 0.0, nearestSeam) * vFade * 0.24 * chromeFade;
            float3 defaultLine = mix(float3(0.84, 0.74, 0.54), float3(0.14, 0.17, 0.23), themeMix);
            float3 lineCol = mix(defaultLine, uThemeAccent, 0.35);
            color = mix(color, lineCol, hairline);

            float vigKeep = (1.0 - clamp(uAwaken * 0.92, 0.0, 1.0)) * smoothstep(0.24, 1.0, uEnterReveal);
            float topVig = (1.0 - smoothstep(0.0, 0.24, vUv.y)) * 0.52 * vigKeep;
            float botVig = smoothstep(0.52, 1.0, vUv.y) * 0.90 * vigKeep;
            float3 defaultVig = mix(float3(0.024, 0.027, 0.036), float3(0.95, 0.935, 0.905), themeMix);
            float3 vigCol = mix(defaultVig, uThemeCanvas, 0.60);
            color = mix(color, vigCol, clamp(topVig + botVig, 0.0, 0.92));

            float finalAlpha = 1.0;
            if (isSelecting > 0.5) {
                float accentWave = sin(clamp(uAwaken * 0.22 + uThemeWash * 0.78, 0.0, 1.0) * 3.14159);
                float accentHalo = exp(-pow(clickDist * 1.10, 2.0)) * accentWave;
                float accentAmt = mix(0.13, 0.08, themeMix) * (1.0 - uVeilLift * 0.82);
                float3 themeAtmosphere = mix(baseThemeRgb, uThemeAccent, clamp(accentHalo * accentAmt, 0.0, 0.16));

                float chosenMask = (ch0 * w0 + ch1 * w1 + ch2 * w2) / wSum;

                float unchosenProgress = clamp(uUnchosenWash * 1.32 - clickDist * 0.22, 0.0, 1.0);
                float unchosenMix = smoothstep(0.0, 1.0, unchosenProgress);
                float3 unchosenWashed = mix(color, themeAtmosphere, unchosenMix);

                float outerBias = clamp(clickDist * 0.20, 0.0, 0.22) * smoothstep(0.0, 0.26, uThemeWash);
                float washSweep = mix(-0.10, 1.38, uThemeWash) + outerBias;
                float filigreeRemain = smoothstep(washSweep - 0.44, washSweep + 0.06, filigree * 0.84 + 0.08);
                float washTail = 1.0 - smoothstep(0.86, 1.0, uThemeWash);
                float portraitKeep = filigreeRemain * washTail;

                float watermarkTintAmt = smoothstep(0.24, 0.86, uThemeWash) * 0.46;
                float3 accentWatermark = mix(themeAtmosphere, uThemeAccent, mix(0.54, 0.36, themeMix));
                float3 harmonizedPortrait = mix(color, accentWatermark, watermarkTintAmt);
                float3 chosenWashed = mix(themeAtmosphere, harmonizedPortrait, portraitKeep);

                color = mix(unchosenWashed, chosenWashed, chosenMask);

                float liftProgress = clamp(uVeilLift * 1.34 - clickDist * 0.26, 0.0, 1.0);
                float liftTail = 1.0 - smoothstep(0.88, 1.0, uVeilLift);
                finalAlpha = clamp((1.0 - smoothstep(0.0, 1.0, liftProgress)) * liftTail, 0.0, 1.0);
            } else if (uEnterFog < 0.999 || uEnterReveal < 0.999) {
                float revWash = 1.0 - uEnterReveal;
                float accentWave = sin(clamp(uEnterFog * 0.35 + uEnterReveal * 0.65, 0.0, 1.0) * 3.14159);
                float accentHalo = exp(-pow(clickDist * 1.10, 2.0)) * accentWave;
                float accentAmt = mix(0.13, 0.08, themeMix) * smoothstep(0.0, 0.35, uEnterFog);
                float3 enterAtmosphere = mix(baseThemeRgb, uThemeAccent, clamp(accentHalo * accentAmt, 0.0, 0.16));

                float outerBias = clamp(clickDist * 0.16, 0.0, 0.22) * smoothstep(0.0, 0.26, revWash);
                float washSweep = mix(-0.10, 1.38, revWash) + outerBias;
                float filigreeKeep = smoothstep(washSweep - 0.44, washSweep + 0.06, filigree * 0.84 + 0.08);
                float revealGate = smoothstep(0.0, 0.14, uEnterReveal);
                float portraitShow = clamp(filigreeKeep * revealGate, 0.0, 1.0);

                float watermarkTintAmt = smoothstep(0.24, 0.86, revWash) * 0.46;
                float3 accentWatermark = mix(enterAtmosphere, uThemeAccent, mix(0.54, 0.36, themeMix));
                float3 harmonizedPortrait = mix(color, accentWatermark, watermarkTintAmt);
                color = mix(enterAtmosphere, harmonizedPortrait, portraitShow);

                float fogProgress = clamp(uEnterFog * 1.56 - clickDist * 0.26, 0.0, 1.0);
                float fogStart = smoothstep(0.0, 0.14, uEnterFog);
                float fogComplete = smoothstep(0.86, 1.0, uEnterFog);
                finalAlpha = clamp(max(smoothstep(0.0, 1.0, fogProgress) * fogStart, fogComplete), 0.0, 1.0);
            }

            return half4(half3(color * finalAlpha), half(finalAlpha));
        }
        """;
    }

    private const string UnifiedPortalSksl = """
        uniform shader uLeftDark;
        uniform shader uLeftLight;
        uniform shader uMidDark;
        uniform shader uMidLight;
        uniform shader uRightDark;
        uniform shader uRightLight;
        uniform float2 uRes;
        uniform float2 uLeftRes;
        uniform float2 uMidRes;
        uniform float2 uRightRes;
        uniform float uThemeMix;       // 0 = Dark, 1 = Light
        uniform float3 uThemeCanvas;   // Main window canvas sRGB (0..1)
        uniform float3 uThemeSurface;  // Main window sidebar surface sRGB (0..1)
        uniform float3 uThemeAccent;   // Main window emphasis accent sRGB (0..1)
        uniform float uShowPolis;      // 0 = 2-mode (Peripatos / Ergasterion), 1 = 3-mode (+ Polis)
        uniform float uSeam1;          // normalized x of seam between Left (0) and Mid (1)
        uniform float uSeam2;          // normalized x of seam between Mid (1) and Right (2)
        uniform float uHoverIdx;       // -1 = None, 0 = Peripatos, 1 = Ergasterion, 2 = Polis
        uniform float2 uSpot0;
        uniform float uRadius0;
        uniform float uLit0;
        uniform float2 uSpot1;
        uniform float uRadius1;
        uniform float uLit1;
        uniform float2 uSpot2;
        uniform float uRadius2;
        uniform float uLit2;
        uniform float2 uParallax0;
        uniform float2 uParallax1;
        uniform float2 uParallax2;
        uniform float uScale0;
        uniform float uScale1;
        uniform float uScale2;
        uniform float uChosenIdx;      // -1 = idle/hover/enter/dismiss, 0/1/2 = selected mode
        uniform float2 uOrigin;        // normalized 0..1 click/entry origin
        uniform float uAwaken;
        uniform float uUnchosenWash;
        uniform float uThemeWash;
        uniform float uVeilLift;
        uniform float uEnterFog;
        uniform float uEnterReveal;

        float2 mapPanelUv(float2 fragCoord, float panelCenterX, float refWidth, float focusX, float focusY, float scale, float2 parallax, float2 imgRes) {
            float halfStartX = panelCenterX - refWidth * 0.5;
            float2 local = float2((fragCoord.x - halfStartX) / max(1.0, refWidth), fragCoord.y / max(1.0, uRes.y));
            float2 centered = (local - 0.5) / max(0.5, scale) + 0.5;
            centered -= parallax / float2(max(1.0, refWidth), max(1.0, uRes.y));

            float boxAspect = refWidth / max(1.0, uRes.y);
            float imgAspect = imgRes.x / max(1.0, imgRes.y);
            float2 uv = centered;
            if (boxAspect > imgAspect) {
                float ratio = imgAspect / boxAspect;
                uv.y = (uv.y - focusY) * ratio + focusY;
            } else {
                float ratio = boxAspect / imgAspect;
                uv.x = (uv.x - focusX) * ratio + focusX;
            }
            return clamp(uv, float2(0.0), float2(1.0)) * imgRes;
        }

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
            float dimSatD = mix(0.22, 0.44, isHovered) * mix(1.0, 0.60, isOtherHovered);
            float dimBriD = mix(0.28, 0.40, isHovered) * mix(1.0, 0.52, isOtherHovered);
            float3 mutedD = mix(gD, colD, dimSatD) * dimBriD;
            float3 vividD = clamp(mix(gD, colD, 1.16) * 1.10, 0.0, 1.0);

            float threshD = mix(1.02, -0.20, radialWave);
            float stratD = smoothstep(threshD - 0.24, threshD + 0.24, prioD);
            float softBloomD = sin(radialWave * 3.14159) * 0.12 * isChosen;
            float litMaskD = max(spotMask, stratD * isChosen);
            float3 awakenedD = clamp(mix(vividD, uThemeAccent, softBloomD * 0.48) + vividD * (softBloomD * 0.20), 0.0, 1.0);
            float3 outD = mix(mutedD, awakenedD, litMaskD);
            outD = mix(outD, mutedD * 0.72, isUnchosen * uUnchosenWash * 0.55);
            return float4(outD, prioD);
        }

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
            float dimSatL = mix(0.18, 0.40, isHovered) * mix(1.0, 0.60, isOtherHovered);
            float dimBriL = mix(0.60, 0.74, isHovered) * mix(1.0, 0.80, isOtherHovered);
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
            float isSelecting = uChosenIdx >= -0.5 ? 1.0 : 0.0;

            float sidebarBand = 1.0 - smoothstep(0.14, 0.27, vUv.x);
            float3 baseThemeRgb = mix(uThemeCanvas, uThemeSurface, sidebarBand * 0.82);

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

            float showPolis = uShowPolis > 0.5 ? 1.0 : 0.0;
            float seam1X = uRes.x * uSeam1;
            float seam2X = uRes.x * uSeam2;
            float seamBand = showPolis > 0.5
                ? max(44.0, uRes.x * 0.048)
                : max(72.0, uRes.x * 0.075);

            float t1 = smoothstep(seam1X - seamBand, seam1X + seamBand, fragCoord.x);
            float t2 = showPolis > 0.5
                ? smoothstep(seam2X - seamBand, seam2X + seamBand, fragCoord.x)
                : 0.0;
            float w0 = 1.0 - t1;
            float w1 = t1 * (1.0 - t2);
            float w2 = t2;

            float hasHover = uHoverIdx >= -0.5 ? 1.0 : 0.0;
            float hov0 = abs(uHoverIdx - 0.0) < 0.25 ? 1.0 : 0.0;
            float hov1 = abs(uHoverIdx - 1.0) < 0.25 ? 1.0 : 0.0;
            float hov2 = abs(uHoverIdx - 2.0) < 0.25 ? 1.0 : 0.0;

            float ch0 = abs(uChosenIdx - 0.0) < 0.25 ? 1.0 : 0.0;
            float ch1 = abs(uChosenIdx - 1.0) < 0.25 ? 1.0 : 0.0;
            float ch2 = abs(uChosenIdx - 2.0) < 0.25 ? 1.0 : 0.0;

            float radialWave = smoothstep(0.0, 1.0, clamp(uAwaken * 1.42 - clickDist * 0.36, 0.0, 1.0));
            float refWidth = showPolis > 0.5
                ? max(uRes.x * 0.45, uRes.y * 0.58)
                : uRes.x * 0.57;

            float4 res0 = float4(0.0);
            if (w0 > 0.001) {
                float center0 = showPolis > 0.5 ? seam1X * 0.5 : refWidth * 0.5;
                float focusX0 = showPolis > 0.5 ? 0.48 : 0.44;
                float2 uv0 = mapPanelUv(fragCoord, center0, refWidth, focusX0, 0.36, uScale0, uParallax0, uLeftRes);
                float d0 = length(fragCoord - uSpot0 * uRes);
                float spot0 = (1.0 - smoothstep(uRadius0 * 0.28, max(1.0, uRadius0), d0)) * uLit0;
                float un0 = isSelecting * (1.0 - ch0);
                if (uThemeMix <= 0.001) {
                    res0 = gradePortraitDark(uLeftDark.eval(uv0).rgb, hov0, hasHover * (1.0 - hov0), spot0, ch0, un0, radialWave);
                } else if (uThemeMix >= 0.999) {
                    res0 = gradePortraitLight(uLeftLight.eval(uv0).rgb, hov0, hasHover * (1.0 - hov0), spot0, ch0, un0, radialWave);
                } else {
                    res0 = mix(
                        gradePortraitDark(uLeftDark.eval(uv0).rgb, hov0, hasHover * (1.0 - hov0), spot0, ch0, un0, radialWave),
                        gradePortraitLight(uLeftLight.eval(uv0).rgb, hov0, hasHover * (1.0 - hov0), spot0, ch0, un0, radialWave),
                        uThemeMix);
                }
            }

            float4 res1 = float4(0.0);
            if (w1 > 0.001) {
                float center1 = showPolis > 0.5 ? (seam1X + seam2X) * 0.5 : (uRes.x - refWidth * 0.5);
                float focusX1 = showPolis > 0.5 ? 0.54 : 0.56;
                float2 uv1 = mapPanelUv(fragCoord, center1, refWidth, focusX1, 0.36, uScale1, uParallax1, uMidRes);
                float d1 = length(fragCoord - uSpot1 * uRes);
                float spot1 = (1.0 - smoothstep(uRadius1 * 0.28, max(1.0, uRadius1), d1)) * uLit1;
                float un1 = isSelecting * (1.0 - ch1);
                if (uThemeMix <= 0.001) {
                    res1 = gradePortraitDark(uMidDark.eval(uv1).rgb, hov1, hasHover * (1.0 - hov1), spot1, ch1, un1, radialWave);
                } else if (uThemeMix >= 0.999) {
                    res1 = gradePortraitLight(uMidLight.eval(uv1).rgb, hov1, hasHover * (1.0 - hov1), spot1, ch1, un1, radialWave);
                } else {
                    res1 = mix(
                        gradePortraitDark(uMidDark.eval(uv1).rgb, hov1, hasHover * (1.0 - hov1), spot1, ch1, un1, radialWave),
                        gradePortraitLight(uMidLight.eval(uv1).rgb, hov1, hasHover * (1.0 - hov1), spot1, ch1, un1, radialWave),
                        uThemeMix);
                }
            }

            float4 res2 = float4(0.0);
            if (w2 > 0.001) {
                float center2 = (seam2X + uRes.x) * 0.5;
                float2 uv2 = mapPanelUv(fragCoord, center2, refWidth, 0.52, 0.38, uScale2, uParallax2, uRightRes);
                float d2 = length(fragCoord - uSpot2 * uRes);
                float spot2 = (1.0 - smoothstep(uRadius2 * 0.28, max(1.0, uRadius2), d2)) * uLit2;
                float un2 = isSelecting * (1.0 - ch2);
                if (uThemeMix <= 0.001) {
                    res2 = gradePortraitDark(uRightDark.eval(uv2).rgb, hov2, hasHover * (1.0 - hov2), spot2, ch2, un2, radialWave);
                } else if (uThemeMix >= 0.999) {
                    res2 = gradePortraitLight(uRightLight.eval(uv2).rgb, hov2, hasHover * (1.0 - hov2), spot2, ch2, un2, radialWave);
                } else {
                    res2 = mix(
                        gradePortraitDark(uRightDark.eval(uv2).rgb, hov2, hasHover * (1.0 - hov2), spot2, ch2, un2, radialWave),
                        gradePortraitLight(uRightLight.eval(uv2).rgb, hov2, hasHover * (1.0 - hov2), spot2, ch2, un2, radialWave),
                        uThemeMix);
                }
            }

            float wSum = max(0.0001, w0 + w1 + w2);
            float3 color = (res0.rgb * w0 + res1.rgb * w1 + res2.rgb * w2) / wSum;
            float filigree = clamp(((res0.a * w0 + res1.a * w1 + res2.a * w2) / wSum) / 1.15, 0.0, 1.0);

            // Harmonize seam(s) with mist + delicate hairline
            float3 defaultMist = mix(float3(0.039, 0.043, 0.055), float3(0.86, 0.84, 0.80), uThemeMix);
            float3 mistTint = mix(defaultMist, uThemeCanvas, 0.58);
            float chromeFade = (1.0 - clamp(uUnchosenWash * 1.15, 0.0, 1.0)) * smoothstep(0.32, 1.0, uEnterReveal);
            float seamDist1 = abs(fragCoord.x - seam1X);
            float seamDist2 = abs(fragCoord.x - seam2X);
            float nearestSeam = showPolis > 0.5 ? min(seamDist1, seamDist2) : seamDist1;
            float mist = exp(-pow(nearestSeam / (seamBand * 0.62), 2.0));
            color = mix(color, mistTint, mist * 0.34 * chromeFade);

            float vFade = smoothstep(0.12, 0.28, vUv.y) * (1.0 - smoothstep(0.72, 0.88, vUv.y));
            float hairline = smoothstep(1.4, 0.0, nearestSeam) * vFade * 0.24 * chromeFade;
            float3 defaultLine = mix(float3(0.84, 0.74, 0.54), float3(0.14, 0.17, 0.23), uThemeMix);
            float3 lineCol = mix(defaultLine, uThemeAccent, 0.35);
            color = mix(color, lineCol, hairline);

            // Top & bottom contrast vignettes for crisp typography legibility
            float vigKeep = (1.0 - clamp(uAwaken * 0.92, 0.0, 1.0)) * smoothstep(0.24, 1.0, uEnterReveal);
            float topVig = (1.0 - smoothstep(0.0, 0.24, vUv.y)) * 0.52 * vigKeep;
            float botVig = smoothstep(0.52, 1.0, vUv.y) * 0.90 * vigKeep;
            float3 defaultVig = mix(float3(0.024, 0.027, 0.036), float3(0.95, 0.935, 0.905), uThemeMix);
            float3 vigCol = mix(defaultVig, uThemeCanvas, 0.60);
            color = mix(color, vigCol, clamp(topVig + botVig, 0.0, 0.92));

            float finalAlpha = 1.0;
            if (isSelecting > 0.5) {
                float accentWave = sin(clamp(uAwaken * 0.22 + uThemeWash * 0.78, 0.0, 1.0) * 3.14159);
                float accentHalo = exp(-pow(clickDist * 1.10, 2.0)) * accentWave;
                float accentAmt = mix(0.13, 0.08, uThemeMix) * (1.0 - uVeilLift * 0.82);
                float3 themeAtmosphere = mix(baseThemeRgb, uThemeAccent, clamp(accentHalo * accentAmt, 0.0, 0.16));

                float chosenMask = (ch0 * w0 + ch1 * w1 + ch2 * w2) / wSum;

                float unchosenProgress = clamp(uUnchosenWash * 1.32 - clickDist * 0.22, 0.0, 1.0);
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

    public static SKRuntimeEffect? MistEffect
    {
        get
        {
            EnsureInitialized();
            return _mistEffect;
        }
    }

    public static SKRuntimeEffect? DarkPortalEffect
    {
        get
        {
            EnsureInitialized();
            return _darkPortalEffect;
        }
    }

    public static SKRuntimeEffect? LightPortalEffect
    {
        get
        {
            EnsureInitialized();
            return _lightPortalEffect;
        }
    }

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
            _portalEffect = CompileEffect(UnifiedPortalSksl, nameof(PortalEffect));
            _mistEffect = CompileEffect(MistOnlySksl, nameof(MistEffect));
            _darkPortalEffect = CompileEffect(BuildSingleThemePortalSksl(isLight: false), nameof(DarkPortalEffect));
            _lightPortalEffect = CompileEffect(BuildSingleThemePortalSksl(isLight: true), nameof(LightPortalEffect));
        }
    }

    private static SKRuntimeEffect? CompileEffect(string sksl, string name)
    {
        try
        {
            var effect = SKRuntimeEffect.CreateShader(sksl, out var error);
            if (effect == null && !string.IsNullOrWhiteSpace(error))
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
