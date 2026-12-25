#!/usr/bin/env bash
set -euo pipefail

usage() {
  cat <<'EOF'
Usage:
  ./release.sh <version-or-tag> [options]

Examples:
  ./release.sh 1.2.3
  ./release.sh v1.2.3 --platforms osx-arm64,win-x64,linux-x64
  ./release.sh 1.2.3 --upload --generate-notes
  ./release.sh 1.2.3 --dmg --upload --generate-notes

Options:
  --platforms <list>   Comma-separated RIDs. Default: osx-arm64,win-x64,linux-x64
  --repo <owner/name>  GitHub repo slug. Default: mehaifeng/AthenaAgent
  --output-dir <dir>   Output directory. Default: artifacts/releases/<tag>
  --upload             Create and upload a GitHub Release with gh
  --draft              Create the GitHub Release as a draft
  --prerelease         Mark the GitHub Release as a prerelease
  --notes-file <file>  Use a release notes file for gh release create
  --generate-notes     Let GitHub auto-generate release notes
  --dmg                Create DMG for macOS platforms (macOS only, requires hdiutil)
  --skip-upload        Build artifacts but do not call gh release create
  -h, --help           Show this help text
EOF
}

die() {
  echo "Error: $*" >&2
  exit 1
}

require_command() {
  command -v "$1" >/dev/null 2>&1 || die "Missing required command: $1"
}

sha256_file() {
  if command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$1" | awk '{print $1}'
    return
  fi

  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$1" | awk '{print $1}'
    return
  fi

  if command -v openssl >/dev/null 2>&1; then
    openssl dgst -sha256 "$1" | awk '{print $NF}'
    return
  fi

  die "Could not find shasum, sha256sum, or openssl to compute SHA-256."
}

file_size_bytes() {
  wc -c < "$1" | tr -d '[:space:]'
}

browser_runtime_version() {
  python3 -c 'import json, sys; print(json.load(open(sys.argv[1], encoding="utf-8"))["version"])' \
    "$REPO_ROOT/Services/ComputerUse/BrowserRuntime.json"
}

validate_rid() {
  case "$1" in
    osx-x64|osx-arm64|win-x64|win-arm64|linux-x64|linux-arm64)
      ;;
    *)
      die "Unsupported RID: $1"
      ;;
  esac
}

archive_type_for_rid() {
  case "$1" in
    win-*)
      echo "zip"
      ;;
    osx-*|linux-*)
      echo "tar.gz"
      ;;
    *)
      die "Unsupported RID: $1"
      ;;
  esac
}

entry_executable_for_rid() {
  case "$1" in
    win-*)
      echo "Athena.UI.exe"
      ;;
    osx-*|linux-*)
      echo "Athena.UI"
      ;;
    *)
      die "Unsupported RID: $1"
      ;;
  esac
}

updater_executable_for_rid() {
  case "$1" in
    win-*)
      echo "Athena.Updater.exe"
      ;;
    osx-*|linux-*)
      echo "Athena.Updater"
      ;;
    *)
      die "Unsupported RID: $1"
      ;;
  esac
}

publish_project() {
  local project="$1"
  local rid="$2"
  local output_dir="$3"

  dotnet publish "$project" \
    -c Release \
    -r "$rid" \
    --self-contained true \
    -p:Version="$VERSION" \
    -p:InformationalVersion="$VERSION" \
    -p:FileVersion="$VERSION" \
    -p:AssemblyVersion="$VERSION" \
    -p:PublishSingleFile=false \
    -p:UseAppHost=true \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    -p:Deterministic=true \
    -p:ContinuousIntegrationBuild=true \
    -p:PathMap="$REPO_ROOT=/src/" \
    -o "$output_dir"

  # Strip stray .pdb files copied from native NuGet packages (e.g. SkiaSharp/HarfBuzzSharp).
  find "$output_dir" -type f -name '*.pdb' -delete
}

publish_updater() {
  local project="$1"
  local rid="$2"
  local output_dir="$3"

  # Keep Athena.Updater's fixed version from Athena.Updater.csproj so unchanged updater binaries
  # stay bit-for-bit identical across app releases (0 B downloaded during file-level delta updates).
  dotnet publish "$project" \
    -c Release \
    -r "$rid" \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:PublishTrimmed=true \
    -p:TrimMode=full \
    -p:InvariantGlobalization=true \
    -p:UseAppHost=true \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    -p:Deterministic=true \
    -p:ContinuousIntegrationBuild=true \
    -p:PathMap="$REPO_ROOT=/src/" \
    -o "$output_dir"

  find "$output_dir" -type f -name '*.pdb' -delete
}

