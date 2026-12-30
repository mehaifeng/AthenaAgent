#!/usr/bin/env python3
"""
Build the theme-adaptive transparent entrance animation AND its exact pixel-matched resting static PNG
for Athena.UI's empty conversation logo.

Inputs:
  Assets/EmptyConversationLogo_Black.mp4  (grayscale animation over pure black)
  Assets/EmptyConversationLogo_White.mp4  (pixel-aligned animation over pure white)

Outputs:
  Assets/EmptyConversationLogo_Entrance.webp (RGBA Animated WebP, 416x416, 20fps, 5.0s, loop once)
  Assets/EmptyConversationLogo.png           (RGBA 512x512 lossless static logo, exact 1:1 end-frame match)

Exact Scale Lock:
  Both assets share center (627, 364) and exact scale 3.875 source px / logical pt:
    - Entrance WebP: 806x806 source crop -> displayed at 208x208 logical pt (806 / 208 = 3.875)
    - Static PNG:    682x682 source crop -> displayed at 176x176 logical pt (682 / 176 = 3.875)
  The final 6 frames (4.70s..5.00s, after video motion settles at ~7.08s) ease smoothly into the
  7-frame-averaged noise-free resting master so the atomic UI handoff at 5.00s has zero shift,
  zero ghosting, and zero opacity dip.
"""

from __future__ import annotations

import argparse
import subprocess
import sys
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_BLACK = ROOT / "Assets" / "EmptyConversationLogo_Black.mp4"
DEFAULT_WHITE = ROOT / "Assets" / "EmptyConversationLogo_White.mp4"
DEFAULT_OUTPUT_WEBP = ROOT / "Assets" / "EmptyConversationLogo_Entrance.webp"
DEFAULT_OUTPUT_PNG = ROOT / "Assets" / "EmptyConversationLogo.png"

# Exact locked geometry: 806 / 208 == 682 / 176 == 3.875 source px per logical pt.
SRC_W = 1280
SRC_H = 720
CROP_CX = 627
CROP_CY = 364
WEBP_CROP_SIZE = 806
WEBP_CROP_X0 = CROP_CX - WEBP_CROP_SIZE // 2  # 224 (covers widest owl x=[232,1018] with margin)
WEBP_CROP_Y0 = CROP_CY - WEBP_CROP_SIZE // 2  # -39 (pad 39px top, 47px bottom)
STATIC_CROP_SIZE = 682
STATIC_CROP_X0 = CROP_CX - STATIC_CROP_SIZE // 2  # 286
STATIC_CROP_Y0 = CROP_CY - STATIC_CROP_SIZE // 2  # 23 (fully inside 0..720)

# Timing: map source [0.00s, 7.45s] -> output [0.00s, 5.00s] at 20fps (100 frames, 50ms each).
# Motion settles by ~7.08s (t_out ~ 4.75s); frames 94..99 ease cleanly into the settled 7-frame average.
SRC_END_SEC = 7.45
SETTLED_AVG_START_FRAME = 174
SETTLED_AVG_END_FRAME = 180
EASE_TO_SETTLED_FRAMES = 6
OUT_DURATION_SEC = 5.0
OUT_FPS = 20
OUT_FRAMES = int(round(OUT_DURATION_SEC * OUT_FPS))  # 100
OUT_WEBP_SIZE = 416
OUT_PNG_SIZE = 512
WEBP_QUALITY = 82

# Text recovery calibration (measured from Black.mp4 / White.mp4 settled frames).
TEXT_START_SRC_SEC = 5.35
TEXT_B_FULL = 140.0
TEXT_W_DELTA_FULL = 208.0
TEXT_TARGET_LUMA = 126  # Balanced mid-gray readable on both Light and Dark & peaking midtone tint

# Bottom feather calibration (original 720p y-coordinates).
FEATHER_Y_START = 548.0  # Full opacity above this row
FEATHER_Y_END = 710.0    # Zero opacity at/below this row
FEATHER_FADE_OUT_START_SEC = 4.52
FEATHER_FADE_OUT_END_SEC = 4.96


