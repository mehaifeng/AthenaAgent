#!/usr/bin/env python3
"""Compile the GNOME Icon Development Kit (Icon Library) symbolic SVGs listed in
Scripts/gnome-icons.manifest into Styles/GnomeIcons.axaml as Avalonia StreamGeometry
resources.

    python3 Scripts/generate-gnome-icons.py [--gresource /path/to/icons.gresource | --dir /path/to/svgs]

By default, reads the bundled DevKit icons.gresource from the locally installed
org.gnome.design.IconLibrary Flatpak.

How stroke baking works:
*   GNOME 51 / GTK4 DevKit icons are GPA (Grappa) stroke-based symbolic SVGs on a 16x16
    canvas (fill="none", stroke-width="2"/"1", round caps/joins, occasional <circle>/<rect>).
*   Avalonia's PathIcon renders a single StreamGeometry with ambient Foreground inheritance
    (hover, disabled, semantic status tints, and live theme switching) in one Skia drawPath
    call with zero runtime SVG parsing and zero extra visual-tree elements.
*   This compiler invokes SkiaSharp's native SKPaint.GetFillPath (at 4x resolution scale)
    + SKPathOp.Union + SKPath.Simplify (Scripts/bake-svg-strokes.cs) to expand strokes into
    clean, non-overlapping EvenOdd (F0) outlines on the native 16x16 canvas, pinning every
    icon to one shared 16x16 zero-coverage canvas frame so optical stroke weights stay uniform.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MANIFEST = os.path.join(REPO_ROOT, "Scripts", "gnome-icons.manifest")
BAKER_CS = os.path.join(REPO_ROOT, "Scripts", "bake-svg-strokes.cs")
OUTPUT = os.path.join(REPO_ROOT, "Styles", "GnomeIcons.axaml")

DEFAULT_GRESOURCE = (
    "/var/lib/flatpak/app/org.gnome.design.IconLibrary/current/active/files"
    "/share/icon-library/icons.gresource"
)
GRESOURCE_PREFIX = "/org/gnome/design/IconLibrary/icons/16x16/actions/"

GPA_NS = "{https://www.gtk.org/grappa}"
CANVAS = 16.0

COMMANDS = {
    "M": 2, "L": 2, "T": 2,
    "H": 1, "V": 1,
    "C": 6, "S": 4, "Q": 4,
    "A": 7,
    "Z": 0,
}

TOKEN = re.compile(r"([MmLlHhVvCcSsQqTtAaZz])|([-+]?(?:\d*\.\d+|\d+\.?)(?:[eE][-+]?\d+)?)")
NUMBER = re.compile(r"[-+]?(?:\d*\.\d+|\d+\.?)(?:[eE][-+]?\d+)?")


def fmt(value: float) -> str:
    """Compact decimal accurate to 0.001 on the 16x16 canvas (~0.006% of icon size)."""
    text = f"{value:.3f}"
    if "." in text:
        text = text.rstrip("0").rstrip(".")
    return "0" if text in ("", "-0") else text


def pascal(slug: str) -> str:
    return "".join(part[:1].upper() + part[1:] for part in re.split(r"[-_]", slug))


def normalize_path(d: str) -> str:
    """Re-serialize Skia's SVG path data with clean rounded decimals and explicit spaces."""
    tokens = [(m.group(1), m.group(2)) for m in TOKEN.finditer(d)]
    out: list[str] = []
    index = 0
    command = None
    while index < len(tokens):
        letter, _ = tokens[index]
        if letter:
            command = letter
            index += 1
        elif command is None:
            raise ValueError(f"path data starts with a number: {d[:40]!r}")
        elif command in ("M", "m"):
            command = "L" if command == "M" else "l"

        upper = command.upper()
        arity = COMMANDS[upper]
        args: list[str] = []
        for i in range(arity):
            if index >= len(tokens) or tokens[index][0] is not None:
                raise ValueError(f"truncated {command} command in {d[:40]!r}")
            val = float(tokens[index][1])
            if upper == "A" and i in (3, 4):
                args.append(str(int(round(val))))
            else:
                args.append(fmt(val))
            index += 1

        if arity == 0:
            out.append(command)
            command = None
        else:
            out.append(command + " " + " ".join(args))
    return " ".join(out)


def canvas_frame(size: float) -> str:
    """Zero-coverage double-traced frame pinning geometry bounds to [0, size]^2 under F0 EvenOdd."""
    end = fmt(size)
    return f"M 0 0 H {end} V {end} H 0 Z M 0 0 H {end} V {end} H 0 Z"


def parse_manifest() -> list[str]:
    slugs: list[str] = []
    seen: set[str] = set()
    with open(MANIFEST, encoding="utf-8") as handle:
        for lineno, raw in enumerate(handle, 1):
            line = raw.split("#", 1)[0].strip()
            if not line:
                continue
            if line in seen:
                raise SystemExit(f"{MANIFEST}:{lineno}: duplicate icon slug {line!r}")
            seen.add(line)
            slugs.append(line)
    return slugs