# A Linux tarball with no launcher leaves the application list showing the
# generic application-x-executable placeholder while the dock shows the owl
# from Window.Icon (_NET_WM_ICON). Ship the script that writes both halves of
# the link — Icon= and StartupWMClass — next to the binary it points at.
package_desktop_integration() {
  local package_dir="$1"

  cp "$REPO_ROOT/Scripts/linux/install.sh" "$package_dir/install.sh"
  chmod +x "$package_dir/install.sh"

  mkdir -p "$package_dir/icons"
  if command -v magick >/dev/null 2>&1; then
    magick "$REPO_ROOT/Assets/AthenaAgent.png" -background none -resize 512x512 -strip \
      "$package_dir/icons/athena.png"
  elif command -v convert >/dev/null 2>&1; then
    convert "$REPO_ROOT/Assets/AthenaAgent.png" -background none -resize 512x512 -strip \
      "$package_dir/icons/athena.png"
  elif python3 -c '
import sys
from PIL import Image
with Image.open(sys.argv[1]) as img:
    img.convert("RGBA").resize((512, 512), Image.Resampling.LANCZOS).save(sys.argv[2], format="PNG", optimize=True, compress_level=9)
' "$REPO_ROOT/Assets/AthenaAgent.png" "$package_dir/icons/athena.png" 2>/dev/null; then
    :
  elif [ -f "$REPO_ROOT/Assets/AthenaAgent-256.png" ]; then
    cp "$REPO_ROOT/Assets/AthenaAgent-256.png" "$package_dir/icons/athena.png"
  else
    cp "$REPO_ROOT/Assets/AthenaAgent.png" "$package_dir/icons/athena.png"
  fi
}

archive_package() {
  local rid="$1"
  local package_dir="$2"
  local archive_path="$3"
  local archive_type

  archive_type="$(archive_type_for_rid "$rid")"
  rm -f "$archive_path"

  if [ "$archive_type" = "zip" ]; then
    require_command zip
    (
      cd "$package_dir"
      zip -qr "$archive_path" .
    )
    return
  fi

  require_command tar
  (
    cd "$package_dir"
    # Exclude the bare "./" root entry. Some .NET runtimes ship a
    # System.Formats.Tar bug where TarEntry.FilePathEscapesDirectory does
    # `Substring(destDir.Length)` on the root entry and throws
    # ArgumentOutOfRangeException ("startIndex cannot be larger than length"),
    # which breaks the in-app updater on extraction. Listing top-level entries
    # with `find -mindepth 1 -maxdepth 1` keeps the full tree (tar recurses into
    # the listed directories) but never writes the "./" record.
    find . -mindepth 1 -maxdepth 1 -print0 | tar -czf "$archive_path" --null -T -
  )
}

archive_runtime_only_package() {
  local rid="$1"
  local package_dir="$2"
  local archive_path="$3"
  local archive_type

  [ -d "$package_dir/BrowserRuntime" ] || die "Missing BrowserRuntime directory in $package_dir"
  archive_type="$(archive_type_for_rid "$rid")"
  rm -f "$archive_path"
  python3 "$REPO_ROOT/Scripts/build-update-index.py" pack-runtime \
    "$package_dir/BrowserRuntime" "$archive_path" --type "$archive_type"
}

generate_icns() {
  # Generate Athena.icns from Athena.ico (or a square PNG) when a pre-built
  # .icns is not available. The result is cached in Assets/ so subsequent
  # runs skip the conversion.
  local icns_path="$REPO_ROOT/Assets/Athena.icns"
  [ -f "$icns_path" ] && return 0

  local src=""
  if [ -f "$REPO_ROOT/Assets/Athena.ico" ]; then
    src="$REPO_ROOT/Assets/Athena.ico"
  elif [ -f "$REPO_ROOT/Assets/Athena.png" ]; then
    src="$REPO_ROOT/Assets/Athena.png"
  else
    echo "Warning: No Athena.ico or Athena.png found — app will have no icon"
    return 1
  fi

  require_command sips
  require_command iconutil

  local iconset
  iconset="$(mktemp -d)/Athena.iconset"
  mkdir -p "$iconset"

  echo "Generating Athena.icns from $(basename "$src")"

  local size
  for size in 16 32 128 256 512; do
    sips -s format png -z "$size" "$size" "$src" --out "$iconset/icon_${size}x${size}.png" >/dev/null 2>&1
    local double=$((size * 2))
    sips -s format png -z "$double" "$double" "$src" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null 2>&1
  done

  iconutil -c icns "$iconset" -o "$icns_path"
  rm -rf "$(dirname "$iconset")"

  echo "Created Assets/Athena.icns"
}

