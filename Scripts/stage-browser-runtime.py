#!/usr/bin/env python3
"""Download, verify, compile and stage the pinned CEF browser runtime & C ABI bridge."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import tarfile
import tempfile
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
MANIFEST_PATH = ROOT / "Services/ComputerUse/BrowserRuntime.json"
BRIDGE_SRC = ROOT / "Native/CefBridge"

# Keep only English + Chinese Chromium UI locales (web page rendering of all languages is unaffected).
ALLOWED_LOCALES = frozenset({"en-US", "en-GB", "zh-CN", "zh-TW"})
ALLOWED_MAC_LPROJ = frozenset({"Base.lproj", "en.lproj", "en_GB.lproj", "zh_CN.lproj", "zh_TW.lproj"})
RUNTIME_PACKAGING_REVISION = "v2-stripped-locales"
LINUX_STRIP_TARGETS = (
    "libcef.so",
    "libvk_swiftshader.so",
    "libEGL.so",
    "libGLESv2.so",
    "libvulkan.so.1",
)

MAC_HELPERS = [
    ("Athena Helper", "com.athena.ai.helper"),
    ("Athena Helper (GPU)", "com.athena.ai.helper.gpu"),
    ("Athena Helper (Renderer)", "com.athena.ai.helper.renderer"),
    ("Athena Helper (Plugin)", "com.athena.ai.helper.plugin"),
]


def file_hash(path: Path, algo: str) -> str:
    h = hashlib.new(algo)
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def verify_archive(path: Path, package: dict) -> bool:
    if not path.is_file():
        return False
    if "sha256" in package and file_hash(path, "sha256") != package["sha256"]:
        return False
    if "sha1" in package and file_hash(path, "sha1") != package["sha1"]:
        return False
    return True


def host_rid() -> str:
    sys_name = platform.system().lower()
    arch = platform.machine().lower()
    os_part = "win" if sys_name.startswith("win") else "osx" if sys_name == "darwin" else "linux"
    arch_part = "arm64" if arch in ("arm64", "aarch64") else "x64"
    return f"{os_part}-{arch_part}"


def is_sdk_complete(sdk_dir: Path, rid: str) -> bool:
    if not (sdk_dir / "include/capi/cef_app_capi.h").is_file():
        return False
    if rid.startswith("osx-"):
        return (
            (sdk_dir / "Release/Chromium Embedded Framework.framework/Chromium Embedded Framework").is_file()
            and (sdk_dir / "libcef_dll/wrapper/libcef_dll_dylib.cc").is_file()
            and (sdk_dir / "libcef_dll/wrapper/cef_scoped_library_loader_mac.mm").is_file()
        )
    if rid.startswith("win-"):
        return (
            (sdk_dir / "Release/libcef.dll").is_file()
            and (sdk_dir / "Release/libcef.lib").is_file()
        )
    return (sdk_dir / "Release/libcef.so").is_file()


def is_bridge_complete(build_dir: Path, rid: str, expected_digest: str) -> bool:
    done = build_dir / ".built"
    if not done.is_file() or done.read_text(encoding="utf-8").strip() != expected_digest:
        return False
    if rid.startswith("osx-"):
        return (
            (build_dir / "libathena_cef_bridge.dylib").is_file()
            and (build_dir / "athena_cef_helper").is_file()
        )
    if rid.startswith("win-"):
        return (
            (build_dir / "athena_cef_bridge.dll").is_file()
            and (build_dir / "athena_cef_helper.exe").is_file()
        )
    return (
        (build_dir / "libathena_cef_bridge.so").is_file()
        and (build_dir / "athena_cef_helper").is_file()
    )


def is_runtime_sdk_staged_complete(dest: Path, rid: str) -> bool:
    if rid.startswith("osx-"):
        return (dest / "Frameworks/Chromium Embedded Framework.framework/Chromium Embedded Framework").is_file()
    if rid.startswith("win-"):
        return (dest / "libcef.dll").is_file() and (dest / "locales/en-US.pak").is_file()
    return (dest / "libcef.so").is_file() and (dest / "locales/en-US.pak").is_file()


def is_bridge_staged_complete(dest: Path, rid: str) -> bool:
    if rid.startswith("osx-"):
        frameworks = dest / "Frameworks"
        if not (dest / "libathena_cef_bridge.dylib").is_file():
            return False
        return all((frameworks / f"{name}.app/Contents/MacOS" / name).is_file() for name, _ in MAC_HELPERS)
    if rid.startswith("win-"):
        return (dest / "athena_cef_bridge.dll").is_file() and (dest / "athena_cef_helper.exe").is_file()
    return (dest / "libathena_cef_bridge.so").is_file() and (dest / "athena_cef_helper").is_file()


def is_staged_complete(dest: Path, rid: str) -> bool:
    if rid.startswith("osx-"):
        if not (dest / "Contents/Info.plist").is_file():
            return False
    return is_runtime_sdk_staged_complete(dest, rid) and is_bridge_staged_complete(dest, rid)


def ensure_cef_sdk(rid: str, version: str, package: dict, cache: Path) -> Path:
    cache.mkdir(parents=True, exist_ok=True)
    sdk_dir = cache / f"{version}-{rid}"
    if is_sdk_complete(sdk_dir, rid):
        return sdk_dir

    archive = cache / package["file"]
    if not verify_archive(archive, package):
        url = "https://cef-builds.spotifycdn.com/" + package["file"].replace("+", "%2B")
        print(f"Downloading {package['file']} ...", flush=True)
        with tempfile.NamedTemporaryFile(dir=cache, delete=False) as tmp:
            partial = Path(tmp.name)
        try:
            with urllib.request.urlopen(url, timeout=300) as resp, partial.open("wb") as out:
                shutil.copyfileobj(resp, out)
            if not verify_archive(partial, package):
                raise RuntimeError(f"CEF archive checksum mismatch: {package['file']}")
            os.replace(partial, archive)
        finally:
            partial.unlink(missing_ok=True)

    print(f"Extracting {package['file']} ...", flush=True)
    staging = Path(tempfile.mkdtemp(dir=cache, prefix="extract-"))
    try:
        with tarfile.open(archive, "r:bz2") as tf:
            names = tf.getnames()
            top = names[0].split("/")[0]
            tf.extractall(staging, filter="tar")
        extracted = staging / top
        if sdk_dir.exists():
            shutil.rmtree(sdk_dir)
        os.replace(extracted, sdk_dir)
    finally:
        shutil.rmtree(staging, ignore_errors=True)
    if not is_sdk_complete(sdk_dir, rid):
        raise RuntimeError(f"Extracted CEF SDK at {sdk_dir} is incomplete for {rid}.")
    return sdk_dir


def runtime_sdk_stamp(rid: str, version: str, package: dict) -> str:
    """Stable stamp bound strictly to the upstream CEF SDK + packaging rules (never Native/CefBridge sources)."""
    h = hashlib.sha256()
    pkg_id = package.get("sha256") or package.get("sha1") or package.get("file", "")
    locales = ",".join(sorted(ALLOWED_LOCALES))
    stripped = "1" if rid.startswith("linux-") else "0"
    h.update(f"{RUNTIME_PACKAGING_REVISION}:{rid}:{version}:{pkg_id}:locales={locales}:stripped={stripped}".encode())
    return h.hexdigest()


def bridge_source_files_for_rid(rid: str) -> list[Path]:
    """Return only bridge sources that participate in building the given RID (prevents cross-OS hash churn)."""
    platform_file = (
        "cef_bridge_mac.mm" if rid.startswith("osx-")
        else "cef_bridge_win.cpp" if rid.startswith("win-")
        else "cef_bridge_linux.cpp"
    )
    selected: list[Path] = []
    for p in sorted(BRIDGE_SRC.glob("*")):
        if not p.is_file():
            continue
        if p.suffix in (".h", ".hpp") or p.name in ("cef_bridge_core.cpp", "cef_helper_main.cpp", platform_file):
            selected.append(p)
    return selected


def bridge_sources_digest(rid: str, version: str) -> str:
    h = hashlib.sha256()
    h.update(f"{rid}:{version}".encode())
    for p in bridge_source_files_for_rid(rid):
        h.update(p.name.encode())
        h.update(p.read_bytes())
    return h.hexdigest()


def write_helper_plist(bundle_dir: Path, name: str, bundle_id: str, version: str) -> None:
    plist = f"""<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
