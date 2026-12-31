#!/usr/bin/env bash
# Shared by package-macos.sh and sign-macos.sh (sourced, not run): turns
# "<out>/Shepherd Term.app" into the release assets of one architecture:
#
#   ShepherdTerm-<version>-<rid>.zip         ditto zip of the .app (keeps xattrs, symlinks)
#   ShepherdTerm-<version>-<rid>.dmg         compressed disk image: the .app + an /Applications link
#   <each>.sha256                            sha256sum format: "<hash>  <name>"
#
# The names are the update contract (AGENTS.md "Updates & releases"; ReleaseInfo.AssetFor in Core).

# macos_asset_base <version> <rid>  ->  ShepherdTerm-<version>-<rid>
macos_asset_base() {
  printf 'ShepherdTerm-%s-%s' "$1" "$2"
}

# macos_make_zip <out-dir> <version> <rid>
macos_make_zip() {
  local out="$1" base
  base="$(macos_asset_base "$2" "$3")"
  rm -f "$out/$base.zip"
  (cd "$out" && ditto -c -k --sequesterRsrc --keepParent "Shepherd Term.app" "$base.zip")
}

# macos_make_dmg <out-dir> <version> <rid>
macos_make_dmg() {
  local out="$1" base staging
  base="$(macos_asset_base "$2" "$3")"
  staging="$(mktemp -d)"
  ditto "$out/Shepherd Term.app" "$staging/Shepherd Term.app"
  ln -s /Applications "$staging/Applications"
  rm -f "$out/$base.dmg"
  hdiutil create -volname "Shepherd Term" -srcfolder "$staging" -fs HFS+ -format UDZO -ov "$out/$base.dmg" >/dev/null
  rm -rf "$staging"
}

# macos_write_checksums <out-dir> <version> <rid>: one .sha256 per asset, bare file names.
macos_write_checksums() {
  local out="$1" base ext
  base="$(macos_asset_base "$2" "$3")"
  for ext in zip dmg; do
    (cd "$out" && shasum -a 256 "$base.$ext" > "$base.$ext.sha256")
  done
}