create_app_bundle() {
  local package_dir="$1"
  local app_bundle="$2"
  local version="$3"

  mkdir -p "$app_bundle/Contents/MacOS"
  mkdir -p "$app_bundle/Contents/Resources"
  mkdir -p "$app_bundle/Contents/Frameworks"

  cp -R "$package_dir"/. "$app_bundle/Contents/MacOS/"

  # Move CEF Framework & 4 LSUIElement Helper .app bundles to the canonical
  # macOS Contents/Frameworks/ location so Chromium finds them cleanly and
  # never spawns a second Dock icon.
  if [ -d "$app_bundle/Contents/MacOS/BrowserRuntime/Frameworks" ]; then
    cp -R "$app_bundle/Contents/MacOS/BrowserRuntime/Frameworks"/. "$app_bundle/Contents/Frameworks/"
    rm -rf "$app_bundle/Contents/MacOS/BrowserRuntime/Frameworks"
    rm -rf "$app_bundle/Contents/MacOS/BrowserRuntime/Contents"
  fi

  # Built-in Skills may contain standalone .NET project directories whose dotted
  # names (for example MiniMaxAIDocx.Cli) are mistaken by codesign for
  # nested bundles when they live under Contents/MacOS. Keep them as sealed data
  # in Resources and expose the path expected by Athena through an internal symlink.
  if [ -d "$app_bundle/Contents/MacOS/AthenaData/Skills" ]; then
    mkdir -p "$app_bundle/Contents/Resources/AthenaData"
    mv "$app_bundle/Contents/MacOS/AthenaData/Skills" \
      "$app_bundle/Contents/Resources/AthenaData/Skills"
    ln -s ../../Resources/AthenaData/Skills \
      "$app_bundle/Contents/MacOS/AthenaData/Skills"
  fi

  # Generate Info.plist from csproj CFBundle properties
  cat > "$app_bundle/Contents/Info.plist" << PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>CFBundleExecutable</key>
	<string>Athena.UI</string>
	<key>CFBundleIdentifier</key>
	<string>com.athena.ai</string>
	<key>CFBundleName</key>
	<string>Athena</string>
	<key>CFBundleDisplayName</key>
	<string>Athena</string>
	<key>CFBundleIconFile</key>
	<string>Athena</string>
	<key>CFBundleVersion</key>
	<string>${version}</string>
	<key>CFBundleShortVersionString</key>
	<string>${version}</string>
	<key>CFBundlePackageType</key>
	<string>APPL</string>
	<key>CFBundleSignature</key>
	<string>????</string>
	<key>NSHighResolutionCapable</key>
	<true/>
	<key>NSBluetoothAlwaysUsageDescription</key>
	<string>Athena uses Bluetooth in its built-in browser for passkeys, security keys, and web pages that request Bluetooth device access.</string>
	<key>NSBluetoothPeripheralUsageDescription</key>
	<string>Athena uses Bluetooth in its built-in browser for passkeys, security keys, and web pages that request Bluetooth device access.</string>
	<key>NSCameraUsageDescription</key>
	<string>Athena uses the camera when a web page in the built-in browser requests camera access.</string>
	<key>NSMicrophoneUsageDescription</key>
	<string>Athena uses the microphone when a web page in the built-in browser requests microphone access.</string>
	<key>NSLocationUsageDescription</key>
	<string>Athena uses your location when a web page in the built-in browser requests location access.</string>
	<key>NSLocalNetworkUsageDescription</key>
	<string>Athena accesses the local network when connecting to local services or when a web page in the built-in browser requests local network access.</string>
</dict>
</plist>
PLIST

  # Copy icon — generate from .ico on the fly if .icns is missing
  if [ -f "$REPO_ROOT/Assets/Athena.icns" ]; then
    cp "$REPO_ROOT/Assets/Athena.icns" "$app_bundle/Contents/Resources/"
  else
    generate_icns && cp "$REPO_ROOT/Assets/Athena.icns" "$app_bundle/Contents/Resources/" 2>/dev/null || true
  fi

  # Inside-out ad-hoc signing: sign nested CEF framework, helper .app bundles,
  # and native dylibs before signing the outer Athena.app bundle. Avoid --deep
  # over CEF because it can break nested Chromium framework code directories.
  if command -v codesign >/dev/null 2>&1; then
    local cef_fw="$app_bundle/Contents/Frameworks/Chromium Embedded Framework.framework"
    if [ -d "$cef_fw" ]; then
      find "$cef_fw/Libraries" -maxdepth 1 -name '*.dylib' -exec codesign --force --sign - {} \; 2>/dev/null || true
      codesign --force --sign - "$cef_fw" || die "ad-hoc codesign of CEF framework failed"
    fi
    local helper_app
    for helper_app in "$app_bundle/Contents/Frameworks"/Athena\ Helper*.app; do
      [ -d "$helper_app" ] || continue
      codesign --force --sign - "$helper_app" || die "ad-hoc codesign of $helper_app failed"
    done
    # Apple's bundle signing rules treat every regular file under Contents/MacOS/
    # (including .dll, .pdb, .json, .dylib, updater/*) as a nested code object.
    # Sign them inside-out (without following symlinks such as AthenaData/Skills
    # and without running --deep over CEF.framework) before sealing Athena.app.
    # Strip existing .dylib signatures before ad-hoc re-signing: codesign validates
    # the signature it replaces and aborts on .NET 10.0.16 osx-arm64 libclrgc.dylib
    # ("timestamps differ by 182 seconds - check your system clock").
    find "$app_bundle/Contents/MacOS" -type f -name '*.dylib' \
      -exec codesign --remove-signature {} \; 2>/dev/null || true
    find "$app_bundle/Contents/MacOS" -type f \
      ! -path "$app_bundle/Contents/MacOS/Athena.UI" \
      -exec codesign --force --sign - {} + || \
      die "ad-hoc codesign of Contents/MacOS subcomponents failed"
    codesign --force --sign - "$app_bundle" || \
      die "ad-hoc codesign of $app_bundle failed"
  fi
}
create_dmg() {
  local rid="$1"
  local package_dir="$2"
  local dmg_path="$3"
  local version="$4"

  require_command hdiutil

  local dmg_staging="${package_dir}.dmg_staging"
  rm -rf "$dmg_staging"
  mkdir -p "$dmg_staging"

  # Wrap flat publish output into a proper .app bundle
  create_app_bundle "$package_dir" "$dmg_staging/Athena.app" "$version"

  # Symlink to /Applications for drag-to-install UX
  ln -s /Applications "$dmg_staging/Applications"

  rm -f "$dmg_path"
  hdiutil create -volname "Athena" \
    -srcfolder "$dmg_staging" \
    -ov -format UDZO \
    "$dmg_path"

  rm -rf "$dmg_staging"
}

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$SCRIPT_DIR"
DEFAULT_REPO="mehaifeng/AthenaAgent"
DEFAULT_PLATFORMS="osx-arm64,win-x64,linux-x64"