def smoothstep(edge0: float, edge1: float, x: float) -> float:
    if edge1 <= edge0:
        return 1.0 if x >= edge1 else 0.0
    t = max(0.0, min(1.0, (x - edge0) / (edge1 - edge0)))
    return t * t * (3.0 - 2.0 * t)


def extract_resampled_gray_frames(video_path: Path, count: int) -> list[bytes]:
    """Decode `count` grayscale frames uniformly spanning [0, SRC_END_SEC] via a single ffmpeg pass."""
    speed_factor = OUT_DURATION_SEC / SRC_END_SEC
    vf = (
        f"trim=start=0:end={SRC_END_SEC + 0.05:.3f},"
        f"setpts={speed_factor:.8f}*PTS,"
        f"fps={OUT_FPS},"
        f"format=gray"
    )
    cmd = [
        "ffmpeg", "-v", "error",
        "-i", str(video_path),
        "-vf", vf,
        "-frames:v", str(count),
        "-f", "rawvideo", "-pix_fmt", "gray", "-",
    ]
    raw = subprocess.check_output(cmd)
    frame_bytes = SRC_W * SRC_H
    actual = len(raw) // frame_bytes
    if actual < count:
        raise RuntimeError(f"{video_path}: expected {count} frames, got {actual}")
    return [raw[i * frame_bytes:(i + 1) * frame_bytes] for i in range(count)]


