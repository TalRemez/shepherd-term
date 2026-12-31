# Shepherd Term on Avalonia: port report

Branch `avalonia-port`. Nothing from this branch has been merged into `main`, tagged or released. The
WPF app still builds, its tests still pass, and it remains the shipping Windows app.

Contents: 1. decision gate · 2. architecture · 3. done per phase · 4. missing for parity · 5. known
bugs and risks · 6. what was verified where · 7. build and run · 8. remaining work · 9. recommendation.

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
