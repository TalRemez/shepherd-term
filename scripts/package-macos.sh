#!/usr/bin/env bash
# Builds "Shepherd Term.app" for macOS (unsigned) and its release assets.
#
#   scripts/package-macos.sh [osx-arm64|osx-x64] [version]
#
# Output in dist/macos-<rid>/: "Shepherd Term.app", ShepherdTerm-<version>-<rid>.zip and .dmg, and a
# .sha256 (sha256sum format) for each (scripts/macos-archive-lib.sh).
#
# One build per architecture, no universal (lipo) bundle: a self-contained .NET publish is not just
# native code. The framework and app assemblies are ReadyToRun-compiled per architecture
# (System.Private.CoreLib etc. differ between osx-arm64 and osx-x64), so the two outputs can't be
# merged file by file; only the native dylibs could be lipo'd. osx-x64 cross-publishes fine on an
# Apple silicon Mac.
#
# The bundle holds the Avalonia app (ShepherdTermX), the daemon (sterm-daemon) and the CLI (sterm)
# side by side in Contents/MacOS: the app starts the daemon from there, and Unix shells are started
# through `sterm pty-exec` (macOS needs it for the controlling terminal; see AGENTS.md).
# Signing/notarisation are NOT done here: scripts/sign-macos.sh does them afterwards when the
# signing secrets are set (docs/macos-signing.md); without them the assets stay unsigned.
set -euo pipefail

RID="${1:-osx-arm64}"
case "$RID" in
  osx-arm64|osx-x64) ;;
  *) echo "unsupported RID: $RID (osx-arm64 or osx-x64)" >&2; exit 2 ;;
esac
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
VERSION="${2:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/Directory.Build.props" | head -1)}"
if ! printf '%s' "$VERSION" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$'; then
  echo "invalid version: $VERSION (expected X.Y.Z)" >&2; exit 2
fi
# shellcheck source=scripts/macos-archive-lib.sh
. "$ROOT/scripts/macos-archive-lib.sh"
OUT="$ROOT/dist/macos-$RID"
APP="$OUT/Shepherd Term.app"
MACOS="$APP/Contents/MacOS"
RES="$APP/Contents/Resources"

rm -rf "$OUT"
mkdir -p "$MACOS" "$RES"

for project in src/ShepherdTerm.Avalonia src/ShepherdTerm.Daemon src/ShepherdTerm.Cli; do
  dotnet publish "$ROOT/$project" -c Release -r "$RID" --self-contained true \
    -p:Version="$VERSION" -p:UseAppHost=true -o "$MACOS" --nologo
done

# Icon: the sheep mark at every size iconutil wants.
ICONSET="$(mktemp -d)/sheep.iconset"
mkdir -p "$ICONSET"
for size in 16 32 128 256 512; do
  sips -z $size $size "$ROOT/assets/brand/sheep-512.png" --out "$ICONSET/icon_${size}x${size}.png" >/dev/null
  double=$((size * 2))
  if [ $double -le 512 ]; then
    sips -z $double $double "$ROOT/assets/brand/sheep-512.png" --out "$ICONSET/icon_${size}x${size}@2x.png" >/dev/null
  fi
done
iconutil -c icns "$ICONSET" -o "$RES/sheep.icns"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>Shepherd Term</string>
  <key>CFBundleDisplayName</key><string>Shepherd Term</string>
  <key>CFBundleIdentifier</key><string>com.talremez.shepherdterm</string>
  <key>CFBundleExecutable</key><string>ShepherdTermX</string>
  <key>CFBundleIconFile</key><string>sheep.icns</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSSupportsAutomaticGraphicsSwitching</key><true/>
</dict>
</plist>
PLIST

chmod +x "$MACOS/ShepherdTermX" "$MACOS/sterm-daemon" "$MACOS/sterm"
macos_make_zip "$OUT" "$VERSION" "$RID"
macos_make_dmg "$OUT" "$VERSION" "$RID"
macos_write_checksums "$OUT" "$VERSION" "$RID"
BASE="$(macos_asset_base "$VERSION" "$RID")"
echo "Built: $APP"
echo "Zip:   $OUT/$BASE.zip"
echo "Dmg:   $OUT/$BASE.dmg"