REPO="$DEFAULT_REPO"
PLATFORMS_CSV="$DEFAULT_PLATFORMS"
OUTPUT_DIR=""
UPLOAD=0
SKIP_UPLOAD=0
DRAFT=0
PRERELEASE=0
GENERATE_NOTES=0
NOTES_FILE=""
DMG=0
VERSION_INPUT=""

while [ "$#" -gt 0 ]; do
  case "$1" in
    -h|--help)
      usage
      exit 0
      ;;
    --platforms)
      [ "$#" -ge 2 ] || die "--platforms requires a value"
      PLATFORMS_CSV="$2"
      shift 2
      ;;
    --repo)
      [ "$#" -ge 2 ] || die "--repo requires a value"
      REPO="$2"
      shift 2
      ;;
    --output-dir)
      [ "$#" -ge 2 ] || die "--output-dir requires a value"
      OUTPUT_DIR="$2"
      shift 2
      ;;
    --upload)
      UPLOAD=1
      shift
      ;;
    --draft)
      DRAFT=1
      shift
      ;;
    --prerelease)
      PRERELEASE=1
      shift
      ;;
    --notes-file)
      [ "$#" -ge 2 ] || die "--notes-file requires a value"
      NOTES_FILE="$2"
      shift 2
      ;;
    --generate-notes)
      GENERATE_NOTES=1
      shift
      ;;
    --dmg)
      DMG=1
      shift
      ;;
    --skip-upload)
      SKIP_UPLOAD=1
      shift
      ;;
    -*)
      die "Unknown option: $1"
      ;;
    *)
      if [ -n "$VERSION_INPUT" ]; then
        die "Unexpected extra argument: $1"
      fi
      VERSION_INPUT="$1"
      shift
      ;;
  esac