def extract_averaged_settled_gray(video_path: Path, f0: int, f1: int) -> bytes:
    """Average stationary frames [f0..f1] to suppress H.264 quantization noise on the resting master."""
    cmd = [
        "ffmpeg", "-v", "error",
        "-i", str(video_path),
        "-vf", f"select=between(n\\,{f0}\\,{f1}),format=gray",
        "-fps_mode", "passthrough",
        "-f", "rawvideo", "-pix_fmt", "gray", "-",
    ]
    raw = subprocess.check_output(cmd)
    frame_bytes = SRC_W * SRC_H
    cnt = len(raw) // frame_bytes
    if cnt <= 0:
        raise RuntimeError(f"{video_path}: failed to extract settled frames {f0}..{f1}")
    acc = [0] * frame_bytes
    for k in range(cnt):
        base = k * frame_bytes
        for i in range(frame_bytes):
            acc[i] += raw[base + i]
    return bytes((v + cnt // 2) // cnt for v in acc)


def find_owl_text_split_y(b_frame: bytes, t_src: float) -> int | None:
    """Locate the clean empty gap row separating the owl's lower vignette from the 'AthenaAgent' text."""
    if t_src < TEXT_START_SRC_SEC:
        return None
    best_y = None
    best_min = 255
    for y in range(525, 610):
        row_off = y * SRC_W
        row_max = max(b_frame[row_off + x] for x in range(370, 880, 2))
        if row_max <= 14:
            best_y = y
            best_min = row_max
            break
        if row_max < best_min:
            best_min = row_max
            best_y = y
    if best_y is None or best_min > 24:
        u = max(0.0, min(1.0, (t_src - 5.50) / 1.50))
        return int(round(583.0 * (1.0 - u) + 544.0 * u))
    gap_end = best_y
    for y in range(best_y, min(620, best_y + 30)):
        row_off = y * SRC_W
        row_max = max(b_frame[row_off + x] for x in range(370, 880, 2))
        if row_max > 14:
            break
        gap_end = y
    return (best_y + gap_end) // 2


def matte_square_crop(
    b_frame: bytes,
    w_frame: bytes,
    t_src: float,
    crop_size: int,
    crop_x0: int,
    crop_y0: int,
    out_size: int,
) -> Image.Image:
    """Recover clean RGBA square crop via dual-background Difference Matting + text normalization + bottom feather."""
    feather_strength = 1.0 - smoothstep(FEATHER_FADE_OUT_START_SEC, FEATHER_FADE_OUT_END_SEC, t_src)
    split_y = find_owl_text_split_y(b_frame, t_src)

    row_feather = [1.0] * SRC_H
    if feather_strength > 1e-4:
        for y in range(SRC_H):
            if y >= FEATHER_Y_START:
                spatial_fade = smoothstep(FEATHER_Y_START, FEATHER_Y_END, float(y))
                row_feather[y] = 1.0 - feather_strength * spatial_fade

    buf = bytearray(crop_size * crop_size * 4)

    for dy in range(crop_size):
        y_src = crop_y0 + dy
        if y_src < 0 or y_src >= SRC_H:
            continue

        is_text_row = split_y is not None and y_src >= split_y
        feather = row_feather[y_src]
        src_row_off = y_src * SRC_W + crop_x0
        dst_row_off = dy * crop_size * 4

        if is_text_row:
            for dx in range(crop_size):
                x_src = crop_x0 + dx
                if x_src < 0 or x_src >= SRC_W:
                    continue
                bv = b_frame[src_row_off + dx]
                wv = w_frame[src_row_off + dx]
                if bv <= 5 and wv >= 250:
                    continue
                ab = bv / TEXT_B_FULL
                aw = (255.0 - wv) / TEXT_W_DELTA_FULL
                a = 0.5 * (ab + aw)
                if a <= 0.025:
                    continue
                a_norm = max(0.0, min(1.0, (a - 0.025) / 0.945))
                a_byte = int(round(a_norm * 255.0))
                if a_byte == 0:
                    continue
                o = dst_row_off + dx * 4
                buf[o] = TEXT_TARGET_LUMA
                buf[o + 1] = TEXT_TARGET_LUMA
                buf[o + 2] = TEXT_TARGET_LUMA
                buf[o + 3] = a_byte
        else:
            if feather <= 0.001:
                continue
            for dx in range(crop_size):
                x_src = crop_x0 + dx
                if x_src < 0 or x_src >= SRC_W:
                    continue
                bv = b_frame[src_row_off + dx]
                wv = w_frame[src_row_off + dx]
                if bv <= 6 and wv >= 249:
                    continue
                a_raw = 255 - (wv - bv)
                if a_raw <= 10:
                    continue
                if a_raw >= 216:
                    a_clean = 1.0
                    fg = 0.5 * (bv + wv)
                else:
                    a_clean = (a_raw - 10.0) / 206.0
                    a_phys = max(0.04, min(1.0, a_raw / 255.0))
                    fg_b = bv / a_phys
                    fg_w = (wv - 255.0 * (1.0 - a_phys)) / a_phys
                    fg = 0.5 * (fg_b + fg_w)

                a_final = a_clean * feather
                a_byte = int(round(max(0.0, min(1.0, a_final)) * 255.0))
                if a_byte == 0:
                    continue
                v_byte = int(round(max(0.0, min(255.0, fg))))
                o = dst_row_off + dx * 4
                buf[o] = v_byte
                buf[o + 1] = v_byte
                buf[o + 2] = v_byte
                buf[o + 3] = a_byte

    img = Image.frombytes("RGBA", (crop_size, crop_size), bytes(buf))
    if out_size != crop_size:
        img = img.resize((out_size, out_size), Image.Resampling.LANCZOS)
    return img


def blend_rgba(a: Image.Image, b: Image.Image, t: float) -> Image.Image:
    """Premultiplied linear blend of two equal-sized RGBA frames so edges never darken."""
    if t <= 0.0:
        return a
    if t >= 1.0:
        return b
    pa = a.tobytes()
    pb = b.tobytes()
    out = bytearray(len(pa))
    inv_t = 1.0 - t
    for i in range(0, len(pa), 4):
        aa = pa[i + 3]
        ab = pb[i + 3]
        if aa == 0 and ab == 0:
            continue
        af = aa * inv_t + ab * t
        if af < 0.5:
            continue
        # Blend premultiplied RGB then unpremultiply
        r = (pa[i] * aa * inv_t + pb[i] * ab * t) / af
        g = (pa[i + 1] * aa * inv_t + pb[i + 1] * ab * t) / af
        bl = (pa[i + 2] * aa * inv_t + pb[i + 2] * ab * t) / af
        out[i] = max(0, min(255, int(round(r))))
        out[i + 1] = max(0, min(255, int(round(g))))
        out[i + 2] = max(0, min(255, int(round(bl))))
        out[i + 3] = max(0, min(255, int(round(af))))
    return Image.frombytes("RGBA", a.size, bytes(out))


def encode_animated_webp(frames: list[Image.Image], output_path: Path, quality: int) -> None:
    """Encode RGBA PIL frames into an Animated WebP (50ms/frame, play once) via ffmpeg libwebp_anim."""
    output_path.parent.mkdir(parents=True, exist_ok=True)
    cmd = [
        "ffmpeg", "-y", "-v", "error",
        "-f", "rawvideo", "-pix_fmt", "rgba",
        "-s", f"{OUT_WEBP_SIZE}x{OUT_WEBP_SIZE}",
        "-r", str(OUT_FPS),
        "-i", "pipe:0",
        "-c:v", "libwebp_anim",
        "-lossless", "0",
        "-quality", str(quality),
        "-compression_level", "5",
        "-loop", "1",
        str(output_path),
    ]
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE)
    assert proc.stdin is not None
    try:
        for frame in frames:
            proc.stdin.write(frame.tobytes())
        proc.stdin.close()
    except BrokenPipeError:
        pass
    ret = proc.wait()
    if ret != 0:
        raise RuntimeError(f"ffmpeg libwebp_anim exited with {ret}")


def write_alignment_preview(webp_path: Path, png_path: Path, preview_dir: Path) -> None:
    """Verify exact pixel-locked alignment at 2x (416x416 WebP stage vs 352x352 static PNG)."""
    preview_dir.mkdir(parents=True, exist_ok=True)
    im = Image.open(webp_path)
    n = getattr(im, "n_frames", 1)
    im.seek(n - 1)
    anim_end = im.convert("RGBA").resize((416, 416), Image.Resampling.LANCZOS)
    static_img = Image.open(png_path).convert("RGBA").resize((352, 352), Image.Resampling.LANCZOS)
    static_padded = Image.new("RGBA", (416, 416), (0, 0, 0, 0))
    static_padded.paste(static_img, ((416 - 352) // 2, (416 - 352) // 2))

    # Measure premultiplied RGB & alpha diff between final WebP frame and aligned static PNG
    pa = anim_end.tobytes()
    ps = static_padded.tobytes()
    premul_sum = 0.0
    alpha_sum = 0.0
    pixels = len(pa) // 4
    for i in range(0, len(pa), 4):
        premul_sum += abs(pa[i] * pa[i + 3] - ps[i] * ps[i + 3]) / 255.0
        alpha_sum += abs(pa[i + 3] - ps[i + 3])
    mean_diff = premul_sum / pixels
    print(f"End-frame vs Static PNG (416x416): premul_luma_diff={mean_diff:.3f}/255, alpha_diff={alpha_sum / pixels:.3f}/255")

    cmp_img = Image.new("RGB", (416 * 3, 416), (12, 12, 16))
    p_anim = Image.new("RGB", (416, 416), (12, 12, 16))
    p_anim.paste(anim_end, (0, 0), anim_end)
    p_stat = Image.new("RGB", (416, 416), (12, 12, 16))
    p_stat.paste(static_padded, (0, 0), static_padded)
    p_over = Image.new("RGB", (416, 416), (12, 12, 16))
    la, ls, lo = anim_end.load(), static_padded.load(), p_over.load()
    for y in range(416):
        for x in range(416):
            ar = la[x, y][0] * la[x, y][3] // 255
            sr = ls[x, y][0] * ls[x, y][3] // 255
            lo[x, y] = (ar, sr, sr)
    cmp_img.paste(p_anim, (0, 0))
    cmp_img.paste(p_stat, (416, 0))
    cmp_img.paste(p_over, (832, 0))
    d = ImageDraw.Draw(cmp_img)
    d.text((10, 8), "WebP End (208pt)", fill=(230, 230, 230))
    d.text((426, 8), "Static PNG (176pt)", fill=(230, 230, 230))
    d.text((842, 8), f"Overlay (meanDiff={mean_diff:.2f})", fill=(230, 230, 230))
    cmp_img.save(preview_dir / "unified_alignment_overlay.png")


def main() -> int:
    parser = argparse.ArgumentParser(description="Build unified 5s entrance WebP and matching static PNG.")
    parser.add_argument("--black", type=Path, default=DEFAULT_BLACK)
    parser.add_argument("--white", type=Path, default=DEFAULT_WHITE)
    parser.add_argument("--output-webp", type=Path, default=DEFAULT_OUTPUT_WEBP)
    parser.add_argument("--output-png", type=Path, default=DEFAULT_OUTPUT_PNG)
    parser.add_argument("--quality", type=int, default=WEBP_QUALITY)
    parser.add_argument("--preview-dir", type=Path, default=None)
    args = parser.parse_args()

    if not args.black.exists() or not args.white.exists():
        print(f"ERROR: missing input video(s): {args.black}, {args.white}", file=sys.stderr)
        return 1

    print(f"Building noise-averaged resting master from frames {SETTLED_AVG_START_FRAME}..{SETTLED_AVG_END_FRAME}...")
    b_settled = extract_averaged_settled_gray(args.black, SETTLED_AVG_START_FRAME, SETTLED_AVG_END_FRAME)
    w_settled = extract_averaged_settled_gray(args.white, SETTLED_AVG_START_FRAME, SETTLED_AVG_END_FRAME)

    # 1. Export resting 512x512 static PNG (682x682 crop @ 176pt == 3.875 src px/pt)
    static_png = matte_square_crop(
        b_settled, w_settled, SRC_END_SEC,
        STATIC_CROP_SIZE, STATIC_CROP_X0, STATIC_CROP_Y0, OUT_PNG_SIZE)
    args.output_png.parent.mkdir(parents=True, exist_ok=True)
    static_png.save(args.output_png, optimize=True)
    print(f"Saved static PNG: {args.output_png} ({args.output_png.stat().st_size / 1024.0:.1f} KB, {OUT_PNG_SIZE}x{OUT_PNG_SIZE})")

    # 2. Exact settled target in the 806x806 -> 416x416 WebP stage coordinates (same 3.875 src px/pt!)
    settled_webp_target = matte_square_crop(
        b_settled, w_settled, SRC_END_SEC,
        WEBP_CROP_SIZE, WEBP_CROP_X0, WEBP_CROP_Y0, OUT_WEBP_SIZE)

    print(f"Extracting {OUT_FRAMES} aligned frames from 0..{SRC_END_SEC:.2f}s -> {OUT_DURATION_SEC:.1f}s @ {OUT_FPS}fps...")
    b_frames = extract_resampled_gray_frames(args.black, OUT_FRAMES)
    w_frames = extract_resampled_gray_frames(args.white, OUT_FRAMES)

    print(f"Matting {OUT_FRAMES} frames ({OUT_WEBP_SIZE}x{OUT_WEBP_SIZE}) with end-lock easing...")
    rgba_frames: list[Image.Image] = []
    ease_start_idx = OUT_FRAMES - EASE_TO_SETTLED_FRAMES
    for i in range(OUT_FRAMES):
        t_src = (i / (OUT_FRAMES - 1)) * SRC_END_SEC
        frame = matte_square_crop(
            b_frames[i], w_frames[i], t_src,
            WEBP_CROP_SIZE, WEBP_CROP_X0, WEBP_CROP_Y0, OUT_WEBP_SIZE)
        if i >= ease_start_idx:
            # Smoothstep ease over the final 6 frames (300ms) into the exact settled master frame
            u = (i - ease_start_idx + 1) / float(EASE_TO_SETTLED_FRAMES)
            eased = u * u * (3.0 - 2.0 * u)
            frame = blend_rgba(frame, settled_webp_target, eased)
        rgba_frames.append(frame)
        if (i + 1) % 25 == 0 or i == OUT_FRAMES - 1:
            print(f"  matted {i + 1}/{OUT_FRAMES} frames")

    print(f"Encoding Animated WebP -> {args.output_webp} (quality={args.quality})...")
    encode_animated_webp(rgba_frames, args.output_webp, args.quality)
    size_kb = args.output_webp.stat().st_size / 1024.0
    print(f"Done: {args.output_webp} ({size_kb:.1f} KB / {size_kb / 1024.0:.2f} MB, {OUT_FRAMES} frames @ {OUT_FPS}fps)")

    if args.preview_dir is not None:
        write_alignment_preview(args.output_webp, args.output_png, args.preview_dir)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
