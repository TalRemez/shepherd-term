#!/usr/bin/env bash
# Builds "Shepherd Term.app" for macOS (unsigned) and a zip of it.
#
#   scripts/package-macos.sh [osx-arm64|osx-x64] [version]
#
# The bundle holds the Avalonia app (ShepherdTermX), the daemon (sterm-daemon) and the CLI (sterm)
# side by side in Contents/MacOS: the app starts the daemon from there, and Unix shells are started
# through `sterm pty-exec` (macOS needs it for the controlling terminal; see AGENTS.md).
# Signing/notarisation are NOT done here: see docs/avalonia-port-report.md ("macOS signing").
set -euo pipefail

RID="${1:-osx-arm64}"
VERSION="${2:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -1)}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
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
(cd "$OUT" && ditto -c -k --sequesterRsrc --keepParent "Shepherd Term.app" "ShepherdTerm-$VERSION-$RID.zip")
echo "Built: $APP"
echo "Zip:   $OUT/ShepherdTerm-$VERSION-$RID.zip"