done

[ -n "$VERSION_INPUT" ] || {
  usage
  exit 1
}

require_command dotnet

RAW_TAG="$VERSION_INPUT"
VERSION="${VERSION_INPUT#v}"
[ -n "$VERSION" ] || die "Version cannot be empty"
TAG="$RAW_TAG"

if [ -z "$OUTPUT_DIR" ]; then
  OUTPUT_DIR="$REPO_ROOT/artifacts/releases/$TAG"
fi

if [ -n "$NOTES_FILE" ] && [ "$GENERATE_NOTES" -eq 1 ]; then
  die "--notes-file and --generate-notes cannot be used together"
fi

if [ -n "$NOTES_FILE" ] && [ ! -f "$NOTES_FILE" ]; then
  die "Notes file does not exist: $NOTES_FILE"
fi

if [ "$UPLOAD" -eq 1 ] && [ "$SKIP_UPLOAD" -eq 0 ]; then
  require_command gh
fi

if [ "$DMG" -eq 1 ]; then
  case "$(uname -s)" in
    Darwin) ;;
    *)
      die "--dmg requires macOS (hdiutil is only available on Darwin)"
      ;;
  esac
fi

ORIGINAL_IFS="$IFS"
IFS=','
read -r -a PLATFORMS <<<"$PLATFORMS_CSV"
IFS="$ORIGINAL_IFS"

[ "${#PLATFORMS[@]}" -gt 0 ] || die "No platforms specified"

for rid in "${PLATFORMS[@]}"; do
  [ -n "$rid" ] || die "Empty RID in --platforms"
  validate_rid "$rid"
done

# The desktop app consumes the independently packed local PTC prototype.
# Generate its feed before publish restores; this never publishes NuGet packages.
bash "$REPO_ROOT/Libraries/Ptc/scripts/build-local-feed.sh"

mkdir -p "$OUTPUT_DIR"
OUTPUT_DIR="$(cd "$OUTPUT_DIR" && pwd)"

MANIFEST_PATH="$OUTPUT_DIR/update-manifest.json"
PUBLISHED_AT="$(date -u +"%Y-%m-%dT%H:%M:%SZ")"
python3 - "$MANIFEST_PATH" "$VERSION" "$TAG" "$PUBLISHED_AT" "https://github.com/$REPO/releases/tag/$TAG" <<'PY'
import json, pathlib, sys
manifest_path, version, tag, published_at, notes_url = sys.argv[1:6]
data = {
    "schemaVersion": 2,
    "version": version,
    "tag": tag,
    "publishedAt": published_at,
    "releaseNotes": "",
    "releaseNotesUrl": notes_url,
    "preservePaths": ["AthenaData"],
    "packages": {},
    "installers": {},
}
pathlib.Path(manifest_path).write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
PY

ASSET_PATHS=()
CEF_VERSION="$(browser_runtime_version)"

echo "Releasing Athena $TAG"
echo "Repo: $REPO"
echo "Platforms: ${PLATFORMS[*]}"
echo "Output: $OUTPUT_DIR"
if [ "$DMG" -eq 1 ]; then
  echo "DMG: yes (macOS only)"
fi

