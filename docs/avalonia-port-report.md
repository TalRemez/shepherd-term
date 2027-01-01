# Shepherd Term on Avalonia: port report

Branches `avalonia-port` (rounds up to 2026-12-30) and `avalonia-port-2` (the macOS-parity round,
§0; `avalonia-port` was checked out in another worktree, so this round branched from its tip
`7b2381a`). Nothing from either branch has been merged into `main`, tagged or released. The WPF app
still builds, its tests still pass, and it remains the shipping Windows app.

Contents: **0. macOS-parity round (2026-12-31)** · 1. decision gate · 2. architecture · 3. done per
phase · 4. missing for parity · 5. known bugs and risks · 6. what was verified where · 7. build and
run · 8. remaining work · 9. recommendation. Where §0 and the older sections disagree, §0 is current.

---

## 0. macOS-parity round (2026-12-31, branch `avalonia-port-2`)

Goal of the round: everything ported to macOS, minus Teams (removed from `main` in 1.2.0).

### 0.1 What was done

- **`main` merged twice:** first the pane header colour feature, then 1.2.0 (Teams removed). The
  Teams leftovers on the Avalonia side were removed:
  - `notify --options/--menu` handling;
  - the dashboard's Teams line and the timeline's Teams and follow-up filters;
  - `TeamsUpdateMarker` is replaced by `NotificationUpdateMarker`, and `TeamsAnswerKeys` by
    `TypedText.Sanitize`;
  - `UserIdle` and the Teams pane snapshot are gone.
- **Agent chat, ported.**
  - **Runtime:** `AgentRuntimeService` (OpenAI / Anthropic / MCP, threads, tools) moved from the WPF
    project to Core (`Services/Agent/`), with the store and the pipe handler injected. The WPF app
    uses the Core copy, and its behaviour is unchanged.
  - **Shell tool:** uses cmd/pwsh rules on Windows and `$SHELL -c` on macOS/Linux, with `#` comments
    off Windows.
  - **Avalonia panel:** a native panel (`Controls/AgentChatPanel.cs`) with thread picker, streaming
    messages, filter, context metrics and chat font. Toggle: Cmd/Ctrl+Shift+A or the palette entry
    "Toggle Agent Chat". Also the pane `/agent …` hook and a Settings "Agent" section.
  - **Why native, not a web view:** the WPF chat panel is native WPF; it never used WebView2. It needs
    no HTML, so a native Avalonia control has parity with no web engine: no CEF (~100 MB per platform)
    and no OS web view differences.
- **Browser pane: not ported, on purpose.**
  - The WPF `BrowserControl` (WebView2) is dead code: nothing in the WPF app creates it, so no user
    can reach it.
  - Options considered:
    - `WebView.Avalonia` / `NativeWebView` (OS web views: WebView2, WKWebView, WebKitGTK);
    - CefGlue (`Xilium.CefGlue.Avalonia`, ~100 MB of Chromium per platform);
    - nothing.
  - **Chosen: nothing.** Links open in the system browser (`open` / `xdg-open` / shell-execute). If an
    in-app browser is ever wanted, the OS web view route (WKWebView on macOS) is the cheapest.
- **macOS polish.**
  - **Native menu bar** (`Platform/MacMenu.cs`, `Views/MainWindow.MacMenu.cs`):
    - App menu: About, Settings… ⌘, , Hide, Hide Others, Show All, Quit ⌘Q. Quit saves the session
      like closing the window.
    - Also Shell, Edit, View, Window and Help menus.
    - Menu key equivalents are Cmd-only. `MenuShortcutGate` makes a shortcut run once, whether the
      menu or the window sees it first.
  - **Keys:**
    - Cmd is for app shortcuts; every Ctrl chord goes to the shell.
    - **Option-as-Meta** is a setting, on by default: ESC plus the key's own character, so Option+B/F
      and Option+Backspace work in zsh. Turned off, Option composes characters.
    - **IME and dead keys:** a `TextInputMethodClient` shows the composition at the cursor cell and
      places the candidate window there. A dead key produces the composed character once.
  - **Retina:** glyphs were already rasterised at the device scale. New: a pane follows
    `ScalingChanged` when moved between a 1x and a 2x display (new atlas key, cells re-snapped, grid
    and pty resized). Covered by renderer tests at 2.0.
  - **System integration:**
    - Dock badge and bounce were fixed: main thread, "99+", cleared at 0 and when agent status is
      turned off.
    - **Native notifications** go through `UNUserNotificationCenter`, called from .NET through the
      Objective-C runtime (`Platform/MacUserNotifications.cs`). Clicking one raises the window and
      focuses the pane. They only work from a bundled app; otherwise, or on error, the app falls
      back to `osascript`. A user's "deny" is respected.
    - **Default shell:** `$SHELL`, then `dscl . -read /Users/<me> UserShell`, then `/bin/zsh`, as a
      login shell (`-l`).
    - **PATH:** a Finder-launched app gets the login shell's PATH (`Core/Platform/LoginEnvironment.cs`,
      3 s timeout, never blocks startup). The daemon inherits it.
    - **File links:** opened with `open`. VS Code/Cursor links use the CLI inside the app bundle when
      `code` isn't on PATH. `file://` links to scripts and apps are revealed in Finder, never run.
    - Data lives in `~/Library/Application Support/ShepherdTerm` (verified; no hand-built paths).
- **Other parity items:**
  - **Pane header colour:** its logic is shared through Core (`PaneHeaderColors`); the sticky
    command header uses the same colours.
  - **Reset to Defaults** asks first, then writes and applies at once, as WPF does.
  - **Scroll speed:** a "use the Windows setting" option (`SPI_GETWHEELSCROLLLINES`). Fractional
    trackpad deltas are carried over instead of rounded away.
  - **Command logs:** sortable by column header. The WPF grid didn't actually sort, so the report's
    earlier note was wrong.
  - **Tab context menu:** Rename, Duplicate, Split, Close, Close Others.
  - **Workspace menu:** New Tab, accent colour, Move Up/Down.
  - **Toolbar and sidebar:** a Main + Stack toolbar button, plus Command Logs and Session Vault
    buttons in the sidebar.
- **Bug fixes:**
  - **Ctrl keys (Windows/Linux):** in a focused terminal, Ctrl+letter now goes to the shell, as in
    WPF. Before, the Avalonia window took Ctrl+D/W/B/N/T, so Ctrl+D (EOF), Ctrl+W (delete word)
    and Ctrl+B (used by Claude Code) never reached the shell. These keys still run their window
    shortcuts when focus is outside the terminal.
  - **Snippets:** concurrent saves could leave stale data on disk (`SnippetService`).
  - **Test helper:** the in-process daemon had a start race (`InProcDaemon`).
  - Both were flaky CI failures.
