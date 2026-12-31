# macOS signing and notarisation

`scripts/package-macos.sh` builds an **unsigned** `Shepherd Term.app` plus
`ShepherdTerm-<version>-<rid>.zip` / `.dmg` and their `.sha256` files. `scripts/sign-macos.sh`
signs, notarises and staples that build and rebuilds the zip, dmg and checksums. Without the
secrets below it prints a notice and exits 0, so CI keeps producing unsigned assets.

```bash
bash scripts/package-macos.sh osx-arm64 1.2.0
bash scripts/sign-macos.sh    osx-arm64 1.2.0   # no-op without the secrets
```

## Secrets (GitHub repository secrets, passed to the step through `env:` only)

| Secret | What |
|---|---|
| `MACOS_CERT_P12_BASE64` | Developer ID Application certificate + private key, exported as `.p12`, base64 (`base64 -i cert.p12 \| pbcopy`) |
| `MACOS_CERT_PASSWORD` | The `.p12` export password |
| `MACOS_SIGN_IDENTITY` | The identity name, e.g. `Developer ID Application: Jane Doe (TEAMID1234)` |
| `APPLE_API_KEY_ID` | App Store Connect API key id (Users and Access → Integrations → Keys) |
| `APPLE_API_ISSUER_ID` | The issuer id shown on the same page |
| `APPLE_API_KEY_P8_BASE64` | The downloaded `AuthKey_<id>.p8`, base64 |

The three `MACOS_*` secrets enable signing. The three `APPLE_API_*` secrets enable notarisation;
without them the build is signed but not notarised (Gatekeeper still warns).

## What the script does

1. Decodes the `.p12` into a private temp folder and imports it into a **temporary keychain**
   (random password, added to the search list, removed with the files on exit).
2. Signs inside out with `codesign --force --options runtime --timestamp`:
   every other file in `Contents/MacOS` (native `.dylib`s, `createdump`, the managed `.dll`s, which
   get detached signatures), then `sterm-daemon`, `sterm`, `ShepherdTermX`, then the bundle.
   Executables get `scripts/macos-entitlements.plist` (`com.apple.security.cs.allow-jit`,
   `allow-unsigned-executable-memory`, `disable-library-validation`: the .NET runtime needs them
   under the hardened runtime). `codesign --verify --deep --strict` must pass.
3. Notarises a zip of the app with `xcrun notarytool submit --wait` (API key), prints the
   notarisation log when it isn't `Accepted`, and staples the app.
4. Rebuilds the zip and dmg from the stapled app, signs the dmg, notarises and staples it, runs
   `spctl --assess`, and rewrites the `.sha256` files.

The workflow `.github/workflows/avalonia-release-macos.yml` runs both scripts; it never creates
tags or releases (see the comment in its `release-assets` job for the upload command).

## Not verified yet

The script was written without access to an Apple Developer account. On the first run with real
secrets check: the bundle seal accepts the signed `.dll`s in `Contents/MacOS` (if not, they must
move to `Contents/Resources` or `Contents/MonoBundle` with a probing path), notarisation is
`Accepted`, and a downloaded dmg opens without a Gatekeeper prompt on a clean Mac.
