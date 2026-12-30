#!/usr/bin/env python3
"""
Convert the four Mode Portal source MP4 videos into seamless looping opaque Animated WebP assets,
replacing the static WebP portraits in Assets/Portal/.

Inputs:
  Assets/Portal/PeripatosDark.mp4     (720x1280, 24fps, 10s)
  Assets/Portal/PeripatosLight.mp4    (720x1280, 24fps, 10s)
  Assets/Portal/ErgasterionDark.mp4   (720x1280, 24fps, 10s)
  Assets/Portal/ErgasterionLight.mp4  (720x1280, 24fps, 10s)

Outputs (in-place replacement of the static portraits):
  Assets/Portal/PeripatosDark.webp    (540x720, 3:4, 12.5fps, 75 frames = 6.0s seamless loop)
  Assets/Portal/PeripatosLight.webp   (540x720, 3:4, 12.5fps, 75 frames = 6.0s seamless loop)
  Assets/Portal/ErgasterionDark.webp  (540x720, 3:4, 12.5fps, 75 frames = 6.0s seamless loop)
  Assets/Portal/ErgasterionLight.webp (540x720, 3:4, 12.5fps, 75 frames = 6.0s seamless loop)

Pipeline:
  1. Extract source window [1.40s .. 8.60s] (7.20s -> 90 frames @ 12.5fps, exact 80ms/frame),
     cropped to 3:4 (720x960, preserving helmet plume/owl wing/scroll/compass) and scaled to 540x720.
  2. Fold the final 1.20s (15 frames) into the first 1.20s via smooth cosine crossfade to produce
     a 75-frame (6.00s) infinite loop with zero wrap-around snap.
  3. Strip audio and encode as opaque lossy Animated WebP (loop=0).
"""

from __future__ import annotations

import argparse
import math
import subprocess
import sys
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
PORTAL_DIR = ROOT / "Assets" / "Portal"

OUT_W = 540
OUT_H = 720
OUT_FPS = 12.5          # Exact 80 ms per frame in WebP header
LOOP_FRAMES = 75        # 6.00 s seamless loop
OVERLAP_FRAMES = 15     # 1.20 s smooth cosine crossfade overlap
TOTAL_SRC_FRAMES = LOOP_FRAMES + OVERLAP_FRAMES  # 90 frames = 7.20 s source window
SRC_START_SEC = 1.40
WEBP_QUALITY = 72

# Calibrated 3:4 vertical crop (720x960 from 720x1280) per portrait.
PORTAL_SPECS = [
    ("PeripatosDark", 136),
    ("PeripatosLight", 136),
    ("ErgasterionDark", 132),
    ("ErgasterionLight", 132),
]


def extract_frames_rgb(video_path: Path, crop_y0: int) -> list[bytes]:
    """Decode TOTAL_SRC_FRAMES RGB24 frames scaled to OUT_W x OUT_H via ffmpeg."""
    src_dur = TOTAL_SRC_FRAMES / OUT_FPS + 0.15
    vf = (
        f"trim=start={SRC_START_SEC:.3f}:duration={src_dur:.3f},"
        f"setpts=PTS-STARTPTS,"
        f"fps={OUT_FPS},"
        f"crop=720:960:0:{crop_y0},"
        f"scale={OUT_W}:{OUT_H}:flags=lanczos,"
        f"format=rgb24"
    )
    cmd = [
        "ffmpeg", "-v", "error",
        "-i", str(video_path),
        "-an",
        "-vf", vf,
        "-frames:v", str(TOTAL_SRC_FRAMES),
        "-f", "rawvideo", "-pix_fmt", "rgb24", "-",
    ]
    raw = subprocess.check_output(cmd)
    frame_bytes = OUT_W * OUT_H * 3
    actual = len(raw) // frame_bytes
    if actual < TOTAL_SRC_FRAMES:
        raise RuntimeError(f"{video_path}: expected {TOTAL_SRC_FRAMES} frames, got {actual}")
    return [raw[i * frame_bytes:(i + 1) * frame_bytes] for i in range(TOTAL_SRC_FRAMES)]