for rid in "${PLATFORMS[@]}"; do
  platform_root="$OUTPUT_DIR/$rid"
  app_dir="$platform_root/app"
  updater_dir="$platform_root/updater"
  package_dir="$platform_root/package"
  full_dir="$platform_root/full"
  archive_type="$(archive_type_for_rid "$rid")"
  archive_name="Athena-$rid.$archive_type"
  archive_path="$OUTPUT_DIR/$archive_name"
  app_archive_name="Athena-app-$rid.zip"
  app_archive_path="$OUTPUT_DIR/$app_archive_name"
  app_index_name="Athena-app-$rid.index.json.gz"
  app_index_path="$OUTPUT_DIR/$app_index_name"
  runtime_archive_name="Athena-runtime-$rid.$archive_type"
  runtime_archive_path="$OUTPUT_DIR/$runtime_archive_name"
  entry_executable="$(entry_executable_for_rid "$rid")"
  updater_executable="$(updater_executable_for_rid "$rid")"

  rm -rf "$platform_root"
  mkdir -p "$app_dir" "$updater_dir" "$package_dir" "$full_dir"

  echo
  echo "Publishing $rid"
  publish_project "$REPO_ROOT/Athena.UI.csproj" "$rid" "$app_dir"
  publish_updater "$REPO_ROOT/Athena.Updater/Athena.Updater.csproj" "$rid" "$updater_dir"

  cp -R "$app_dir"/. "$package_dir"/
  mkdir -p "$package_dir/updater"
  cp -R "$updater_dir"/. "$package_dir/updater"/
  require_command python3
  python3 "$REPO_ROOT/Scripts/stage-browser-runtime.py" "$rid" "$package_dir" --bridge-output "$package_dir/CefBridge"

  [ -f "$package_dir/$entry_executable" ] || die "Missing entry executable for $rid: $entry_executable"
  [ -f "$package_dir/updater/$updater_executable" ] || die "Missing updater executable for $rid: $updater_executable"
  [ -f "$package_dir/BrowserRuntime/.cef-stamp" ] || die "Missing BrowserRuntime/.cef-stamp for $rid"
  [ -f "$package_dir/CefBridge/.bridge-stamp" ] || die "Missing CefBridge/.bridge-stamp for $rid"
  cef_stamp="$(tr -d '[:space:]' < "$package_dir/BrowserRuntime/.cef-stamp")"

  case "$rid" in
    win-*)
      ;;
    *)
      chmod +x "$package_dir/$entry_executable" "$package_dir/updater/$updater_executable"
      if [ -f "$package_dir/CefBridge/athena_cef_helper" ]; then
        chmod +x "$package_dir/CefBridge/athena_cef_helper"
      fi
      ;;
  esac

  case "$rid" in
    linux-*) package_desktop_integration "$package_dir" ;;
  esac

  # Assemble merged layout for first-time install full archive & macOS DMG:
  # overlay CefBridge into BrowserRuntime/ (and macOS BrowserRuntime/Frameworks/) without leaving a separate CefBridge dir.
  cp -RP "$package_dir"/. "$full_dir"/
  rm -rf "$full_dir/CefBridge"
  cp -RP "$package_dir/CefBridge"/. "$full_dir/BrowserRuntime"/

  # --- Full archive (backward compat for <=1.11.0 updaters + Linux first-install) ---
  archive_package "$rid" "$full_dir" "$archive_path"
  sha256="$(sha256_file "$archive_path")"
  full_size="$(file_size_bytes "$archive_path")"
  asset_url="https://github.com/$REPO/releases/download/$TAG/$archive_name"
  ASSET_PATHS+=("$archive_path")

  # --- Split incremental app zip (includes CefBridge/, excludes BrowserRuntime/) + HTTP Range file index ---
  python3 "$REPO_ROOT/Scripts/build-update-index.py" pack \
    "$package_dir" "$app_archive_path" "$app_index_path" --exclude BrowserRuntime
  app_sha256="$(sha256_file "$app_archive_path")"
  app_size="$(file_size_bytes "$app_archive_path")"
  app_index_sha256="$(sha256_file "$app_index_path")"
  app_index_size="$(file_size_bytes "$app_index_path")"
  ASSET_PATHS+=("$app_archive_path" "$app_index_path")

  # --- Pure upstream BrowserRuntime archive (never invalidated by CefBridge edits) ---
  archive_runtime_only_package "$rid" "$package_dir" "$runtime_archive_path"
  runtime_sha256="$(sha256_file "$runtime_archive_path")"
  runtime_size="$(file_size_bytes "$runtime_archive_path")"
  ASSET_PATHS+=("$runtime_archive_path")

  echo "Created $archive_name ($full_size bytes, sha256 $sha256)"
  echo "Created $app_archive_name ($app_size bytes, sha256 $app_sha256)"
  echo "Created $app_index_name ($app_index_size bytes, sha256 $app_index_sha256)"
  echo "Created $runtime_archive_name ($runtime_size bytes, sha256 $runtime_sha256, stamp ${cef_stamp:0:12})"

  installer_name=""
  installer_sha256=""
  installer_size="0"

  # --- DMG (optional, macOS only, for first-time install) ---
  if [ "$DMG" -eq 1 ]; then
    case "$rid" in
      osx-*)
        dmg_name="Athena-$VERSION-$rid.dmg"
        dmg_path="$OUTPUT_DIR/$dmg_name"
        create_dmg "$rid" "$full_dir" "$dmg_path" "$VERSION"
        ASSET_PATHS+=("$dmg_path")
        installer_name="$dmg_name"
        installer_sha256="$(sha256_file "$dmg_path")"
        installer_size="$(file_size_bytes "$dmg_path")"
        echo "Created $dmg_name ($installer_size bytes, sha256 $installer_sha256)"
        ;;
      *)
        echo "Skipping DMG for $rid (not macOS)"
        ;;
    esac
  fi

  case "$rid" in
    linux-*)
      installer_name="$archive_name"
      installer_sha256="$sha256"
      installer_size="$full_size"
      ;;
  esac

  python3 - "$MANIFEST_PATH" "$rid" \
    "$asset_url" "$sha256" "$full_size" "$archive_type" "$entry_executable" \
    "$app_archive_name" "$app_sha256" "$app_size" \
    "$app_index_name" "$app_index_sha256" "$app_index_size" \
    "$CEF_VERSION" "$cef_stamp" "$runtime_archive_name" "$runtime_sha256" "$runtime_size" \
    "$installer_name" "$installer_sha256" "$installer_size" <<'PY'
