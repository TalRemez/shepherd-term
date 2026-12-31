#!/usr/bin/env bash
# Signs, notarises and staples the macOS build of package-macos.sh, then rebuilds its zip, dmg and
# .sha256 files from the stapled app.
#
#   scripts/sign-macos.sh [osx-arm64|osx-x64] [version]
#
# Secrets (environment only; see docs/macos-signing.md). Without them it prints a notice and exits 0,
# so an unsigned build carries on:
#   MACOS_CERT_P12_BASE64, MACOS_CERT_PASSWORD, MACOS_SIGN_IDENTITY     -> codesign
#   APPLE_API_KEY_ID, APPLE_API_ISSUER_ID, APPLE_API_KEY_P8_BASE64      -> notarytool (optional:
#                                                                          without them: signed only)
#
# The certificate goes into a temporary keychain that is deleted on exit; the .p12 and the .p8 are
# written to a private temp folder that is deleted on exit. Nothing is echoed from the secrets.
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
ENTITLEMENTS="$ROOT/scripts/macos-entitlements.plist"
BASE="$(macos_asset_base "$VERSION" "$RID")"

if [ -z "${MACOS_CERT_P12_BASE64:-}" ] || [ -z "${MACOS_CERT_PASSWORD:-}" ] || [ -z "${MACOS_SIGN_IDENTITY:-}" ]; then
  echo "::notice title=macOS signing::signing secrets not set (MACOS_CERT_P12_BASE64, MACOS_CERT_PASSWORD, MACOS_SIGN_IDENTITY): the build stays unsigned."
  exit 0
fi
NOTARIZE=1
if [ -z "${APPLE_API_KEY_ID:-}" ] || [ -z "${APPLE_API_ISSUER_ID:-}" ] || [ -z "${APPLE_API_KEY_P8_BASE64:-}" ]; then
  echo "::warning title=macOS notarisation::App Store Connect API key secrets not set: signing without notarisation (Gatekeeper will still warn)."
  NOTARIZE=0
fi
if [ ! -d "$APP" ]; then
  echo "not found: $APP (run scripts/package-macos.sh $RID $VERSION first)" >&2
  exit 1
fi

WORK="$(mktemp -d)"
chmod 700 "$WORK"
KEYCHAIN="$WORK/sterm-signing.keychain-db"
KEYCHAIN_PASSWORD="$(uuidgen)"
OLD_KEYCHAINS="$(security list-keychains -d user | tr -d '"' | xargs)"

cleanup() {
  # Restore the search list before deleting the temporary keychain.
  # shellcheck disable=SC2086
  security list-keychains -d user -s $OLD_KEYCHAINS >/dev/null 2>&1 || true
  security delete-keychain "$KEYCHAIN" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

# 1. Certificate -> temporary keychain (unlocked for 6 h, codesign allowed without a prompt).
printf '%s' "$MACOS_CERT_P12_BASE64" | base64 --decode > "$WORK/cert.p12"
security create-keychain -p "$KEYCHAIN_PASSWORD" "$KEYCHAIN"
security set-keychain-settings -lut 21600 "$KEYCHAIN"
security unlock-keychain -p "$KEYCHAIN_PASSWORD" "$KEYCHAIN"
security import "$WORK/cert.p12" -k "$KEYCHAIN" -P "$MACOS_CERT_PASSWORD" -T /usr/bin/codesign -T /usr/bin/security >/dev/null
security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$KEYCHAIN_PASSWORD" "$KEYCHAIN" >/dev/null
# shellcheck disable=SC2086
security list-keychains -d user -s "$KEYCHAIN" $OLD_KEYCHAINS
rm -f "$WORK/cert.p12"

sign() { # sign <path> [entitlements]
  if [ -n "${2:-}" ]; then
    codesign --force --options runtime --timestamp --keychain "$KEYCHAIN" --sign "$MACOS_SIGN_IDENTITY" --entitlements "$2" "$1"
  else
    codesign --force --options runtime --timestamp --keychain "$KEYCHAIN" --sign "$MACOS_SIGN_IDENTITY" "$1"
  fi
}
is_macho() { file -b "$1" | grep -q 'Mach-O'; }

# 2. Inside out: everything in Contents/MacOS that isn't one of our three executables (native
#    dylibs, the runtime's createdump, and the managed .dll/.json files, which codesign stores as
#    detached signatures; the bundle seal requires every file in Contents/MacOS to be signed), then
#    sterm-daemon, sterm, the app executable, and finally the bundle.
while IFS= read -r -d '' f; do
  case "$(basename "$f")" in
    ShepherdTermX|sterm-daemon|sterm) continue ;;
  esac
  if is_macho "$f" && [ -x "$f" ] && [[ "$f" != *.dylib ]]; then
    sign "$f" "$ENTITLEMENTS"
  else
    sign "$f"
  fi
done < <(find "$MACOS" -type f -print0)
sign "$MACOS/sterm-daemon" "$ENTITLEMENTS"
sign "$MACOS/sterm" "$ENTITLEMENTS"
sign "$MACOS/ShepherdTermX" "$ENTITLEMENTS"
sign "$APP" "$ENTITLEMENTS"
codesign --verify --deep --strict --verbose=2 "$APP"
echo "Signed: $APP"

notarize() { # notarize <file>: submit, wait, fail with the log unless Accepted
  local json="$WORK/notary.json" id status
  xcrun notarytool submit "$1" --key "$WORK/AuthKey.p8" --key-id "$APPLE_API_KEY_ID" \
    --issuer "$APPLE_API_ISSUER_ID" --wait --timeout 45m --output-format json > "$json" || true
  id="$(plutil -extract id raw -o - "$json" 2>/dev/null || true)"
  status="$(plutil -extract status raw -o - "$json" 2>/dev/null || true)"
  echo "notarytool: $(basename "$1") id=$id status=$status"
  if [ "$status" != "Accepted" ]; then
    [ -n "$id" ] && xcrun notarytool log "$id" --key "$WORK/AuthKey.p8" --key-id "$APPLE_API_KEY_ID" --issuer "$APPLE_API_ISSUER_ID" || true
    echo "notarisation failed for $1" >&2
    return 1
  fi
}

# 3. Notarise the app (as a zip), staple it.
if [ "$NOTARIZE" = 1 ]; then
  printf '%s' "$APPLE_API_KEY_P8_BASE64" | base64 --decode > "$WORK/AuthKey.p8"
  ditto -c -k --sequesterRsrc --keepParent "$APP" "$WORK/notarize-app.zip"
  notarize "$WORK/notarize-app.zip"
  xcrun stapler staple "$APP"
  xcrun stapler validate "$APP"
fi

# 4. Rebuild the assets from the signed (and stapled) app; sign, notarise and staple the dmg too.
macos_make_zip "$OUT" "$VERSION" "$RID"
macos_make_dmg "$OUT" "$VERSION" "$RID"
codesign --force --timestamp --keychain "$KEYCHAIN" --sign "$MACOS_SIGN_IDENTITY" "$OUT/$BASE.dmg"
if [ "$NOTARIZE" = 1 ]; then
  notarize "$OUT/$BASE.dmg"
  xcrun stapler staple "$OUT/$BASE.dmg"
  xcrun stapler validate "$OUT/$BASE.dmg"
  spctl --assess --type execute --verbose=2 "$APP" || echo "::warning title=Gatekeeper::spctl did not accept the app"
fi
macos_write_checksums "$OUT" "$VERSION" "$RID"
echo "Signed assets: $OUT/$BASE.zip, $OUT/$BASE.dmg (notarised: $NOTARIZE)"