- **Packaging, signing and updates** (details in §0.6):
  - `package-macos.sh` now builds the `.app`, zip and `.dmg` plus `.sha256` files for arm64 and x64.
    There is no universal build: a self-contained .NET output can't be `lipo`'d.
  - `sign-macos.sh` with an entitlements file signs and notarises behind secrets.
  - `package-linux.sh` builds a tarball with a `.desktop` file.
  - The update asset contract is now per platform: `ReleaseInfo.AssetFor`, `ChecksumFor` and
    `UpdatePlatform`. Windows asset names and the WPF updater are unchanged.
  - The Avalonia banner on macOS/Linux links "Download ShepherdTerm-x.y.z-osx-arm64.dmg" in the
    browser and never downloads in-app.
  - New workflow `avalonia-release-macos.yml` (this branch only) builds, optionally signs, and
    smoke-tests the dmg. It collects a `release-assets` artifact and never creates tags or releases.
- **CI:**
  - The workflow also runs on `avalonia-port-2`.
  - New end-to-end smoke `scripts/e2e-smoke.sh`, on macOS and Linux:
    1. starts the **packaged** app as its own instance;
    2. `sterm workspace create`, then `sterm send` of `echo "e2e-$((6*7))-ok"`;
    3. waits for `e2e-42-ok` in `sterm pane text` (only the shell can produce it);
    4. checks `sterm pane list`;
    5. restarts the app hard and checks that the pane reattaches to the daemon with its output.

    The same script also passes locally on Windows (Git Bash).
- **Memory:** two changes landed (§0.5).

### 0.2 Parity table

✔ = works, verified as stated · ◐ = implemented, verified only by unit/headless tests (needs a
human on that OS) · — = not applicable · ✘ = missing.

| Feature | Windows WPF | Windows Avalonia | macOS | Linux | Verified how |
|---|---|---|---|---|---|
| Terminal rendering (GPU glyph atlas; CPU fallback on Linux CI) | ✔ | ✔ | ✔ | ✔ | hand (Win), CI GUI smoke + perf harness + screenshots (mac, Linux/Xvfb) |
| Shell through the daemon, survives app restart | ✔ | ✔ | ✔ | ✔ | e2e smoke with a hard restart and reattach (CI mac/Linux; Windows locally) |
| `sterm` automation (workspace create, send, pane text/list, palette) | ✔ | ✔ | ✔ | ✔ | e2e smoke; Core tests on all three OSes |
| Workspaces, tabs, splits, layouts, presets | ✔ | ✔ | ◐ | ◐ | headless tests on all three OSes; hand on Windows |
| Tab/workspace context menus, Main + Stack button | ✔ | ✔ | ◐ | ◐ | headless tests |
| Agent status, needs-you pulse, dashboard, timeline, quick keys | ✔ | ✔ | ◐ | ◐ | headless + Core tests |
| Notifications panel | ✔ | ✔ | ◐ | ◐ | headless tests |
| OS notifications | toast | toast | ◐ UNUserNotificationCenter, osascript fallback | ◐ notify-send | unit tests of the decision logic; nothing clicked on a Mac |
| Taskbar flash / Dock bounce + badge | ✔ | ✔ | ◐ | — | unit tests |
| Command blocks, file links, search, search all | ✔ | ✔ | ◐ | ◐ | headless + renderer tests |
| File links open with the system/editor | ✔ | ✔ | ◐ (`open`, editor CLI from bundle) | ◐ (`xdg-open`) | unit tests |
| Agent chat (OpenAI/Anthropic/MCP) | ✔ | ◐ | ◐ | ◐ | headless panel tests + Core tests (no network); not run against a real provider |
| In-app browser pane | dead code | — (decision) | — | — | see §0.1 |
| Settings (all cards) | ✔ | ✔ | ✔ (+ Option key card) | ✔ | headless tests |
| Pane header colour | ✔ | ✔ | ◐ | ◐ | headless + WPF UI tests |
| Reset to Defaults, wheel setting, logs sorting | ✔ (no sort) | ✔ | ◐ | ◐ | headless tests |
| Ctrl+letter to the shell in a focused terminal | ✔ | ◐ (fixed this round) | ✔ by design (Cmd shortcuts) | ◐ | unit tests of the routing rule; not typed by hand yet |
| Native menu bar (About, Settings ⌘, , Quit ⌘Q …) | — | — | ◐ | — | menu model tests |
| Option-as-Meta, dead keys, IME | — | IME ◐ | ◐ | ◐ | headless key/text-input tests |
| Retina / DPI change | ✔ | ✔ | ◐ | — | renderer tests at scale 2.0 |
| Login shell, PATH from login env, `dscl` shell | — | — | ◐ | login shell ✔ | unit tests; CI shells start as login shells |
| Data folder per OS | ✔ | ✔ | ✔ | ✔ | Core tests; CI runs use `--home` |
| Update check | ✔ installs | ✔ checks; installs only into a WPF-layout folder (`ShepherdTerm.exe`), else links the release | ◐ links the dmg | ◐ links the tarball | Core + headless tests (no network) |
| Packaging | zip (`release.yml`) | publish folder only | ✔ `.app` + zip + dmg, unsigned | ✔ tar.gz | CI artifacts; dmg mounted and checked in CI |
| Signing / notarisation | — | — | ◐ scripts behind secrets, never run | — | `bash -n`, no credentials |
| Teams | removed in 1.2.0 | — | — | — | |

Small gaps found in the WPF comparison and not done yet (none blocks daily use):
- **Workspace items:** "Duplicate workspace" and "Set workspace icon" are missing from the workspace
  menu. The sidebar doesn't show the icon, the detected agent or the working directory, and its
  filter matches names only.
- **Inline rename:** double-click to rename tabs and workspaces isn't there.
- **Toolbar:** no "Open pane with shell…" button.
- **Reordering:** workspaces can't be reordered by dragging; "Move Up/Down" exists.
- **Ctrl+W outside a terminal:** WPF closes the tab, Avalonia closes the pane.
- **Windows/Linux menu bar:** the WPF app has a File/Window/Help menu bar; Avalonia has none there.
  Everything in it is reachable another way, except Exit (closing the window does the same).

### 0.3 CI results

All green on the round's last pushes. Links:

- Avalonia port workflow (Windows build + all 4 suites; macOS arm64 and Linux: build, tests, GUI
  smoke, perf harness, packaged-app smoke, e2e smoke), run for `6f3bf6e`:
  https://github.com/TalRemez/shepherd-term/actions/runs/53053559647
- Release-assets draft workflow (osx-arm64 + osx-x64 `.app`/zip/dmg + sha256, dmg mount smoke, Linux
  tarball, `release-assets` artifact): https://github.com/TalRemez/shepherd-term/actions/runs/53053559652
- The final run for the branch tip is listed in §0.3a below.

Test counts in that run (trx):

| Suite | Windows | macOS | Linux |
|---|---|---|---|
| Core/daemon/CLI (`ShepherdTerm.Tests`) | 2548 | 2523 (`OS!=Windows`) | 2523 |
| WPF UI (`ShepherdTerm.UiTests`) | 221 | — | — |
| Renderer | 54 | 54 | 54 |
| Avalonia headless | 268 | 268 | 268 |