\t<key>CFBundleDevelopmentRegion</key>
\t<string>en</string>
\t<key>CFBundleDisplayName</key>
\t<string>{name}</string>
\t<key>CFBundleExecutable</key>
\t<string>{name}</string>
\t<key>CFBundleIdentifier</key>
\t<string>{bundle_id}</string>
\t<key>CFBundleInfoDictionaryVersion</key>
\t<string>6.0</string>
\t<key>CFBundleName</key>
\t<string>{name}</string>
\t<key>CFBundlePackageType</key>
\t<string>APPL</string>
\t<key>CFBundleShortVersionString</key>
\t<string>{version}</string>
\t<key>CFBundleVersion</key>
\t<string>{version}</string>
\t<key>LSBackgroundOnly</key>
\t<true/>
\t<key>LSUIElement</key>
\t<true/>
\t<key>NSSupportsAutomaticGraphicsSwitching</key>
\t<true/>
</dict>
</plist>
"""
    (bundle_dir / "Contents/Info.plist").write_text(plist, encoding="utf-8")


def build_mac(sdk_dir: Path, build_dir: Path, rid: str, api_version: int, version: str) -> None:
    arch = "arm64" if rid.endswith("arm64") else "x86_64"
    bridge_out = build_dir / "libathena_cef_bridge.dylib"
    helper_out = build_dir / "athena_cef_helper"
    dylib_stub = sdk_dir / "libcef_dll/wrapper/libcef_dll_dylib.cc"
    loader_mm = sdk_dir / "libcef_dll/wrapper/cef_scoped_library_loader_mac.mm"
    common = [
        "xcrun", "clang++", "-std=c++20", "-O2", "-arch", arch,
        f"-DCEF_API_VERSION={api_version}",
        "-DATHENA_CEF_BRIDGE_BUILD",
        "-DWRAPPING_CEF_SHARED",
        "-I", str(sdk_dir),
        "-I", str(BRIDGE_SRC),
    ]
    subprocess.run(
        common + [
            "-shared", "-fobjc-arc", "-fvisibility=hidden",
            "-Wall", "-Wextra", "-Wno-unused-parameter", "-Wno-missing-field-initializers",
            str(BRIDGE_SRC / "cef_bridge_core.cpp"),
            str(BRIDGE_SRC / "cef_bridge_mac.mm"),
            str(dylib_stub),
            str(loader_mm),
            "-framework", "Cocoa",
            "-framework", "AppKit",
            "-framework", "CoreFoundation",
            "-install_name", "@rpath/libathena_cef_bridge.dylib",
            "-o", str(bridge_out),
        ],
        check=True,
    )
    subprocess.run(
        common + [
            "-Wall", "-Wextra", "-Wno-unused-parameter", "-Wno-missing-field-initializers",
            str(BRIDGE_SRC / "cef_helper_main.cpp"),
            str(dylib_stub),
            str(loader_mm),
            "-framework", "Cocoa",
            "-framework", "CoreFoundation",
            "-o", str(helper_out),
        ],
        check=True,
    )
    subprocess.run(["codesign", "--force", "--sign", "-", str(bridge_out)], check=True)
    subprocess.run(["codesign", "--force", "--sign", "-", str(helper_out)], check=True)


def build_linux(sdk_dir: Path, build_dir: Path, api_version: int) -> None:
    cxx = shutil.which("clang++") or shutil.which("g++")
    if not cxx:
        raise RuntimeError("A C++ compiler (clang++ or g++) is required to build the Linux CEF bridge.")
    bridge_out = build_dir / "libathena_cef_bridge.so"
    helper_out = build_dir / "athena_cef_helper"
    release_dir = sdk_dir / "Release"
    common = [
        cxx, "-std=c++20", "-O2",
        f"-DCEF_API_VERSION={api_version}",
        "-DATHENA_CEF_BRIDGE_BUILD",
        "-I", str(sdk_dir),
        "-I", str(BRIDGE_SRC),
        f"-L{release_dir}",
        "-Wl,-rpath,$ORIGIN",
    ]
    subprocess.run(
        common + [
            "-shared", "-fPIC", "-fvisibility=hidden",
            "-Wall", "-Wextra", "-Wno-unused-parameter",
            str(BRIDGE_SRC / "cef_bridge_core.cpp"),
            str(BRIDGE_SRC / "cef_bridge_linux.cpp"),
            "-lcef", "-lX11", "-lpthread", "-ldl",
            "-o", str(bridge_out),
        ],
        check=True,
    )
    subprocess.run(
        common + [
            "-Wall", "-Wextra", "-Wno-unused-parameter",
            str(BRIDGE_SRC / "cef_helper_main.cpp"),
            "-lcef", "-lpthread", "-ldl",
            "-o", str(helper_out),
        ],
        check=True,
    )


def find_windows_vcvars(rid: str) -> tuple[str, str]:
    arch = "arm64" if rid.endswith("arm64") else "x64"
    vswhere = Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")) / \
        "Microsoft Visual Studio/Installer/vswhere.exe"
    if vswhere.is_file():
        out = subprocess.check_output(
            [str(vswhere), "-latest", "-products", "*", "-requires",
             "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property", "installationPath"],
            text=True,
        ).strip()
        if out:
            vcvars = Path(out) / "VC/Auxiliary/Build/vcvarsall.bat"
            if vcvars.is_file():
                return str(vcvars), arch
    raise RuntimeError("Visual Studio C++ build tools (cl.exe) are required to build the Windows CEF bridge.")


def build_windows(sdk_dir: Path, build_dir: Path, rid: str, api_version: int) -> None:
    bridge_out = build_dir / "athena_cef_bridge.dll"
    helper_out = build_dir / "athena_cef_helper.exe"
    libcef = sdk_dir / "Release/libcef.lib"
    flags = f'/std:c++20 /O2 /MD /EHsc /DCEF_API_VERSION={api_version} /DATHENA_CEF_BRIDGE_BUILD /DUNICODE /D_UNICODE /DNOMINMAX /DWIN32_LEAN_AND_MEAN /I"{sdk_dir}" /I"{BRIDGE_SRC}"'
    cmd_bridge = (
        f'cl /nologo {flags} /LD "{BRIDGE_SRC / "cef_bridge_core.cpp"}" "{BRIDGE_SRC / "cef_bridge_win.cpp"}" '
        f'/Fe:"{bridge_out}" /link "{libcef}" user32.lib'
    )
    cmd_helper = (
        f'cl /nologo {flags} "{BRIDGE_SRC / "cef_helper_main.cpp"}" '
        f'/Fe:"{helper_out}" /link "{libcef}" /SUBSYSTEM:WINDOWS user32.lib'
    )
    if shutil.which("cl"):
        subprocess.run(cmd_bridge, shell=True, check=True, cwd=str(build_dir))
        subprocess.run(cmd_helper, shell=True, check=True, cwd=str(build_dir))
    else:
        vcvars, arch = find_windows_vcvars(rid)
        batch = build_dir / "build_cef_bridge.cmd"
        batch.write_text(
            "@echo off\n"
            f'call "{vcvars}" {arch}\n'
            "if errorlevel 1 exit /b %errorlevel%\n"
            f"{cmd_bridge}\n"
            "if errorlevel 1 exit /b %errorlevel%\n"
            f"{cmd_helper}\n"
            "if errorlevel 1 exit /b %errorlevel%\n",
            encoding="utf-8",
            newline="\r\n",
        )
        subprocess.run(["cmd", "/c", str(batch)], check=True, cwd=str(build_dir))


def prune_mac_framework_locales(fw_dst: Path) -> None:
    for res_dir in (fw_dst / "Resources", fw_dst / "Versions/A/Resources"):
        if not res_dir.is_dir() or res_dir.is_symlink():
            continue
        for entry in list(res_dir.iterdir()):
            if entry.is_dir() and entry.name.endswith(".lproj") and entry.name not in ALLOWED_MAC_LPROJ:
                shutil.rmtree(entry)


def stage_mac_runtime(sdk_dir: Path, dest: Path, version: str, include_pseudo_bundle: bool) -> None:
    frameworks = dest / "Frameworks"
    frameworks.mkdir(parents=True, exist_ok=True)
    fw_src = sdk_dir / "Release/Chromium Embedded Framework.framework"
    fw_dst = frameworks / "Chromium Embedded Framework.framework"
    if fw_dst.exists():
        shutil.rmtree(fw_dst)
    shutil.copytree(fw_src, fw_dst, symlinks=True)
    prune_mac_framework_locales(fw_dst)

    if shutil.which("codesign"):
        libs_dir = fw_dst / "Libraries"
        if libs_dir.is_dir():
            for dylib in libs_dir.glob("*.dylib"):
                subprocess.run(["codesign", "--force", "--sign", "-", str(dylib)], check=False)
        subprocess.run(["codesign", "--force", "--sign", "-", str(fw_dst)], check=True)

    if include_pseudo_bundle:
        # Pseudo-bundle Info.plist so loose `dotnet run` passes CEF's main_bundle_path and
        # CFBundleIdentifier checks cleanly (prevents empty bundle ID in MachPortRendezvous).
        pseudo_contents = dest / "Contents"
        pseudo_contents.mkdir(parents=True, exist_ok=True)
        pseudo_plist = f"""<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
