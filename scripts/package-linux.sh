#!/usr/bin/env bash
# Builds the Linux release tarball of the Avalonia app.
#
#   scripts/package-linux.sh [linux-x64] [version]
#
# Output in dist/linux-<rid>-package/:
#   ShepherdTerm-<version>-<rid>.tar.gz          one folder ShepherdTerm-<version>-<rid>/ holding the
#                                                self-contained app (ShepherdTermX), daemon
#                                                (sterm-daemon) and CLI (sterm) side by side, plus
#                                                shepherd-term.desktop and shepherd-term.png
#   ShepherdTerm-<version>-<rid>.tar.gz.sha256   sha256sum format: "<hash>  <name>"
#
# The names are the update contract (AGENTS.md "Updates & releases"; UpdatePlatform in Core).
# Not a distro package (no AppImage/deb/rpm yet).
set -euo pipefail

RID="${1:-linux-x64}"
case "$RID" in
  linux-x64) ;;
  *) echo "unsupported RID: $RID (linux-x64)" >&2; exit 2 ;;
esac
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
VERSION="${2:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/Directory.Build.props" | head -1)}"
if ! printf '%s' "$VERSION" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$'; then
  echo "invalid version: $VERSION (expected X.Y.Z)" >&2; exit 2
fi

NAME="ShepherdTerm-$VERSION-$RID"
OUT="$ROOT/dist/linux-$RID-package"
DIR="$OUT/$NAME"

rm -rf "$OUT"
mkdir -p "$DIR"

# -f net10.0: on a Windows host the Avalonia project also targets net10.0-windows (cross-publishing
# from Windows works; the chmod below is then a no-op, run it on Linux for release assets).
for project in src/ShepherdTerm.Avalonia src/ShepherdTerm.Daemon src/ShepherdTerm.Cli; do
  dotnet publish "$ROOT/$project" -c Release -f net10.0 -r "$RID" --self-contained true \
    -p:Version="$VERSION" -p:UseAppHost=true -o "$DIR" --nologo
done

cp "$ROOT/assets/brand/sheep-512.png" "$DIR/shepherd-term.png"
# A launcher entry: copy it to ~/.local/share/applications and point Exec/Icon at the folder the
# tarball was unpacked into (the .desktop spec has no relative paths).
cat > "$DIR/shepherd-term.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Shepherd Term
Comment=Terminal multiplexer for AI agent workflows
Exec=ShepherdTermX
Icon=shepherd-term
Terminal=false
Categories=System;TerminalEmulator;
StartupWMClass=ShepherdTermX
DESKTOP

chmod +x "$DIR/ShepherdTermX" "$DIR/sterm-daemon" "$DIR/sterm"
(cd "$OUT" && tar -czf "$NAME.tar.gz" "$NAME")
# "<hash>  <name>" spelled out: some sha256sum builds write "<hash> *<name>".
HASH="$(cd "$OUT" && sha256sum "$NAME.tar.gz" | cut -d' ' -f1)"
printf '%s  %s\n' "$HASH" "$NAME.tar.gz" > "$OUT/$NAME.tar.gz.sha256"
echo "Built: $OUT/$NAME.tar.gz"