def load_svg_source(slugs: list[str], gresource_path: str | None, svg_dir: str | None) -> dict[str, str]:
    svgs: dict[str, str] = {}
    if svg_dir:
        for slug in slugs:
            for candidate in (f"{slug}-symbolic.svg", f"{slug}.svg"):
                full = os.path.join(svg_dir, candidate)
                if os.path.exists(full):
                    svgs[slug] = open(full, encoding="utf-8").read()
                    break
            else:
                raise SystemExit(f"missing SVG in {svg_dir}: {slug}-symbolic.svg")
        return svgs

    path = gresource_path or DEFAULT_GRESOURCE
    if not os.path.exists(path):
        raise SystemExit(
            f"missing Icon Library gresource: {path}\n"
            f"Pass --gresource <path> or --dir <svg-directory>."
        )
    try:
        from gi.repository import Gio
    except ImportError as exc:
        raise SystemExit(f"PyGObject (gi.repository.Gio) is required to read {path}: {exc}")

    resource = Gio.Resource.load(path)
    for slug in slugs:
        res_path = f"{GRESOURCE_PREFIX}{slug}-symbolic.svg"
        try:
            data = resource.lookup_data(res_path, Gio.ResourceLookupFlags.NONE)
        except Exception as exc:
            raise SystemExit(f"missing {res_path} in {path}: {exc}")
        svgs[slug] = data.get_data().decode("utf-8")
    return svgs


def parse_float(val: str | None, default: float = 0.0) -> float:
    if not val:
        return default
    cleaned = val.strip().rstrip("px")
    return float(cleaned) if cleaned else default


def parse_style(style_str: str | None) -> dict[str, str]:
    out: dict[str, str] = {}
    if not style_str:
        return out
    for decl in style_str.split(";"):
        if ":" in decl:
            k, v = decl.split(":", 1)
            out[k.strip()] = v.strip()
    return out


def extract_shapes(slug: str, raw_svg: str) -> list[dict]:
    root = ET.fromstring(raw_svg)
    w = parse_float(root.get("width"), 16.0)
    h = parse_float(root.get("height"), 16.0)
    if abs(w - 16.0) > 1e-3 or abs(h - 16.0) > 1e-3:
        raise SystemExit(f"{slug}: expected 16x16 canvas, got {w}x{h}")

    active_state = root.get(f"{GPA_NS}state", "0")
    state_names = (root.get(f"{GPA_NS}state-names") or "").split()
    active_tokens = {active_state, "all"}
    try:
        idx = int(active_state)
        if 0 <= idx < len(state_names):
            active_tokens.add(state_names[idx])
    except ValueError:
        pass

    shapes: list[dict] = []

    def walk(el: ET.Element):
        for child in el:
            tag = child.tag.split("}")[-1]
            if tag in ("metadata", "namedview", "defs", "title", "desc"):
                continue
            est = child.get(f"{GPA_NS}states")
            if est is not None:
                tokens = set(est.split())
                if "none" in tokens or not (tokens & active_tokens):
                    continue
            if child.get("transform"):
                raise SystemExit(f"{slug}: unsupported transform={child.get('transform')!r} on <{tag}>")

            if tag == "g":
                walk(child)
                continue

            if tag not in ("path", "circle", "rect", "ellipse", "line", "polygon", "polyline"):
                raise SystemExit(f"{slug}: unsupported SVG element <{tag}>")

            style = parse_style(child.get("style"))
            def attr(name: str, default: str | None = None) -> str | None:
                return child.get(name) if child.get(name) is not None else style.get(name, default)

            cls = set((child.get("class") or "").split())
            gfill = child.get(f"{GPA_NS}fill")
            gstroke = child.get(f"{GPA_NS}stroke")
            fill_val = attr("fill")
            stroke_val = attr("stroke")

            if gfill == "none" or "transparent-fill" in cls or fill_val in ("none", "transparent"):
                has_fill = False
            elif gfill is not None or "foreground-fill" in cls or (fill_val is not None and fill_val not in ("none", "transparent")):
                has_fill = True
            else:
                has_fill = False

            if gstroke == "none" or stroke_val in ("none", "transparent"):
                has_stroke = False
            elif gstroke is not None or "foreground-stroke" in cls or stroke_val is not None:
                has_stroke = True
            else:
                has_stroke = False

            if not has_fill and not has_stroke:
                continue

            entry: dict = {
                "kind": tag,
                "fill": has_fill,
                "fillRule": (attr("fill-rule") or "nonzero").lower(),
                "stroke": has_stroke,
                "strokeWidth": parse_float(attr("stroke-width"), 1.0),
                "cap": (attr("stroke-linecap") or "butt").lower(),
                "join": (attr("stroke-linejoin") or "miter").lower(),
                "miter": parse_float(attr("stroke-miterlimit"), 4.0),
            }

            if tag == "path":
                d = (child.get("d") or "").strip()
                if not d:
                    continue
                entry["d"] = d
            elif tag == "circle":
                entry["cx"] = parse_float(child.get("cx"))
                entry["cy"] = parse_float(child.get("cy"))
                entry["r"] = parse_float(child.get("r"))
            elif tag == "rect":
                ew = parse_float(child.get("width"))
                eh = parse_float(child.get("height"))
                rx_raw, ry_raw = child.get("rx"), child.get("ry")
                if rx_raw is None and ry_raw is None:
                    rx = ry = 0.0
                elif rx_raw is None:
                    rx = ry = parse_float(ry_raw)
                elif ry_raw is None:
                    rx = ry = parse_float(rx_raw)
                else:
                    rx, ry = parse_float(rx_raw), parse_float(ry_raw)
                entry["x"] = parse_float(child.get("x"))
                entry["y"] = parse_float(child.get("y"))
                entry["w"] = ew
                entry["h"] = eh
                entry["rx"] = min(rx, ew / 2.0)
                entry["ry"] = min(ry, eh / 2.0)
            elif tag == "ellipse":
                entry["cx"] = parse_float(child.get("cx"))
                entry["cy"] = parse_float(child.get("cy"))
                entry["rx"] = parse_float(child.get("rx"))
                entry["ry"] = parse_float(child.get("ry"))
            elif tag == "line":
                entry["x1"] = parse_float(child.get("x1"))
                entry["y1"] = parse_float(child.get("y1"))
                entry["x2"] = parse_float(child.get("x2"))
                entry["y2"] = parse_float(child.get("y2"))
            elif tag in ("polygon", "polyline"):
                nums = [float(x) for x in NUMBER.findall(child.get("points") or "")]
                entry["points"] = nums

            shapes.append(entry)

    walk(root)
    if not shapes:
        raise SystemExit(f"{slug}: no visible vector shapes in default state {active_state!r}")
    return shapes