\t<key>CFBundleDevelopmentRegion</key>
\t<string>en</string>
\t<key>CFBundleDisplayName</key>
\t<string>Athena</string>
\t<key>CFBundleExecutable</key>
\t<string>Athena.UI</string>
\t<key>CFBundleIdentifier</key>
\t<string>com.athena.ai</string>
\t<key>CFBundleInfoDictionaryVersion</key>
\t<string>6.0</string>
\t<key>CFBundleName</key>
\t<string>Athena</string>
\t<key>CFBundlePackageType</key>
\t<string>APPL</string>
\t<key>CFBundleShortVersionString</key>
\t<string>{version}</string>
\t<key>CFBundleVersion</key>
\t<string>{version}</string>
\t<key>NSBluetoothAlwaysUsageDescription</key>
\t<string>Athena uses Bluetooth in its built-in browser for passkeys, security keys, and web pages that request Bluetooth device access.</string>
\t<key>NSBluetoothPeripheralUsageDescription</key>
\t<string>Athena uses Bluetooth in its built-in browser for passkeys, security keys, and web pages that request Bluetooth device access.</string>
\t<key>NSCameraUsageDescription</key>
\t<string>Athena uses the camera when a web page in the built-in browser requests camera access.</string>
\t<key>NSMicrophoneUsageDescription</key>
\t<string>Athena uses the microphone when a web page in the built-in browser requests microphone access.</string>
\t<key>NSLocationUsageDescription</key>
\t<string>Athena uses your location when a web page in the built-in browser requests location access.</string>
\t<key>NSLocalNetworkUsageDescription</key>
\t<string>Athena accesses the local network when connecting to local services or when a web page in the built-in browser requests local network access.</string>
</dict>
</plist>
"""
        (pseudo_contents / "Info.plist").write_text(pseudo_plist, encoding="utf-8")
        fw_link = pseudo_contents / "Frameworks"
        if fw_link.is_symlink() or fw_link.exists():
            fw_link.unlink() if fw_link.is_symlink() else shutil.rmtree(fw_link)
        os.symlink("../Frameworks", fw_link)


def stage_mac_bridge(build_dir: Path, dest: Path, version: str) -> None:
    frameworks = dest / "Frameworks"
    frameworks.mkdir(parents=True, exist_ok=True)
    shutil.copy2(build_dir / "libathena_cef_bridge.dylib", dest / "libathena_cef_bridge.dylib")

    for name, bundle_id in MAC_HELPERS:
        app_dir = frameworks / f"{name}.app"
        if app_dir.exists():
            shutil.rmtree(app_dir)
        macos_dir = app_dir / "Contents/MacOS"
        macos_dir.mkdir(parents=True, exist_ok=True)
        exe_dst = macos_dir / name
        shutil.copy2(build_dir / "athena_cef_helper", exe_dst)
        exe_dst.chmod(0o755)
        write_helper_plist(app_dir, name, bundle_id, version)
        subprocess.run(["codesign", "--force", "--sign", "-", str(app_dir)], check=True)

    subprocess.run(["codesign", "--force", "--sign", "-", str(dest / "libathena_cef_bridge.dylib")], check=True)


def strip_linux_runtime_binaries(dest: Path) -> None:
    strip_bin = shutil.which("strip")
    if not strip_bin:
        print("Warning: 'strip' not found on PATH; Linux CEF binaries remain unstripped.", flush=True)
        return
    saved_total = 0
    for name in LINUX_STRIP_TARGETS:
        target = dest / name
        if not target.is_file() or target.is_symlink():
            continue
        before = target.stat().st_size
        subprocess.run([strip_bin, "--strip-unneeded", str(target)], check=True)
        after = target.stat().st_size
        if before > after:
            saved_total += before - after
            print(
                f"Stripped {name}: {before / (1024 * 1024):.1f} MiB -> {after / (1024 * 1024):.1f} MiB",
                flush=True,
            )
    if saved_total > 0:
        print(f"Total Linux CEF debug symbol reduction: {saved_total / (1024 * 1024):.1f} MiB", flush=True)


def stage_flat_runtime(sdk_dir: Path, dest: Path, rid: str) -> None:
    release_dir = sdk_dir / "Release"
    resources_dir = sdk_dir / "Resources"
    for src_dir in (release_dir, resources_dir):
        if not src_dir.is_dir():
            continue
        for item in src_dir.iterdir():
            if item.suffix in (".lib", ".pdb", ".exp"):
                continue
            target = dest / item.name
            if item.is_dir():
                if target.exists():
                    shutil.rmtree(target)
                if item.name.lower() == "locales":
                    target.mkdir(parents=True, exist_ok=True)
                    for pak in item.iterdir():
                        if pak.is_file() and pak.suffix == ".pak" and pak.stem in ALLOWED_LOCALES:
                            shutil.copy2(pak, target / pak.name)
                else:
                    shutil.copytree(item, target, symlinks=True)
            else:
                shutil.copy2(item, target)
    if rid.startswith("linux-"):
        strip_linux_runtime_binaries(dest)


def stage_flat_bridge(build_dir: Path, dest: Path, rid: str) -> None:
    dest.mkdir(parents=True, exist_ok=True)
    if rid.startswith("win-"):
        shutil.copy2(build_dir / "athena_cef_bridge.dll", dest / "athena_cef_bridge.dll")
        shutil.copy2(build_dir / "athena_cef_helper.exe", dest / "athena_cef_helper.exe")
    else:
        shutil.copy2(build_dir / "libathena_cef_bridge.so", dest / "libathena_cef_bridge.so")
        helper = dest / "athena_cef_helper"
        shutil.copy2(build_dir / "athena_cef_helper", helper)
        helper.chmod(0o755)


def main() -> None:
    parser = argparse.ArgumentParser(description="Stage pinned CEF browser runtime and native C ABI bridge.")
    parser.add_argument("rid", help="Target RID (e.g. linux-x64, osx-arm64, win-x64)")
    parser.add_argument("output_dir", help="Target output directory (BrowserRuntime/ is created inside)")
    parser.add_argument(
        "--bridge-output",
        dest="bridge_output",
        default=None,
        help="Optional separate directory for compiled CefBridge binaries (decouples app updates from CEF runtime).",
    )
    args = parser.parse_args()

    rid = args.rid
    output = Path(args.output_dir).resolve()
    bridge_dest = Path(args.bridge_output).resolve() if args.bridge_output else None

    manifest = json.loads(MANIFEST_PATH.read_text(encoding="utf-8"))
    if rid not in manifest["packages"]:
        raise RuntimeError(f"Unsupported browser runtime RID: {rid}")
    package = manifest["packages"][rid]
    version = manifest["version"]
    api_version = int(manifest["apiVersion"])

    current_host = host_rid()
    if rid.split("-")[0] != current_host.split("-")[0]:
        raise RuntimeError(
            f"Native CEF bridge for {rid} must be built on a matching OS host (current host: {current_host})."
        )

    sdk_stamp = runtime_sdk_stamp(rid, version, package)
    bridge_digest = bridge_sources_digest(rid, version)
    dest = output / "BrowserRuntime"
    stamp = dest / ".cef-stamp"

    if bridge_dest is None:
        bridge_stamp = dest / ".bridge-stamp"
        if (
            stamp.is_file()
            and stamp.read_text(encoding="utf-8").strip() == sdk_stamp
            and bridge_stamp.is_file()
            and bridge_stamp.read_text(encoding="utf-8").strip() == bridge_digest
            and is_staged_complete(dest, rid)
        ):
            print(f"Bundled CEF {version} ({rid}) is up to date")
            return
    else:
        bridge_stamp = bridge_dest / ".bridge-stamp"
        if (
            stamp.is_file()
            and stamp.read_text(encoding="utf-8").strip() == sdk_stamp
            and is_runtime_sdk_staged_complete(dest, rid)
            and bridge_stamp.is_file()
            and bridge_stamp.read_text(encoding="utf-8").strip() == bridge_digest
            and is_bridge_staged_complete(bridge_dest, rid)
        ):
            print(f"Bundled CEF {version} ({rid}) and CefBridge are up to date")
            return

    cache = Path(os.environ.get("ATHENA_BROWSER_BUILD_CACHE", ROOT / "obj/cef-runtime"))
    sdk_dir = ensure_cef_sdk(rid, version, package, cache)

    build_dir = cache / f"bridge-{rid}-{bridge_digest[:12]}"
    bridge_done = build_dir / ".built"
    if not is_bridge_complete(build_dir, rid, bridge_digest):
        build_dir.mkdir(parents=True, exist_ok=True)
        print(f"Compiling native CEF C ABI bridge for {rid} ...", flush=True)
        if rid.startswith("osx-"):
            build_mac(sdk_dir, build_dir, rid, api_version, version)
        elif rid.startswith("win-"):
            build_windows(sdk_dir, build_dir, rid, api_version)
        else:
            build_linux(sdk_dir, build_dir, api_version)
        bridge_done.write_text(bridge_digest, encoding="utf-8")

    output.mkdir(parents=True, exist_ok=True)
    staging = Path(tempfile.mkdtemp(dir=output, prefix=".cef-stage-"))
    try:
        if rid.startswith("osx-"):
            stage_mac_runtime(sdk_dir, staging, version, include_pseudo_bundle=(bridge_dest is None))
            if bridge_dest is None:
                stage_mac_bridge(build_dir, staging, version)
        else:
            stage_flat_runtime(sdk_dir, staging, rid)
            if bridge_dest is None:
                stage_flat_bridge(build_dir, staging, rid)
        shutil.copy2(sdk_dir / "LICENSE.txt", staging / "CEF-LICENSE.txt")
        (staging / ".cef-stamp").write_text(sdk_stamp, encoding="utf-8")
        if bridge_dest is None:
            (staging / ".bridge-stamp").write_text(bridge_digest, encoding="utf-8")
            if not is_staged_complete(staging, rid):
                raise RuntimeError(f"Staged CEF runtime at {staging} failed integrity verification for {rid}.")
        else:
            if not is_runtime_sdk_staged_complete(staging, rid):
                raise RuntimeError(f"Staged CEF SDK runtime at {staging} failed integrity verification for {rid}.")
        if dest.exists():
            shutil.rmtree(dest)
        os.replace(staging, dest)
    finally:
        shutil.rmtree(staging, ignore_errors=True)

    if bridge_dest is not None:
        bridge_dest.parent.mkdir(parents=True, exist_ok=True)
        b_staging = Path(tempfile.mkdtemp(dir=bridge_dest.parent, prefix=".cef-bridge-stage-"))
        try:
            if rid.startswith("osx-"):
                stage_mac_bridge(build_dir, b_staging, version)
            else:
                stage_flat_bridge(build_dir, b_staging, rid)
            (b_staging / ".bridge-stamp").write_text(bridge_digest, encoding="utf-8")
            if not is_bridge_staged_complete(b_staging, rid):
                raise RuntimeError(f"Staged CefBridge at {b_staging} failed integrity verification for {rid}.")
            if bridge_dest.exists():
                shutil.rmtree(bridge_dest)
            os.replace(b_staging, bridge_dest)
        finally:
            shutil.rmtree(b_staging, ignore_errors=True)
        print(f"Bundled CEF {version} ({rid}) -> {dest} (bridge -> {bridge_dest})")
    else:
        print(f"Bundled CEF {version} ({rid}) -> {dest}")


if __name__ == "__main__":
    main()