import json, pathlib, sys
(
    manifest_path, rid,
    full_url, full_sha, full_size, archive_type, entry_exe,
    app_name, app_sha, app_size,
    idx_name, idx_sha, idx_size,
    cef_ver, cef_stamp, rt_name, rt_sha, rt_size,
    inst_name, inst_sha, inst_size,
) = sys.argv[1:22]
p = pathlib.Path(manifest_path)
data = json.loads(p.read_text(encoding="utf-8"))
data["packages"][rid] = {
    "url": full_url,
    "sha256": full_sha,
    "size": int(full_size),
    "archiveType": archive_type,
    "entryExecutable": entry_exe,
    "app": {
        "url": app_name,
        "sha256": app_sha,
        "size": int(app_size),
        "archiveType": "zip",
    },
    "appIndex": {
        "url": idx_name,
        "sha256": idx_sha,
        "size": int(idx_size),
    },
    "runtime": {
        "version": cef_ver,
        "stamp": cef_stamp,
        "url": rt_name,
        "sha256": rt_sha,
        "size": int(rt_size),
        "archiveType": archive_type,
    },
}
if inst_name:
    data["installers"][rid] = {
        "fileName": inst_name,
        "url": inst_name,
        "sha256": inst_sha,
        "size": int(inst_size),
    }
p.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
PY
done

echo
echo "Generated manifest: $MANIFEST_PATH"

if [ "$UPLOAD" -eq 1 ] && [ "$SKIP_UPLOAD" -eq 0 ]; then
  if gh release view "$TAG" --repo "$REPO" >/dev/null 2>&1; then
    echo
    echo "Updating existing GitHub Release $TAG"
    gh release upload "$TAG" \
      --repo "$REPO" \
      --clobber \
      "${ASSET_PATHS[@]}" \
      "$MANIFEST_PATH"
  else
    GH_ARGS=(release create "$TAG" --repo "$REPO" --title "$TAG")

    if [ -n "$NOTES_FILE" ]; then
      GH_ARGS+=(--notes-file "$NOTES_FILE")
    elif [ "$GENERATE_NOTES" -eq 1 ]; then
      GH_ARGS+=(--generate-notes)
    else
      GH_ARGS+=(--notes "Release $TAG")
    fi

    if [ "$DRAFT" -eq 1 ]; then
      GH_ARGS+=(--draft)
    fi

    if [ "$PRERELEASE" -eq 1 ]; then
      GH_ARGS+=(--prerelease)
    fi

    GH_ARGS+=("${ASSET_PATHS[@]}" "$MANIFEST_PATH")

    echo
    echo "Creating GitHub Release $TAG"
    gh "${GH_ARGS[@]}"
  fi
else
  echo
  echo "Assets are ready for upload:"
  for asset in "${ASSET_PATHS[@]}"; do
    echo "  $asset"
  done
  echo "  $MANIFEST_PATH"
  echo
  echo "Next step:"
  echo "  Upload the archives above and update-manifest.json to GitHub Release $TAG"
fi