def bake_with_skia(payload: list[dict]) -> list[dict]:
    env = os.environ.copy()
    env.setdefault("TMPDIR", "/var/tmp")
    env["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1"
    proc = subprocess.run(
        ["dotnet", "run", "--file", BAKER_CS],
        input=json.dumps(payload),
        text=True,
        capture_output=True,
        cwd=tempfile.gettempdir(),  # keep CWD away from Athena.UI.csproj
        env=env,
    )
    if proc.returncode != 0:
        sys.stderr.write(proc.stderr)
        sys.stderr.write(proc.stdout)
        raise SystemExit(f"SkiaSharp stroke baker failed (exit {proc.returncode})")
    return json.loads(proc.stdout)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--gresource", help="path to Icon Library icons.gresource")
    parser.add_argument("--dir", help="directory of <slug>-symbolic.svg files")
    args = parser.parse_args()

    slugs = parse_manifest()
    svgs = load_svg_source(slugs, args.gresource, args.dir)

    payload = [{"name": slug, "shapes": extract_shapes(slug, svgs[slug])} for slug in slugs]
    baked = bake_with_skia(payload)

    frame = canvas_frame(CANVAS)
    entries: list[tuple[str, str]] = []
    overshoots: list[str] = []

    for item in baked:
        slug = item["name"]
        l, t, r, b = item["left"], item["top"], item["right"], item["bottom"]
        if l < -0.25 or t < -0.25 or r > CANVAS + 0.25 or b > CANVAS + 0.25:
            overshoots.append(f"  {slug}: [{l}, {t}, {r}, {b}]")
        norm = normalize_path(item["d"])
        entries.append((pascal(slug), f"{norm} {frame}"))

    if overshoots:
        print("Notice: icons slightly extending past [0, 16]:", file=sys.stderr)
        for line in overshoots:
            print(line, file=sys.stderr)

    lines = [
        '<ResourceDictionary xmlns="https://github.com/avaloniaui"',
        '                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">',
        "    <!--",
        "        GENERATED FILE — do not edit by hand.",
        "",
        "        Source: GNOME Icon Development Kit / Icon Library (org.gnome.design.IconLibrary)",
        "        Authors: Jakub Steiner & GNOME Design Team",
        "        Licence: CC0 1.0 Universal (https://creativecommons.org/publicdomain/zero/1.0/)",
        "        Regenerate: python3 Scripts/generate-gnome-icons.py",
        "        Edit Scripts/gnome-icons.manifest to add or drop an icon.",
        "",
        "        Views must not bind to these keys directly — use the semantic AthenaIcon*",
        "        aliases in Styles/AppIcons.axaml so the vendor stays swappable.",
        "",
        "        Each icon's 16x16 strokes are expanded (at 4x resolution), boolean-unioned, and",
        "        simplified by SkiaSharp onto the native 16x16 canvas with a zero-coverage canvas",
        "        frame under F0 (EvenOdd), delivering single-drawPath performance and exact holes.",
        "    -->",
    ]
    for key, data in sorted(entries):
        lines.append(f'    <StreamGeometry x:Key="GnomeIcon{key}">F0 {data}</StreamGeometry>')
    lines.append("</ResourceDictionary>")
    lines.append("")

    with open(OUTPUT, "w", encoding="utf-8", newline="\n") as handle:
        handle.write("\n".join(lines))

    print(f"wrote {len(entries)} icons to {os.path.relpath(OUTPUT, REPO_ROOT)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