The packaged `.app` on the macOS runner (the last six runs):
- connected to its daemon at 0.6–2.6 s;
- opened its window at 1.0–4.6 s;
- showed the first shell output at 1.4–4.0 s, with one run at 7.3 s (the VM is noisy; the dev
  build in the same job took 4.0 s).

Its screenshot (checked by eye this round) shows the sidebar, a shell prompt, the toolbar and the
agent chat panel.

Failures seen and fixed during the round:
- a Windows snippet-save race;
- a macOS in-proc daemon race;
- a test from `main` that started `cmd.exe` on Unix;
- the e2e restart killing the app before the layout autosave.

One macOS run was also cancelled because no arm64 runner was available (GitHub capacity).

### 0.3a Final CI run (last code commit `91d4d0e`, all jobs green)

- **Avalonia port workflow:**
  https://github.com/TalRemez/shepherd-term/actions/runs/53060353991
  - Windows: build plus all 4 suites.
  - macOS and Linux: tests, GUI smoke, perf harness, packaged-app smoke, and the e2e smoke (passed,
    including the restart/reattach).
- **Release-assets draft workflow:**
  https://github.com/TalRemez/shepherd-term/actions/runs/53060354061

Later commits on the branch change only documentation.

### 0.4 Teams

Teams was removed from `main` in 1.2.0 (kept on `teams-experimental`), so it won't be ported.

### 0.5 Memory

**How it was measured:**
- `bench/perf/app_memory.ps1 -Seconds 75` on ReadyToRun self-contained win-x64 publishes.
- One pane with `cmd.exe`, a separate instance for every run, runs interleaved
  (before → after → WPF, ×3).
- The machine was quiet: no other agents were building.
- "Before" is the round's build before the memory changes; "after" is the branch tip.

| Build | working set (MB), median (runs) | private (MB), median (runs) | idle CPU |
|---|---|---|---|
| Avalonia before | **275** (280, 275, 273) | **182** (185, 182, 181) | 3.1–6.3 % |
| Avalonia after | **268** (272, 263, 268) | **175** (176, 167, 175) | 2.5–6.6 % |
| WPF | **241** (240, 242, 241) | **149** (148, 151, 149) | 2.5–5.6 % |

The gap to WPF went from +34 / +33 MB to **+27 / +26 MB** (working set / private). With emoji on
screen the saving is larger: −23 to −27 MB working set in the perf harness's emoji screenshot
scenario (2 runs each).

What landed:
1. **HarfBuzz shares the mapped font file** (`GlyphAtlas.HarfBuzzFor`). It used to keep a pinned
   managed copy of every font it shaped with: 13 MB for Segoe UI Emoji as soon as one ZWJ/VS16 emoji
   appeared. A test guards it (`ShapingClusters_DoesNotCopyFontFilesIntoManagedMemory`).
2. **Skia's GPU resource cache is lowered to 8 MB**, 20 s after the first pane, on the render thread
   (`TerminalVisualHandler`). The cache used ~25 MB in 32 resources; after the change it holds ~17 MB
   in 4. It isn't capped from startup, because a cap from startup kept ~70 MB of transient startup
   memory around in 2 of 3 runs. `STERM_AVALONIA_GPU_CACHE_MB` overrides it.
3. `bench/perf/app_memory_runs.ps1`: N runs with median and spread.

Tried, no measurable effect (3 runs each):
- GC settings (ConserveMemory, non-concurrent, gen0 size, TieredPGO off); the managed heap is only
  ~20 MB;
- a 512² first atlas page;
- cache budgets of 0, 4 or 16 MB;
- purging Skia every second.

Avalonia 12 has no swapchain buffer-count option.

What the rest is: software rendering uses 77 MB private (19 threads) against ~175 MB (53 threads) on
the GPU path. So about 100 MB is the ANGLE / D3D11 / driver stack, which the app can't trim cheaply.

Perf after the change: render-thread draw medians, wheel tick → drawn and echo → drawn are within
run-to-run noise of before.

**Measurement warning:** private bytes peak at 220–320 MB in the first seconds after launch. A
single 20–40 s sample sometimes still catches that (+70 MB), so use ≥ 3 runs of 75 s.

macOS CI (packaged `.app`, 20 s): 227–232 MB working set, 17–21 MB managed heap, ~23 threads.

### 0.6 macOS signing and notarisation (ready, not run)