def build_seamless_loop_frames(src_frames: list[bytes]) -> list[bytes]:
    """
    Build LOOP_FRAMES seamless loop by blending tail [LOOP_FRAMES .. TOTAL_SRC_FRAMES-1]
    into head [0 .. OVERLAP_FRAMES-1] using a smooth cosine ease:
      At i = 0:                  mostly tail[0] (continuous with frame LOOP_FRAMES-1)
      At i = OVERLAP_FRAMES - 1: mostly head[OVERLAP_FRAMES - 1] (continuous with frame OVERLAP_FRAMES)
    """
    loop_frames: list[bytes] = []
    for i in range(LOOP_FRAMES):
        if i < OVERLAP_FRAMES:
            # Progress through overlap in (0, 1): 1/(N+1) .. N/(N+1)
            u = (i + 1) / float(OVERLAP_FRAMES + 1)
            w_head = 0.5 - 0.5 * math.cos(math.pi * u)
            head_img = Image.frombytes("RGB", (OUT_W, OUT_H), src_frames[i])
            tail_img = Image.frombytes("RGB", (OUT_W, OUT_H), src_frames[LOOP_FRAMES + i])
            blended = Image.blend(tail_img, head_img, w_head)
            loop_frames.append(blended.tobytes())
        else:
            loop_frames.append(src_frames[i])
    return loop_frames


def encode_animated_webp(frames: list[bytes], output_path: Path, quality: int) -> None:
    """
    Encode opaque RGB24 frames into an infinite-loop Animated WebP where every frame is an
    independent full-rect keyframe (kmin=1, kmax=1 -> RequiredFrame == -1 in Skia SKCodec),
    guaranteeing O(1) random-access frame decode with zero delta-chain catch-up lag.
    """
    output_path.parent.mkdir(parents=True, exist_ok=True)
    pil_frames = [Image.frombytes("RGB", (OUT_W, OUT_H), raw) for raw in frames]
    frame_duration_ms = int(round(1000.0 / OUT_FPS))  # 80 ms exact
    pil_frames[0].save(
        output_path,
        format="WEBP",
        save_all=True,
        append_images=pil_frames[1:],
        duration=frame_duration_ms,
        loop=0,
        quality=quality,
        method=4,
        minimize_size=False,
        kmin=1,
        kmax=1,
    )


def write_preview_sheet(preview_dir: Path) -> None:
    """Write a verification strip showing frame 0, mid-loop, and last frame of all 4 Portal WebPs."""
    preview_dir.mkdir(parents=True, exist_ok=True)
    tw, th = 270, 360
    grid = Image.new("RGB", (tw * 3, th * len(PORTAL_SPECS)))
    draw = ImageDraw.Draw(grid)
    for row, (name, _) in enumerate(PORTAL_SPECS):
        im = Image.open(PORTAL_DIR / f"{name}.webp")
        n = getattr(im, "n_frames", 1)
        for col, (label, idx) in enumerate([("f0 (0.0s)", 0), ("mid (3.0s)", n // 2), (f"end (f{n-1})", n - 1)]):
            im.seek(min(idx, n - 1))
            tile = im.convert("RGB").resize((tw, th), Image.Resampling.LANCZOS)
            grid.paste(tile, (col * tw, row * th))
            draw.text((col * tw + 8, row * th + 8), f"{name} {label}", fill=(255, 220, 80))
    grid.save(preview_dir / "portal_webp_verify.png")


def main() -> int:
    parser = argparse.ArgumentParser(description="Build seamless looping Animated WebP assets for Mode Portal.")
    parser.add_argument("--quality", type=int, default=WEBP_QUALITY)
    parser.add_argument("--preview-dir", type=Path, default=None)
    args = parser.parse_args()

    total_bytes = 0
    for name, crop_y0 in PORTAL_SPECS:
        src = PORTAL_DIR / f"{name}.mp4"
        dst = PORTAL_DIR / f"{name}.webp"
        if not src.exists():
            print(f"ERROR: missing source video {src}", file=sys.stderr)
            return 1
        print(f"Processing {name}: crop y0={crop_y0} -> {OUT_W}x{OUT_H}, {LOOP_FRAMES} frames @ {OUT_FPS}fps (q={args.quality})...")
        src_frames = extract_frames_rgb(src, crop_y0)
        loop_frames = build_seamless_loop_frames(src_frames)
        encode_animated_webp(loop_frames, dst, args.quality)
        sz = dst.stat().st_size
        total_bytes += sz
        print(f"  wrote {dst.name}: {sz / 1024 / 1024:.2f} MB")

    print(f"Total 4 animated Portal WebPs: {total_bytes / 1024 / 1024:.2f} MB")
    if args.preview_dir is not None:
        write_preview_sheet(args.preview_dir)
        print(f"Wrote verification preview to {args.preview_dir / 'portal_webp_verify.png'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