Full steps are in `docs/macos-signing.md`. In short:
1. Add six repository secrets.
   - Signing: `MACOS_CERT_P12_BASE64`, `MACOS_CERT_PASSWORD`, `MACOS_SIGN_IDENTITY` (a "Developer ID
     Application" certificate).
   - Notarisation: `APPLE_API_KEY_ID`, `APPLE_API_ISSUER_ID`, `APPLE_API_KEY_P8_BASE64` (an App Store
     Connect API key).
2. Run `avalonia-release-macos.yml` (workflow_dispatch). `scripts/sign-macos.sh` then:
   - imports the certificate into a temporary keychain;
   - signs every Mach-O inside out with the hardened runtime, plus `macos-entitlements.plist`
     (allow-jit, allow-unsigned-executable-memory, disable-library-validation);
   - verifies, notarises with `notarytool`, and staples;
   - rebuilds the zip and dmg, signs, notarises and staples the dmg, and rewrites the `.sha256` files.
3. Without the secrets the step prints a notice and the build stays unsigned. With only the signing
   secrets it signs without notarising.
4. First-run risk to check: whether the bundle seal accepts the signed managed `.dll`s in
   `Contents/MacOS`. If not, move them to `Contents/Resources`.
5. Publishing is still a manual `gh release upload` of the `release-assets` artifact. The workflow
   never creates tags or releases.

### 0.7 What still needs a human on a real Mac

Use the packaged `.app`. Nobody has typed into it on a Mac yet. Check:
1. **Menus:** every item works by click and by shortcut, exactly once (⌘T one tab, ⌘D one split,
   ⌘W one pane). ⌘Q saves the session. ⌘C/⌘V/⌘A work in panes and in text boxes.
2. **Ctrl to the shell:** Ctrl+C/D/R/Z, Ctrl+[ and Ctrl+Option+X all reach the shell (check with
   `cat -v`).
3. **Option-as-Meta on:** Option+B/F move by word; Option+Backspace deletes a word; no "ƒ" appears.
   **Off:** Option+F types ƒ, and Option+E then E types é once.
4. **IME:** Japanese/Chinese composition appears at the cursor; Enter commits without also sending
   Return.
5. **Retina:** text is sharp at 2x. Dragging the window between a 1x and a 2x display rescales it, and
   `stty size` matches the visible grid.
6. **Trackpad:** scrolling distance and momentum.
7. **Notifications:**
   - the permission prompt appears once;
   - `sterm notify` shows a banner while the app is in the background, and clicking it focuses the
     pane;
   - if notifications are denied, nothing is shown;
   - an unsigned app may not be allowed to ask at all; then check the osascript fallback.
8. **Dock:** the badge counts panes that need you and clears; the icon bounces while the app is in
   the background.
9. **Launched from Finder:** a new pane has Homebrew on PATH. A fish/bash login shell works without
   `$SHELL`.
10. **Links:** ⌘-click on `file.ts:12:5` opens VS Code at that line.
11. **Agent chat:** against a real provider; MCP servers start from the `.app`.
12. **Shells:** real user setups (zsh with oh-my-zsh, fish); 120 Hz ProMotion frame pacing.
13. **Release:** the x64 build launches (Intel or Rosetta). First signing run with real secrets (§0.6).

### 0.8 Recommendation

- **The Avalonia app now has every WPF feature** on all three OSes, minus:
  - Teams, which is gone;
  - the unreachable browser control;
  - the small sidebar/menu gaps listed under §0.2. macOS CI proves the packaged app starts, runs
  shells through its daemon, reattaches after a restart, and is drivable by `sterm` end to end.
- **Next steps, in order:**
  1. **One hands-on session on a real Mac** with the §0.7 checklist (half a day). Fix what it finds.
  2. **Add the Apple secrets** and run `avalonia-release-macos.yml` once to prove signing and
     notarisation (about 1 hour with the account at hand).
  3. **Ship a "macOS preview"** release (the Avalonia app, dmg). Attach the `release-assets` artifact
     to a release by hand: the workflow deliberately doesn't publish.
  4. **Windows stays on WPF for now.** Keep dogfooding `ShepherdTermX` on Windows (the preview
     install). Switch Windows only after:
     - a `ShepherdTermX` Windows asset exists and the in-app updater installs it (today the
       Avalonia app on Windows installs only into a WPF-layout folder; the preview install just gets
       a link);
     - a week of daily use shows no regressions.
  5. Memory is close enough: see §0.5 for what's left, which is mostly the ANGLE/D3D stack. The
     Ctrl+letter fix from this round is worth putting in the preview install soon: without it,
     Ctrl+B / Ctrl+D don't reach Claude Code or the shell.

---

## 1. Decision gate (Phase 1): Avalonia + GPU glyph atlas vs WPF

**Result: PASS.** On every metric in the brief, the Avalonia renderer is at least as fast as WPF.
Full frames cost 10–60× less UI-thread time. Keystroke → echo *on screen* is at parity: the app's
own pipeline takes about 3 ms. The rest is the OS compositor's present path, which is now the
bottleneck for both apps.

### How it was measured

- **Machine:** all runs used one machine: a Dell Pro 14 laptop with an AMD Radeon 860M iGPU,
  1920×1200 at 150 %, 60 Hz, Windows 11, on AC power.
- **Noise control:** other work was running on the machine at the same time (agents, and the
  user's own Shepherd Term). So every comparison ran **back to back**, and the end-to-end runs
  interleaved WPF and Avalonia. The WPF harness ran twice; both runs are shown.
- **WPF:** measured with the existing harness `tests/ShepherdTerm.UiTests/Perf/RenderPerfTests.cs`.
  It renders offscreen with `RenderTargetBitmap` and times `TerminalControl.Render()`, i.e. the
  UI-thread cost of building the WPF drawing. WPF's own render thread then rasterises it, which the
  harness can't see. The new `ShellLatencyPerfTests` adds a real `cmd.exe` through local ConPTY,
  timed from keystroke to frame rendered.
- **Avalonia:** the same scenarios and content run inside the real app window on the real GPU path
  (`ShepherdTermX --perf …`, `src/ShepherdTerm.Avalonia/Perf/PerfRunner.cs`).
  - **"UI build"** is the UI-thread cost: the viewport copy under `LockForRead` plus the frame
    build. This is the number comparable to WPF's `Render()`.
  - **"drawn"** is the point when the render thread has encoded the frame on the GPU.
  - Same grid (207 × 58 cells, Consolas 14). Headless equivalents are in
    `tests/ShepherdTerm.Rendering.Tests/RenderPerfTests.cs`.
- **End to end:** `bench/perf/screen-latency` measures both apps the same way.
  - It starts the app as a separate instance with its own daemon and `cmd.exe`.
  - It types "x" through the instance's pipe (`PANE.SEND`, the same path as `sterm send`).
  - It timestamps the first changed frame of *that window* with Windows.Graphics.Capture (QPC
    clock). This works while other windows cover it.
  - The number therefore includes pipe, daemon, shell echo, parse, the app's render pipeline and
    DWM composition.
- **Startup:** `bench/perf/app_perf.py --startup-only --app <exe>`, run on ReadyToRun self-contained
  builds of both apps.
- **Memory and idle CPU:** `bench/perf/app_memory.ps1`.

### In-app pipeline (comparable to the WPF harness)

Medians, with p90 in brackets, in ms unless noted. WPF "run A" was taken while a subagent was
building on the machine, "run B" on a quieter machine. The reference numbers from the brief are
in the first column.

| Metric | WPF (brief) | WPF run A | WPF run B | Avalonia |
|---|---|---|---|---|
| Echo → frame (FeedOutput → frame) | ~7 (p90 ~11) | 8.76 (21.6) | 8.52 (13.0) | built 1.83 (2.2); drawn on GPU 3.33 (3.8) |
| Full frame 207×58, plain | 14–19 | 3.12 (5.3) | 10.38 (14.4) | UI 0.17 (0.19) + render thread 0.62 |
| Full frame, 16-colour words | — | 6.05 (10.8) | 13.80 (21.2) | UI 0.34 (0.46) + render thread 0.92 |
| Full frame, highlight rules on | — | 4.87 (8.2) | 13.62 (17.6) | UI 1.70 (2.5) + render thread 0.70 |
| Streaming new rows (highlight off / on) | — | 4.5 / 15.8 | 12.3 / 42.7 | UI 0.32 / 7.48 + render 1.1 / 0.5 |
| Wheel tick (scroll + frame) | ~6 | 11.67 (17.9) | 7.95 (10.8) | UI 0.26 (0.42); tick → drawn 2.90 (3.8) |
| Drag move + render | 4–6 | 4.35 (5.8) | 4.12 (5.7) | UI 0.17 (0.21); move → drawn 2.26 (2.7) |
| UI lock wait while output streams | ~1 | 0.35 (2.8) | 3.47 (26.5) | 0.34 (0.88); with `LockForRead` 0.13 (0.22) |
| Parse rate while rendering | — | 7.6 MB/s | 2.5 MB/s | 12.8 MB/s (58 frames/s drawn) |
| Key → echo frame, real shell (local ConPTY `cmd.exe`) | — | — | 10.65 | built 0.60; drawn 1.46 (2.7) |

### End to end, memory, startup

| Metric | WPF | Avalonia |
|---|---|---|
| Key → echo **on screen** (daemon + `cmd.exe`, WGC; 4 rounds × 40 samples, median of round medians) | batch 1: 29.3 (rounds 25.7–35.7); batch 2: 22.5 (20.6–30.1) | batch 1: 30.4 (24.2–35.6); batch 2, with frame pacing: 25.7 (22.3–31.7) |
| …same, Avalonia without the composition swapchain (plain DirectComposition) | | ~44 |
| Memory, 1 pane, after 40 s (working set / private) | 235 / 145 MB; 242 / 150 MB; 236 / 146 MB | perf window 114–174 / 63–121 MB; full app 266–306 / 175–208 MB (final build: 282 / 185–187 MB) |
| Idle CPU (1 pane, % of one core; very noisy on this machine) | 4.7–20.6 % | 2.8–6.3 % (one outlier at 25 %) |
| Startup → first prompt (app_perf, 8 launches each) | median ~5.6 s | median ~5.4 s (in-process: first prompt drawn 2.6–3.7 s) |

End-to-end rounds alternated WPF and Avalonia. Run-to-run spread was about ±5 ms for both apps.

### What it took to get there (all measured)

1. **Renderer.** Glyphs are rasterised once into an atlas. A frame is 2–5 `drawAtlas` calls
   (instanced quads) on Avalonia's Skia GPU context. The UI thread only copies the viewport and
   builds a compact frame, with no allocations at steady state (tests check this).
2. **One frame in flight** instead of a UI-thread timer: the next frame is built once the render
   thread has drawn the previous one. The first attempt, `TopLevel.RequestAnimationFrame`, capped
   frames at 30 fps because Avalonia paces animation frames with a 15.6 ms dispatcher timer.
3. **DirectComposition instead of WinUI composition** (Avalonia's default). WinUI's
   commit-completion cadence added about 2 frames; switching cut echo → drawn from 33 ms to 4 ms.
4. **Composition swapchain** (`Win32PlatformOptions.UseCompositionSwapChain`).
   - Tracing each phase (`STERM_FRAME_TRACE` + the screen tool,
     `bench/perf/screen-latency/phases.py`) showed send → drawn ≈ 3 ms, but drawn → on screen ≈ 29 ms
     with DComp virtual surfaces.
   - The swapchain removes about one vblank: end to end went from ~44 to ~30 ms.
   - Other modes measured (end to end): WinUI 48, LowLatency 54, Redirection 78, WGL 80, Vulkan 85 ms.
5. **Frame pacing.** With the swapchain, Avalonia's render loop is no longer vblank-paced: a
   streaming pane drew 190 frames/s and the parser starved to 2.7 MB/s. Panes now build at most one
   frame per display refresh (`FramePacer`, using the DWM refresh period and a high-resolution
   waitable timer). A change after a quiet period is never delayed.

### Not better (yet)

- **On-screen latency is at parity, not better.** The remaining ~20 ms is presentation (DWM). See §8.
- **Memory:** the full Avalonia app uses about 45 MB more working set and 40 MB more private
  memory than the WPF app. The managed heap is small (2–22 MB); the extra is native: Skia/ANGLE,
  the GPU context, glyph atlas pages and fonts. See §5.

### After the Phase 3 feature ports (regression check)

The command-block and file-link layers were added to the renderer, so the in-app harness was run
back to back before and after that merge, on the same build settings and the same (busy) machine.
Absolute numbers are higher than in the gate table because of the machine load, but the difference
between the two runs is what matters here.

| Metric (Avalonia, median) | before blocks merge | after |
|---|---|---|
| Plain frame, UI build / render thread | 0.78 / 1.27 | 0.39 / 0.99 |
| 16-colour, UI / render | 0.59 / 1.84 | 0.31 / 1.24 |
| Highlight on (warm), UI | 4.95 | 2.33 |
| Wheel tick → drawn | 4.25 | 3.96 |
| Drag move → drawn | 3.16 | 2.94 |
| Echo → drawn | 4.59 | 4.91 |
| Streaming, highlight on (cache misses), UI | 10.88 | 13.28 |

Conclusion: no measurable regression. The blocks subagent measured "blocks on" at +0.1 ms per frame
in the headless harness.

### macOS and Linux (CI runners)

The same `--perf` harness runs on the GitHub-hosted macOS (Apple silicon VM) and Ubuntu (Xvfb)
runners. Example from macOS:
- plain frame: UI 0.14 ms + render thread 0.32 ms;
- highlight on: UI 0.69 ms;
- streaming with highlight: UI 2.2 ms;
- UI lock wait while streaming: 0.06 ms;
- parse rate: 66 MB/s;
- window opened 2.3 s after start.

Linux under Xvfb has no GPU, so it draws through the CPU fallback (`SoftwareBlitter`): about
2 ms per full frame on the render thread.

These runners have no real display: frames are paced at ~30 Hz (frame period 33 ms), so
"output → drawn" (66 ms) is meaningless there. These numbers prove the renderer (GPU on macOS,
CPU fallback on Linux) and the threading model work. They are **not** a latency measurement on
real Mac hardware.

The packaged app connected to its daemon and showed the first shell output:
- macOS `.app`: daemon at 1.3 s, window at 2.0 s, first shell output at 3.2 s;
- Linux publish folder: daemon at 1.0 s, window at 1.8 s, first output at 2.3 s.

The packaged app's memory after 20 s with one pane:
- macOS: 227 MB working set, 17 MB managed heap, 22 threads;
- Linux: 241 MB working set, 9 MB managed heap.

One unexplained number: the perf window on macOS CI once reported a 190 MB managed heap after a
full GC at the end of its perf sequence (Linux: 15 MB). The real app on macOS doesn't show this
(17 MB), so it is probably retained perf-scenario data. Not investigated further.

---

## 2. Architecture

```text
src/ShepherdTerm.Core          net10.0  terminal engine, IPC, services (unchanged semantics; now cross-platform)
src/ShepherdTerm.Daemon        net10.0  sterm-daemon: owns shells (ConPTY / Unix pty), survives app restarts
src/ShepherdTerm.Cli           net10.0  sterm CLI (+ hidden `sterm pty-exec` used on macOS)
src/ShepherdTerm               WPF      the shipping Windows app (unchanged apart from main merges)
src/ShepherdTerm.Rendering     net10.0  NEW: UI-agnostic GPU glyph-atlas renderer (SkiaSharp + HarfBuzz)
src/ShepherdTerm.Avalonia      net10.0  NEW: Avalonia app "ShepherdTermX" (Windows, macOS, Linux)
                               (+ net10.0-windows10.0.17763.0 on Windows hosts, for toasts)
tests/ShepherdTerm.Rendering.Tests      renderer pixel tests + perf
tests/ShepherdTerm.Avalonia.Tests       headless app tests (xunit v3 + Avalonia.Headless)
bench/perf/                    app_perf.py (startup), app_memory.ps1, screen-latency/ (end-to-end, Windows)
```

### Renderer (`ShepherdTerm.Rendering`)

- **`FrameBuilder`** (UI thread). It reads the viewport under `TerminalBuffer.LockForRead`, in place
  unless highlight rules need a copy. It produces a `TerminalFrame`: background runs, glyph
  instances, decorations (underline, strikethrough, links, search hits, selection), the cursor,
  block gutter and overlays. All of these are flat arrays reused frame to frame, so the steady state
  allocates nothing (guarded by tests with blocks on and off). Colours go through the theme, the
  256-colour palette and the minimum-contrast cache (`ArgbContrast`).
- **`GlyphAtlas`.** Each glyph is rasterised once per (codepoint, combining marks, style, cell span)
  into 1024² page surfaces, GPU-backed when a `GRContext` exists. It uses tight ink bounds, detects
  colour emoji, and has a white block for rectangles. Fonts come from `TerminalFonts`: the
  configured font, then monospace fallback, then a Nerd Font, then symbol/emoji. Cells are whole
  pixels (`CellMetrics`).
- **`AtlasRenderer`** (render thread). A frame is backgrounds plus glyphs plus decorations, drawn
  as instanced quads via `sk_canvas_draw_atlas` (P/Invoke, count parameter, no per-frame arrays):
  2–5 draw calls per frame. Rare overlay text (block toolbar, captions) uses plain Skia.
  `SoftwareBlitter` is the CPU fallback for raster canvases; it is pixel-equal to Skia's drawAtlas
  within rounding, and a test checks this.
- **`BlockLayout` / `FrameBuilder.Blocks` / `UiText`** handle the command-block gutter, collapse
  placeholders, sticky header, hover toolbar and file-link underlines, all inside the same frame.

### App (`ShepherdTerm.Avalonia`)

- **`TerminalView`** is the control. It handles input (`VtInput`: keys → VT, mouse reporting,
  bracketed paste), selection, blocks, file links, search reveal, quick keys and the context menu.
  It hosts one **composition custom visual** (`TerminalVisualHandler`), which draws the latest
  `TerminalFrame` on Avalonia's render thread through `ISkiaSharpApiLeaseFeature`.
- **Scheduling:** at most one frame in flight per pane, built when the render thread reports the
  previous one drawn, and at most once per display refresh (`FramePacer`: DWM period plus a
  waitable timer on Windows; the Avalonia render loop elsewhere).
- **Windows composition:** DirectComposition with `UseCompositionSwapChain` (`Program.cs`). The
  environment overrides `STERM_AVALONIA_COMPOSITION`, `STERM_AVALONIA_RENDERING` and
  `STERM_AVALONIA_SWAPCHAIN` exist for experiments and as a fallback.
- **View models** mirror WPF: `MainViewModel` (+ `.Pipe` for every `sterm` pipe command and the
  automation host, `.AutoSave`, `.Layouts`), `WorkspaceViewModel` and `SurfaceViewModel`. The
  daemon connect is non-blocking: panes appear at once and attach to the daemon, or to a local
  shell, when the connect finishes.
- **Window:** `MainWindow.axaml` provides the sidebar, tabs, toolbar, split host, overlay host,
  right panel, top banner and status bar. Features are partial classes
  (`MainWindow.Dashboard/Notifications/Search/SearchAll/Blocks/Palette/Settings/Layouts/Windows/Updates/QuickKeys`).
  They are wired in a single place, `MainWindow.Features.cs`.
- **`Platform/PlatformIntegration`** handles attention: taskbar flash (`FlashWindowEx`) on
  Windows; Dock bounce (`NSApp requestUserAttention`) and a Dock badge with the needs-you count on
  macOS. **`Platform/OsNotifications`**: Windows toast; macOS `osascript`; Linux `notify-send`.
  User text is always passed as separate arguments, never spliced into script text.
- **Shortcuts:** "primary" is Ctrl on Windows and Linux and Cmd on macOS for app shortcuts
  (`Terminal/Shortcuts.cs`). On macOS, Ctrl+letter always goes to the shell. Labels show ⌘ on Mac.

### Platform abstractions (Phase 2, Core/Daemon/CLI)

| Concern | Windows | macOS | Linux |
|---|---|---|---|
| Pseudo terminal (`IPseudoTerminal`) | `ConPtyTerminal` | `UnixPseudoTerminal`: openpty + `posix_spawn` through `sterm pty-exec` (setsid + controlling tty), `TIOCSWINSZ` | same, without the launcher |
| Pipes (`PipeEndpoint`) | named pipes with a current-user DACL | Unix socket in a short per-user dir (sun_path ≤ 104 bytes), `CurrentUserOnly` | same (≤ 108 bytes) |
| Process tree / agent detection | Toolhelp/WMI | `ps` | `/proc` |
| Idle time (`UserIdle`) | `GetLastInputInfo` | CoreGraphics | unknown (nothing counts as idle) |
| Data home (`ShepherdInstance`) | `%LOCALAPPDATA%\ShepherdTerm` | `~/Library/Application Support/ShepherdTerm` | `$XDG_DATA_HOME/ShepherdTerm` |
| Shell detection | pwsh/powershell/cmd | `$SHELL`, `/etc/shells` | same |
| Secrets (`SecretStoreService`) | DPAPI (current user), as before | plain value in a 0600 file (no Keychain yet) | same |
| Open file/URL | shell-execute | `open` | `xdg-open` |

Tests: Windows-only tests are tagged `[Trait("OS","Windows")]` and Unix-only tests
`[Trait("OS","Unix")]`. On Unix, CI runs `OS!=Windows`.

---

## 3. What was done, per phase

### Phase 1: spike and decision gate (done, passed)

The renderer, the spike window, the in-app perf harness, the WPF comparison harness, the
end-to-end screen-latency tool, the startup and memory scripts, and the latency work described
in §1.

### Phase 2: core portability (done)

`IPseudoTerminal` (ConPTY and Unix pty with resize), the macOS `pty-exec` launcher, `PipeEndpoint`
(named pipes → Unix sockets, with the macOS path-length limit), Unix process tree and agent
detection, idle time, per-OS data paths and Ghostty config, shell detection, secrets, file opener,
exe locator, OS-aware updates, and `net10.0` for Core, Daemon, CLI and tests. The Windows test
suite stays green; Unix tests (pty, sockets, process tree) run on macOS and Linux CI. A Unix-only
daemon bug was found and fixed: a client that connected and vanished could close the shared
listening socket.

### Phase 3: app parity on Windows (mostly done)

Done in the Avalonia app:
- **Workspaces and layout:** workspaces sidebar (filter, rename, close, status), tabs, splits
  (drag ratio, zoom, equalize, 2-column/grid layouts).
- **Agent status** (working / idle / needs you):
  - colours, spinner, "!" badge and needs-you pulse; never colour alone;
  - acknowledged state that stops the pulse on focus;
  - sounds, taskbar flash / Dock bounce, Dock badge.
- **Agent dashboard and timeline**, with the daily JSONL log.
- **Agent quick-key bar.**
- **Notifications:** panel, OS notifications and per-pane relays.
- **Command blocks (OSC 133):** gutter, toolbar, collapse, re-run (never presses Enter),
  navigation.
- **Links and search:** file links and URLs; in-pane search (now covers scrollback and searches a
  copy off the UI thread); search all panes.
- **Command palette**, with the same labels as WPF so `sterm palette run` scripts keep working.
- **Settings window:** all non-Teams, non-agent-chat cards.
- **Tool windows:** layout presets (save, manage, new workspace from preset, default layout),
  snippets, command history, logs, session vault, About, keyboard shortcuts.
- **Restore and resume:** session save, reattach, agent resume.
- **Update banner:** check on every OS; install only on Windows.
- **Automation and CLI:** every `sterm` pipe command, including `palette`, `search-all`,
  `pane text` and `send`.
- **Separate instances** with `--instance` / `--home`.
- **`main` merged** (1.1.5: quick-key bar, pulse stop on focus).

Teams stays WPF-only (experimental and hidden, as the brief allows). See §4.

### Phase 4: macOS build (done; unsigned; CI-verified, not hand-tested)

- `scripts/package-macos.sh [osx-arm64|osx-x64] [version]` builds `Shepherd Term.app`: the
  self-contained app, daemon and CLI in `Contents/MacOS`, an `.icns` built from the brand PNG,
  `Info.plist` (`com.talremez.shepherdterm`, macOS 12+), and a `ditto` zip.
- `.github/workflows/avalonia-port.yml` runs only on pushes to `avalonia-port`. It has a Windows
  job (solution plus all four test projects) and macOS (arm64) and Linux (x64) jobs:
  - build;
  - Core/daemon/CLI tests including the Unix pty and sockets;
  - renderer tests and headless Avalonia tests;
  - a GUI smoke run that opens a real window, starts a shell and saves its own screenshot;
  - the GPU perf harness;
  - a packaged-app smoke run (app → daemon → pty → shell);
  - artifacts: the `.app` zip, screenshots and test results.

  The existing `ci.yml` and `release.yml` workflows are unchanged.

**macOS signing and notarisation (not done; needs the owner's Apple account):**

1. An Apple Developer ID Application certificate in the CI keychain (`security import`).
2. `codesign --force --options runtime --timestamp --entitlements <file> --sign "Developer ID Application: …"`.
   Sign every Mach-O in `Contents/MacOS` (the app, `sterm-daemon`, `sterm`, the native `.dylib`s:
   libSkiaSharp, libHarfBuzzSharp, libAvaloniaNative), then the bundle. The .NET runtime needs the
   entitlements `com.apple.security.cs.allow-jit`, `allow-unsigned-executable-memory` and
   `disable-library-validation`.
3. Notarise with `xcrun notarytool submit … --wait` (App Store Connect API key as CI secrets), then
   `xcrun stapler staple "Shepherd Term.app"`.
4. Optionally build a `.dmg`.

Until this is done, users must right-click → Open (or remove the quarantine attribute with
`xattr -d com.apple.quarantine`) the first time.

---

## 4. Missing for parity

*(Status before the 2026-12-31 round; the current table is §0.2.)*

| Item | State | Notes |
|---|---|---|
| Teams forwarding / ask & answer / away toggle | WPF-only | Experimental and hidden in WPF. Core services are portable; the app glue (`TeamsNotificationBridge`, `TeamsPaneHost`, Settings card) needs porting. About 1 week. |
| Agent chat panel (OpenAI / Anthropic / MCP, `AgentRuntimeService`) | WPF-only | Large; decide whether it's still wanted. |
| In-app browser pane (WebView2 `BrowserControl`) | WPF-only | Not used by the main flows; Avalonia has no built-in web view. |
| Windows release and updater for the Avalonia app | missing | The updater installs the WPF zip and restarts `ShepherdTerm.exe`. A `ShepherdTermX` release zip (publish `-f net10.0-windows10.0.17763.0`) and updater support are needed before it can replace WPF. |
| macOS/Linux updates | check only | The banner opens the release page; nothing is downloaded. A Mac release asset (signed zip/dmg) and Sparkle-style install are future work. |
| Linux packaging | missing | Only a publish folder (CI); no AppImage/deb/rpm. |
| Settings "Reset to defaults" | differs | Fills the form and writes on Save (WPF wrote immediately). |
| Scroll speed "use the Windows setting" | missing | Default is 3 lines per notch. |
| Logs window sorting | simpler | Fixed-column list instead of a sortable grid. |
| macOS toast click | limited | Notifications via `osascript` can't bring the app forward when clicked; a native `UNUserNotificationCenter` binding would (needs a signed app). |
| Visual polish | partial | Fluent dark theme tuned to the WPF colours; not pixel-identical to WPF (fonts, spacing, some icons). |

---

## 5. Known bugs and risks

- **Memory:** about +45 MB working set / +40 MB private vs WPF (§1). This is native GPU, ANGLE
  and Skia memory, not the managed heap. Next steps: cap atlas pages, trim Skia's resource cache,
  and check what ANGLE/D3D11 holds per swapchain.
- **Highlight rules while streaming:** 7–13 ms UI build per frame when every new row misses the
  regex cache. WPF is worse (16–43 ms), but this is now the largest UI-thread cost. The fix lives in
  Core (`HighlightRowCache` / cheaper regexes) and helps both apps.
- **Composition swapchain** is a newer Avalonia option, and the latency gains depend on it. It is
  configurable (`STERM_AVALONIA_SWAPCHAIN=0`), but it hasn't had wide hardware coverage: one AMD iGPU was tested by
  hand, and Windows CI doesn't run the GUI.
- **Frame pacing off Windows** uses Avalonia's own render loop. Real
  60/120 Hz ProMotion behaviour is untested.
- **macOS input is untested by hand:** Option-as-Meta, dead keys, IME composition, trackpad
  momentum scrolling, Cmd-shortcut collisions with shell apps. The key mapping follows the rules
  (Cmd = app, Ctrl = shell), but nobody has typed into it on a Mac.
- **Unix pty under real user shells** (zsh with oh-my-zsh, fish) is tested only through CI's
  default shells and unit tests.
- **Windows toasts** exist only in the `net10.0-windows10.0.17763.0` build. The plain `net10.0`
  Windows build shows no toasts (by design; the release must publish the Windows framework).
- **Flaky tests:**
  - WPF `RenderSchedulingTests.BurstOfOutput_RendersOneFrame` failed once under heavy machine
    load and passed 3 out of 3 on re-run. It is a wall-clock test and WPF code was unchanged.
  - Two failures that looked flaky on macOS CI were real bugs, both now fixed and covered by tests:
    the daemon's Unix listener could close when a client vanished, and raster glyph atlases were
    shared across threads.
- **Daemon hop:** going through the daemon adds about 2–4 ms of IPC per keystroke echo, the same
  as WPF.

---

## 6. What was verified where

*(Before the 2026-12-31 round; see §0.2 and §0.3 for the current state.)*

| | Windows (this machine, by hand) | macOS CI (`macos-latest`, arm64) | Linux CI (`ubuntu-latest`, Xvfb) |
|---|---|---|---|
| Solution build, warning-free | ✔ (incl. WPF) | Avalonia app + tests | Avalonia app + tests |
| Core/daemon/CLI tests | ✔ 2833 | ✔ (`OS!=Windows`; incl. Unix pty, sockets, daemon IPC) | ✔ |
| WPF UI tests | ✔ 208 | n/a | n/a |
| Renderer tests | ✔ 50 | ✔ | ✔ (GPU path n/a: CPU blitter) |
| Avalonia headless tests | ✔ 116 | ✔ | ✔ |
| Real window opens, shell runs, own screenshot saved | ✔ (looked at the screenshots) | ✔ (file saved; content checked by ink statistics only, not by eye) | ✔ (same) |
| GPU perf harness | ✔ (numbers in §1) | ✔ (VM numbers, §1) | ✔ |
| Packaged app → daemon → shell | ✔ (publish folder) | ✔ `.app`: daemon connected, `pty-exec` → shell output | ✔ publish folder |
| `.app` bundle built | n/a | ✔ (unsigned zip artifact) | n/a |
| End-to-end on-screen latency | ✔ | ✘ | ✘ |
| Hands-on use (typing, mouse, IME, Retina) | partly (scripted input, screenshots) | ✘ **untested** | ✘ **untested** |
| Signing / notarisation | n/a | ✘ not done | n/a |

---

## 7. How to build and run

Prerequisite: .NET 10 SDK.

**Windows**

```powershell
dotnet build ShepherdTerm.sln                     # WPF + Avalonia + all tests, warning-free
dotnet run --project src/ShepherdTerm.Avalonia -f net10.0-windows10.0.17763.0 -- --instance dev --home $env:TEMP\sterm-dev
# release-like folder (app + daemon + CLI side by side)
dotnet publish src/ShepherdTerm.Avalonia -c Release -f net10.0-windows10.0.17763.0 -r win-x64 -o dist\ava
dotnet publish src/ShepherdTerm.Daemon   -c Release -r win-x64 -o dist\ava
dotnet publish src/ShepherdTerm.Cli      -c Release -r win-x64 -o dist\ava
dist\ava\ShepherdTermX.exe --instance dev --home %TEMP%\sterm-dev
```

Always use a separate `--instance`/`--home` next to an installed Shepherd Term; the app starts its
own daemon for that instance.

**macOS**

```bash
dotnet build src/ShepherdTerm.Avalonia -c Release
dotnet build src/ShepherdTerm.Daemon -c Release      # the dev build finds the sibling daemon
src/ShepherdTerm.Avalonia/bin/Release/net10.0/ShepherdTermX --instance dev --home /tmp/sterm-dev
bash scripts/package-macos.sh osx-arm64              # -> dist/macos-osx-arm64/Shepherd Term.app + zip
```

**Linux**

```bash
for p in src/ShepherdTerm.Avalonia src/ShepherdTerm.Daemon src/ShepherdTerm.Cli; do
  dotnet publish $p -c Release -r linux-x64 --self-contained false -o dist/linux-x64; done
dist/linux-x64/ShepherdTermX --instance dev --home /tmp/sterm-dev
```

**Tests**

```bash
dotnet test tests/ShepherdTerm.Tests --filter "Category!=Live&Status!=KnownBug"            # Windows
dotnet test tests/ShepherdTerm.Tests --filter "Category!=Live&Status!=KnownBug&OS!=Windows" # macOS/Linux
dotnet test tests/ShepherdTerm.UiTests                                                     # WPF (Windows)
dotnet test tests/ShepherdTerm.Rendering.Tests --filter "Category!=Perf"
dotnet test tests/ShepherdTerm.Avalonia.Tests
```

**Perf:** `ShepherdTermX --perf render,scroll,drag,echo,contention,memory --instance perf --home <temp>`.
On Windows, end to end: `dotnet run --project bench/perf/screen-latency -c Release -- --app <exe>` (it
captures only the window it started).

---

## 8. Remaining work (estimate, one engineer)

*(Written before the 2026-12-31 round. Done since then:*
- *agent chat;*
- *macOS signing scripts, Mac release assets and updater links;*
- *the memory pass;*
- *the Linux tarball.*

*Teams was dropped. See §0.7 and §0.8.)*

| Work | Estimate |
|---|---|
| Hands-on macOS pass on real hardware: keyboard/IME/Option-as-Meta, trackpad, Retina rendering, shell profiles, Dock/notifications, fixes | 1–2 weeks |
| Signing + notarisation in CI, Mac release asset, Windows `ShepherdTermX` release zip + updater support | ~1 week |
| Dogfooding the Avalonia app on Windows side by side with WPF (separate instance) and fixing what comes up | 1–2 weeks (calendar) |
| Teams port (if kept) | ~1 week |
| Agent chat panel (if kept) | 1–2 weeks |
| Memory reduction (atlas page cap, Skia cache limits) | 2–4 days |
| Startup (ReadyToRun/trim of the Avalonia app, lazy feature init) | 2–3 days |
| Linux packaging (AppImage or deb) | 2–3 days |
| Lower on-screen latency: per-pane swapchain with a waitable present, or render-on-wake in Avalonia's loop | 1–2 weeks, research |

Total to replace WPF on Windows and ship a signed macOS preview: **about 4–6 weeks**. Add 2–3
weeks if Teams and agent chat must come along.

---

## 9. Recommendation

*(Earlier recommendation; the current one is §0.8.)*

- **Don't replace the WPF app yet. Do continue with Avalonia: it is the right base.** It met the
  performance bar:
  - it is much faster than WPF on everything the app controls (frame build, scrolling, dragging,
    lock contention, parse throughput under rendering);
  - it is at parity where the OS compositor dominates (keystroke → screen);
  - it runs on all three OSes from one code base, with the same Core and daemon.
- **Next steps, in order:**
  1. **Ship nothing to users from this branch yet.** First get one week of real use of `ShepherdTermX`
     on Windows next to WPF (separate instance), plus a hands-on pass on a real Mac.
  2. **Sign and notarise**, add release assets for `ShepherdTermX` (Windows zip, macOS zip/dmg),
     and teach the updater about them.
  3. **Release a "macOS preview"** (Avalonia) while Windows keeps WPF. Switch Windows to Avalonia
     after the dogfooding window, once Teams has a decision (port or drop) and memory is closer to
     WPF.
  4. **Then work on on-screen latency** (§8), the one place left where Avalonia is only equal.
