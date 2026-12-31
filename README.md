# Shepherd Term

[![CI](https://github.com/TalRemez/shepherd-term/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/TalRemez/shepherd-term/actions/workflows/ci.yml)

A dark, keyboard-first terminal multiplexer for Windows, built natively with WPF + ConPTY, and designed for working alongside AI coding agents (Claude Code, Codex, …): workspaces, tabs, split panes, sessions that survive restarts, and notifications when an agent needs you. The app is **Shepherd Term** (`ShepherdTerm.exe`); its command line is **`sterm`**.

Shepherd Term is a fun family project: I built it for my own agent-heavy days and for a few close friends. Missing something? [Add it to the wishlist](https://github.com/TalRemez/shepherd-term/issues/new?template=feature-wish.yml) and I'll build it as quickly as I can.

**Website:** https://talremez.github.io/shepherd-term/ (source in [`site/`](site/README.md))

> Formerly **cmux for Windows**; a fork of [mkurman/cmux-windows](https://github.com/mkurman/cmux-windows) with many fixes and additions (terminal emulation fixes, Unicode/Nerd Font support, a large test suite). `main` is the current version; `upstream-main` mirrors the original project. Coming from cmux? See [Upgrading from cmux](#upgrading-from-cmux).

> The experimental Microsoft Teams integration was removed in 1.2.0; the code is kept on the `teams-experimental` branch (tag `teams-before-removal`).

> 🤖 **Are you an AI agent?** Read [`AGENTS.md`](AGENTS.md) instead. It has the architecture map, exact commands, and the rules for working in this repo.

---

## Contents

- [Features](#features)
- [Install](#install)
- [First five minutes](#first-five-minutes)
- [Keyboard shortcuts](#keyboard-shortcuts)
- [The `sterm` CLI](#the-sterm-cli) (and [Automation](#automation))
- [Notifications from AI agents](#notifications-from-ai-agents)
- [Agent status colors](#agent-status-colors) (and [Agent attention](#agent-attention))
- [Agent dashboard](#agent-dashboard)
- [Agent quick keys](#agent-quick-keys)
- [Restart & resume](#restart--resume)
- [Search all panes](#search-all-panes)
- [Layout presets](#layout-presets)
- [Highlighting](#highlighting)
- [Command blocks and file links](#command-blocks-and-file-links)
- [Configuration and where files live](#configuration-and-where-files-live)
- [Troubleshooting](#troubleshooting)
- [Development](#development)
- [How it works](#how-it-works)
- [License](#license)

---

## Features

| Problem | Feature | How |
|---|---|---|
| Too many projects and shells | **Workspaces + surfaces (tabs)** | `Ctrl+N` workspace, `Ctrl+T` tab, `Ctrl+1..9` to switch |
| One terminal is never enough | **Split panes** | `Ctrl+D` split right, `Ctrl+Shift+D` split down |
| Which agent needs me? | **Agent status colors**: panes, tabs and workspaces turn red (needs you, flashing), blue (working) or dark (idle), with symbols for color-blind users | Automatic; exact with `sterm hook` |
| Claude Code keys that are awkward to type (or eaten by the terminal) | **Agent quick keys**: a slim button bar at the bottom of Claude Code panes: `Ctrl+B` (background), `Ctrl+X Ctrl+S` (send now), `Esc`, `Shift+Tab` | Automatic while the agent runs; Settings → Agent → Agent quick keys |
| Missing an agent waiting for input | **Agent notifications** (OSC 9/99/777, `sterm notify`), unread tracking, questions (`sterm ask`) | `Ctrl+I` notifications, `Ctrl+Shift+U` jump to latest unread |
| Losing sessions on restart/crash | **Session daemon + persistence**: shells keep running when the window closes | Automatic |
| Finding what you ran | **Command logs + history picker**, transcripts, Session Vault | `Ctrl+Shift+L`, `Ctrl+Alt+H`, `Ctrl+Shift+V` |
| "Which agent printed that error?" | **Search all panes**: scrollback of every pane in every workspace, regex optional | `Ctrl+Alt+F` |
| Setting up the same agents every day | **Layout presets**: save a workspace's splits, folders, shells and startup commands (`claude`) and recreate it | Workspace menu → *Save layout as preset…* / *New workspace from preset…* |
| Fancy prompts render as boxes | **Nerd Font / emoji / CJK aware** rendering with automatic font fallback | Automatic |
| Scripting the UI | **Named-pipe CLI** (`sterm`) | `sterm workspace create`, `sterm split right`, … |
| Where did that command start, did it fail? | **Command blocks** (Warp-style, from OSC 133): ✓ / ✗ + exit code per command, copy output, collapse, re-run, sticky command header | Automatic with shell integration; `Ctrl+Shift+↑/↓` jump |
| Jumping from an error to the file | **Clickable file paths**: `C:\…`, `/c/…`, `src/foo.cs:12:5`, `Foo.cs(12,5)` open in VS Code / Cursor / your editor | `Ctrl+click` |
| Agent output is a wall of one color | **Highlight rules**: tool calls, diffs, errors, paths, durations colored (color-blind-safe palette) | On by default; Settings → Highlighting |
| Personal taste | Themes, fonts, cursor, pane header color, Ghostty config import | `Ctrl+,` |

---

## Install

### Download the latest release (no .NET needed)

Releases are self-contained: you don't need the .NET SDK or runtime.

```powershell
irm https://raw.githubusercontent.com/TalRemez/shepherd-term/main/scripts/install-release.ps1 | iex
```

or download [`scripts/install-release.ps1`](scripts/install-release.ps1) and run `powershell -ExecutionPolicy Bypass -File install-release.ps1 -Launch`. It downloads `ShepherdTerm-<version>-win-x64.zip` from the [latest release](https://github.com/TalRemez/shepherd-term/releases/latest), **verifies its SHA-256** against the published `.sha256` file (it refuses to install on a missing or wrong checksum), and installs it like `install.ps1` below: `%LOCALAPPDATA%\Programs\ShepherdTerm`, user `PATH`, Start Menu shortcut. Options: `-Version 1.2.3`, `-Repository owner/name` (forks), `-InstallDir`, `-NoPath`, `-NoShortcut`, `-DesktopShortcut`, `-Launch`, `-Force` (stops a running Shepherd Term and its daemon: **closes open Shepherd Term shells**), `-UninstallLegacyCmux` (see [Upgrading from cmux](#upgrading-from-cmux)).

You can also unzip a release by hand anywhere and run `ShepherdTerm.exe`.

**Updates:** Shepherd Term checks GitHub for a newer release 30 s after startup and once a day (Settings → Behavior → Updates; *Help → Check for Updates Now* any time). When there is one, a small notice offers **Update**, **Release notes** or **Skip this version**. Nothing is installed until you click Update: Shepherd Term then downloads the zip, verifies the SHA-256, closes, replaces its files and restarts. If background sessions are running it asks first: *updating restarts background sessions; agents will be closed, and you can resume them after* (see [Restart & resume](#restart--resume)). Help → About shows the running version.

### Requirements (build from source)

- Windows 10 or 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build: `winget install Microsoft.DotNet.SDK.10`
- WebView2 Runtime (already present on Windows 11; needed for the browser pane)
- Recommended: a [Nerd Font](https://www.nerdfonts.com/) if your prompt uses icons (oh-my-posh, Starship). Shepherd Term finds an installed Nerd Font automatically.

### Build and install from source

```powershell
git clone https://github.com/TalRemez/shepherd-term.git
cd shepherd-term
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -Launch
```

The script:

1. builds the app (`ShepherdTerm.exe`), CLI (`sterm.exe`) and session daemon (`sterm-daemon.exe`);
2. installs them to `%LOCALAPPDATA%\Programs\ShepherdTerm`;
3. adds that folder to your user `PATH` (open a new terminal to use `sterm`);
4. creates a **Shepherd Term** Start Menu shortcut.

Options: `-InstallDir <path>`, `-Configuration Debug`, `-NoPath`, `-NoShortcut`, `-DesktopShortcut`, `-Launch`, `-Force` (see below), `-ClaudeHooks` (next step), `-UninstallLegacyCmux` (see [Upgrading from cmux](#upgrading-from-cmux)).

### Connect Claude Code (recommended)

If you use Claude Code, connect it once so Shepherd Term knows exactly when Claude works, waits or needs you, and can resume the right session after a restart:

```powershell
sterm integrate claude --bell
```

or add `-ClaudeHooks` to the install command, or use **Settings → Notifications → Claude Code integration → Install**. It adds five async `sterm hook` entries to `~/.claude/settings.json` (a backup is made first, only Shepherd Term's entries are touched, running it again changes nothing) and, with `--bell`, asks Claude Code to ring the terminal bell when it needs you. Details: [Claude Code](#claude-code). Codex: `sterm integrate codex`.

### Updating a source install

```powershell
git pull
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -Force -Launch
```

**Important:** the background `sterm-daemon.exe` keeps your shells alive after the window closes, so it keeps running old code after an update until it's stopped. `-Force` stops Shepherd Term and the daemon from the install folder before copying. This **closes any open Shepherd Term shells**. Without `-Force`, the script refuses to install while Shepherd Term is running.

### Upgrading from cmux

Shepherd Term used to be called **cmux for Windows** (1.0.x). The rename changed the names of everything, so cmux's built-in updater can't install 1.1.0; install it once with `install-release.ps1` (or `install.ps1` from source). Nothing of yours is lost:

- **Side by side by default.** The new install goes to `%LOCALAPPDATA%\Programs\ShepherdTerm`; the old `%LOCALAPPDATA%\Programs\cmux` is left alone and both can run.
- **Your data is copied, never moved.** On its first start Shepherd Term copies `%LOCALAPPDATA%\cmux` (settings, sessions/restore state, layout presets, snippets; not the logs) into `%LOCALAPPDATA%\ShepherdTerm`, if that folder doesn't exist yet. The old folder stays as a backup.
- **Old hooks keep working.** Panes get both the new `STERM_*` variables and the old `CMUX_*` ones, `sterm` reads either, the app also answers on the old `cmux` pipe while no cmux app is running, and installs ship a deprecated `cmux.exe` (a copy of `sterm.exe`). Run `sterm integrate claude` (and `sterm integrate codex`) once: it **replaces** the `cmux hook` entries with `sterm hook` ones instead of adding a second set.
- **Switch over completely** with `-UninstallLegacyCmux` (e.g. `install-release.ps1 -UninstallLegacyCmux -Launch`): it stops cmux and its daemon from the old install folder (**open cmux shells close**; layouts come back through [Restart & resume](#restart--resume)), removes that folder, its Start Menu/desktop shortcuts, its PATH entry and Startup entries (replaced by Shepherd Term ones), and re-runs `sterm integrate` for hooks that still call cmux. `%LOCALAPPDATA%\cmux` is kept.

### Uninstall

1. Quit Shepherd Term, then stop the daemon: `Stop-Process -Name sterm-daemon`
2. Delete `%LOCALAPPDATA%\Programs\ShepherdTerm` and the Start Menu shortcut (`%APPDATA%\Microsoft\Windows\Start Menu\Programs\Shepherd Term.lnk`)
3. Remove `%LOCALAPPDATA%\Programs\ShepherdTerm` from your user `PATH`
4. Optional: delete your data in `%LOCALAPPDATA%\ShepherdTerm` (settings, sessions, logs; see [below](#configuration-and-where-files-live))

---

## First five minutes

1. Launch **Shepherd Term** from the Start Menu (or run `ShepherdTerm`).
2. `Ctrl+N` to create a workspace for a repo.
3. `Ctrl+T` for another tab; `Ctrl+D` / `Ctrl+Shift+D` to split.
4. `Ctrl+Shift+P` opens the command palette for everything else.
5. `Ctrl+,` opens Settings: theme, font, cursor, default shell, agent status and notifications.

Close the window whenever you like: your shells keep running in the daemon and reattach next time.

---

## Keyboard shortcuts

**Workspaces**: `Ctrl+N` new · `Ctrl+1..8` jump · `Ctrl+9` last · `Ctrl+Shift+W` close · `Ctrl+Shift+R` rename · `Ctrl+B` toggle sidebar

**Surfaces (tabs)**: `Ctrl+T` new · `Ctrl+W` close · `Ctrl+Shift+]` / `Ctrl+Shift+[` next/previous · `Ctrl+Tab` / `Ctrl+Shift+Tab` cycle

**Panes**: `Ctrl+D` split right · `Ctrl+Shift+D` split down · `Ctrl+Alt+Arrow` focus neighbour · `Ctrl+Shift+Z` zoom

**Command blocks**: `Ctrl+Shift+↑` / `Ctrl+Shift+↓` previous/next command · `Ctrl+click` a file path to open it · palette: *Copy Last Command Output*

**Productivity**: `Ctrl+Shift+P` command palette · `Ctrl+Shift+F` search · `Ctrl+Alt+F` search all panes · `Ctrl+Shift+L` command logs · `Ctrl+Shift+V` session vault · `Ctrl+Alt+H` history picker · `Ctrl+I` notifications · `Ctrl+Shift+U` latest unread · `Ctrl+Shift+G` agent dashboard · `Ctrl+,` settings

**In the terminal**: `Ctrl+C` copies when text is selected, otherwise interrupts · `Ctrl+V` / `Shift+Insert` paste · `Ctrl+Backspace` delete word · `Ctrl+←/→` word movement · `Alt+<key>` is sent as Meta to the shell

---

## The `sterm` CLI

The CLI talks to the running app over a named pipe (`\\.\pipe\sterm`).

```powershell
sterm notify --title "Claude Code" --body "Waiting for input"
sterm notify --update "Tests passed, starting the build" [--title "Claude Code"]   # an update: doesn't mark the pane as needing you
sterm ask --title "Claude Code" --body "Deploy now?"   # a question: marks the pane as needing you
sterm state needs-input                     # this pane's agent status: working | idle | needs-input | clear
sterm hook --agent claude < payload.json    # for agent hooks: event -> status, records the session id (silent)
sterm integrate claude --bell               # connect Claude Code (hooks + bell); --status, --remove, --no-bell
sterm integrate codex                       # connect Codex (notify in ~/.codex/config.toml); --status, --remove
sterm workspace list
sterm workspace create --name "My Project" [--preset "3 Claude agents"]
sterm workspace select --index 0
sterm surface create
sterm split right
sterm split down
sterm status
sterm --help
```

If you see *"Shepherd Term is not running?"*, start the app first. (`sterm integrate` doesn't need the app.)

### Automation

Scripts (demos, recordings, your own tooling) can drive Shepherd Term without touching the keyboard.
Each command prints JSON and exits 1 on an error reply:

```powershell
sterm workspace create --name "Agents" --preset "3 Claude agents"
#   {"ok": true, "id": "…", "name": "Agents", "paneIds": ["…", "…", "…"], "panes": [{"id": "…", "name": "claude 1", …}, …]}
sterm pane list [--workspace "Agents" | --workspace-id <id>]   # panes of that workspace's tab + agent state (Working / Idle / NeedsInput)
sterm palette list                          # every command-palette entry
sterm palette run "Agent dashboard"         # exact title or unique case-insensitive prefix ("agent dash")
#   {"ok": true, "ran": "Agent dashboard"}  or  {"ok": false, "error": "Ambiguous command: Toggle", "candidates": [...]}
sterm search-all "redis"                    # open Search all panes with this query
sterm focus --pane <id>                     # select that pane's workspace and tab, focus the pane
sterm focus --workspace "Agents"            # or a 1-based index, or a workspace id
sterm send --pane <id> --text "yes" --enter # type into a pane
```

`sterm send` types safely: control characters are stripped (no escape sequences or
key chords), newlines become spaces, and `--enter` is a separate Enter ~150 ms later (agents treat
text + Enter in one chunk as a paste). `--enter` alone presses Enter. Palette entries run on the UI
thread exactly as if picked in the palette (toggles toggle: run "Agent dashboard" again to close it).
The [demo kit](demo/README.md) records the teaser video with nothing but these commands.

---

## Notifications from AI agents

Shepherd Term raises a notification (sidebar badge, notification panel, Windows toast) when:

- a program prints an OSC notification sequence (`OSC 9`, `OSC 99`, `OSC 777;notify`), as many agent CLIs do; or
- something runs `sterm notify` or `sterm ask`.

Inside a Shepherd Term pane, `sterm notify`/`sterm ask` are attributed to that pane (Shepherd Term sets `STERM_PANE_ID` in every shell it starts).

An **update** tells you what an agent is doing without waiting for an answer: `sterm notify --update "Tests passed, starting the build"`, or an OSC notification whose title or text starts with `[update]` (e.g. `ESC ] 777;notify;[update] Claude Code;Tests passed BEL`; the marker is removed). It shows like any notification but doesn't mark the pane as needing you.

### Claude Code

Run `sterm integrate claude --bell` once (or **Settings → Notifications → Claude Code integration → Install**, or `scripts\install.ps1 -ClaudeHooks`). It adds one hook command for five events to `~/.claude/settings.json` (or `%CLAUDE_CONFIG_DIR%\settings.json`), with the path of the installed `sterm.exe`:

```json
{
  "preferredNotifChannel": "terminal_bell",
  "hooks": {
    "SessionStart":     [ { "hooks": [ { "type": "command", "command": "\"C:/Users/you/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude", "async": true, "timeout": 10 } ] } ],
    "UserPromptSubmit": [ { "hooks": [ { "type": "command", "command": "\"C:/Users/you/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude", "async": true, "timeout": 10 } ] } ],
    "Notification":     [ { "hooks": [ { "type": "command", "command": "\"C:/Users/you/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude", "async": true, "timeout": 10 } ] } ],
    "Stop":             [ { "hooks": [ { "type": "command", "command": "\"C:/Users/you/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude", "async": true, "timeout": 10 } ] } ],
    "SessionEnd":       [ { "hooks": [ { "type": "command", "command": "\"C:/Users/you/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude", "async": true, "timeout": 10 } ] } ]
  }
}
```

`sterm hook` reads the event Claude Code passes on stdin, colors the pane (see [Agent status colors](#agent-status-colors)), raises a notification when Claude needs you, and remembers which Claude session runs in the pane.

- **Why async:** starting `sterm.exe` takes up to a second. A synchronous hook would make Claude wait that long on every event; with `"async": true` Claude carries on at once and the pane updates a moment later.
- **Why only five events:** every hook is a new process. `PreToolUse` / `PostToolUse` would start one per tool call for little gain; the prompt (working), `Notification` (needs you), `Stop` (idle) and session start/end are what the status needs.
- **The bell (`--bell`, the Settings checkbox):** sets `"preferredNotifChannel": "terminal_bell"`, so Claude Code rings the bell when it needs you; Shepherd Term turns a bell from a pane you're not looking at into "needs you" (see [Agent attention](#agent-attention)). The previous value is remembered in Shepherd Term's settings and put back by `--no-bell`, `--remove` or unticking the box.
- **Safe edits:** the file is parsed as JSON (unknown keys and your other hooks, events and matchers stay as they are), backed up to `settings.json.sterm-bak-<timestamp>` before every write, and replaced atomically. A file that isn't valid JSON is refused, not touched. Comments and trailing commas are accepted when reading, but the file is written back as plain JSON (the backup keeps them). Installing twice changes nothing; **Remove** removes only commands containing `sterm.exe" hook` or `sterm hook`, and the `cmux hook` ones cmux installed before the rename (Install **replaces** those with the `sterm hook` entry, so you never get two sets).
- **Status:** `sterm integrate claude --status` or the Settings card says *Hooks installed ✓ (5 events, async)*, *Not installed*, *Installed, but pointing at a different sterm.exe* (an old install, a dev build or the old cmux.exe: **Repair** / run it again), or *Custom hook found* (a hook command of yours mentions sterm or cmux; left alone).

`sterm hook` is silent (prints nothing) and always exits 0, also when Shepherd Term isn't running or the hook runs outside Shepherd Term, so it never gets in Claude's way. It never stores or forwards the prompt, tool input or transcript: only the event name, the session id, the working directory and, for `Notification`, the message Claude shows you.

Hooks run inside the pane's shell, so `STERM_PANE_ID` ties them to the right pane.

Any other tool works the same way: call `sterm notify` / `sterm ask` / `sterm state` from its hook or completion command (Codex: `sterm integrate codex` writes `notify = ["<sterm.exe>", "hook", "--agent", "codex"]` into `~/.codex/config.toml`, unless another notify program is already set, which Codex allows only one of; the JSON Codex passes as an argument is read like stdin).

---

## Agent status colors

Every agent pane, tab and workspace shows what its agent is doing, so you can see at a glance which one needs you:

| State | Pane | Tab / sidebar | Means |
|---|---|---|---|
| **Needs you** | red header line and border, pulsing | red dot with **!**, pulsing; the workspace flashes | the agent asked something (notification, `sterm ask`, a bell from a pane you're not looking at, or the hook said so) |
| **Working** | blue header line and border | blue dot with a spinner (a still ⟳ when Windows animations are off) | the agent printed output in the last 3 s, reported progress (`OSC 9;4`), or the hook said so |
| **Idle** | dark line under the header | dark dot with an outline | an agent runs in the pane but is quiet |
| *(nothing)* | today's look | no dot | a plain shell, or the agent exited (the shell drew its prompt again) |

Colors are never the only cue: working has a spinner, needs-you has a **!** and pulses in brightness (40 % → 100 %), and tooltips and screen readers say the state. The sidebar tooltip counts the panes ("2 panes need you · 1 working · 1 idle"), the status bar shows "● 2 need you · 1 working", and when a pane starts needing you while Shepherd Term isn't focused the taskbar button flashes. A workspace stops flashing once you focus the pane that needs you; the pane stays red until you type into it or the agent moves on.

**Exact states come from hooks.** Without hooks Shepherd Term guesses from output, notifications and the agent process; with the [`sterm hook`](#claude-code) setup above it knows exactly (prompt or tool use = working, `Notification` = needs you, `Stop` = idle, `SessionEnd` = back to guessing). A hook report wins over the guesses until the next report or 10 minutes without output. From any script: `sterm state working|idle|needs-input|clear`.

**Settings → Notifications → Agent status:** turn the colors, symbols, tab dots and status-bar counts on or off (all on by default), set the "working" window, and pick the colors: *Default (blue / black / red)*, *Color-blind friendly (blue / grey / yellow)*, or your own three colors.

### Agent attention

**Settings → Notifications → Agent attention** decides what marks a pane "needs you" and what Shepherd Term does about it. Everything is on by default except where noted; a settings.json from an older Shepherd Term gets these defaults.

Sources:

| Option | Default | Notes |
|---|---|---|
| Notifications from panes (OSC 9/99/777, `sterm notify`/`ask`) | on | The notification itself still shows in the panel either way |
| Claude Code / Codex hooks (`sterm hook`) | on | Off: hook state reports and the hook's notification are ignored (the session id for resume is still recorded) |
| ↳ Hook "needs your input" also creates a Shepherd Term notification | on | Feeds the notification panel, badge and toast |
| Terminal bell (BEL) from a pane you're not looking at | on | Pair it with `sterm integrate claude --bell` |
| ↳ …even from the focused pane | **off** | A bell while Shepherd Term is active and the pane is visible still marks it |
| Bell debounce | 2 s | Agents may ring several times in a row; bells within this window of the last one that counted are one event, so a burst doesn't re-flash or re-mark a pane you just answered |

Actions: pulse the pane, flash the workspace in the sidebar, flash the taskbar button until you switch to Shepherd Term, pop Shepherd Term up without taking keyboard focus (all on), and **Play a sound** (Windows "Exclamation", at most once every 5 s; off by default).

---

## Agent dashboard

All your agents in one list, across every workspace: `Ctrl+Shift+G`, the dashboard button in the toolbar, or **Agent dashboard** in the command palette (`Ctrl+Shift+P`). It opens as a panel on the right.

- **Header:** "2 need you · 3 working · 1 idle".
- **One row per pane that has or had an agent:** the same status badge as the pane header (red **!** pulsing = needs you, blue spinner = working, dark dot = idle), *workspace / pane*, the agent (Claude / Codex) and the first 8 characters of its session id, the folder and the workspace's git branch, how long ("waiting for 3 min", "working for 12 min", "idle since 14:02"), and the last notification or question (shortened).
- **Order:** needs you first (longest waiting on top), then working, then idle, then panes whose agent exited.
- **Click a row** (or Enter) to jump to that pane: its workspace and tab are selected and the pane is focused. Each row also has **Open timeline** and **Copy resume command** (when the agent's session id is known; uses your resume command templates from Settings).

The list updates live on the same 400 ms cadence as the status colors, only while the panel is open.

### Agent timeline

Each pane keeps a timeline of its agent's last 500 events: status changes with their cause (*hook*, *output*, *bell*, *notification*, *input*, *shell prompt*), notifications and questions (title and a shortened body), answers typed locally (never the answer text), resume after a restart, and agent session start / end. Open it from a dashboard row, from the pane header's right-click menu (**Agent timeline…**) or **Agent timeline (focused pane)** in the command palette. Newest first, an icon per event type, a type filter and **Copy as text**.

Timelines are also appended to `%LOCALAPPDATA%\ShepherdTerm\logs\agent-timeline\<date>.jsonl` (one JSON object per line), kept 14 days. They contain no prompt or answer text: notification text is cut to one short line with secrets redacted and URLs reduced to their host, and session ids are shortened.

**Settings → Agent → Agent dashboard:** show the toolbar button, save timelines to disk, and how many days to keep them (all on by default; 0 days = keep forever).

---

## Agent quick keys

While Claude Code runs in a pane, a slim bar of buttons sits along the bottom of that pane:

| Button | Sends | In Claude Code |
|---|---|---|
| `Ctrl+B` | `0x02` | Move the running command or agent to the background |
| `Ctrl+X Ctrl+S` | `0x18`, then `0x13` | Send now: the queued messages and the draft, without waiting for Claude to finish |
| `Esc` | `ESC` | Interrupt |
| `Shift+Tab` | `ESC [ Z` | Cycle permission modes |

- **When:** the bar appears when Shepherd Term sees the agent (a `sterm hook` event such as SessionStart, or the agent's process under the pane's shell) and disappears when it exits (hook SessionEnd, the shell's prompt marker, or the shell has no child process left). Panes smaller than about 160 × 120 px get no bar.
- **Like typing:** a click sends the keys to the pane exactly like the keyboard, one key press at a time with a 40 ms pause (so `Ctrl+X Ctrl+S` arrives as two presses), counts as your input (it answers a pane that needs you) and puts the focus back in the terminal.
- **No hidden text:** the terminal grid gets shorter by the bar's height (the shell is resized), so the bar never covers output. Buttons stay dim until you hover the bar; each has a tooltip.
- **Hide it for one pane:** right-click the terminal → **Show Quick Keys**, or **Show quick keys (focused pane)** in the command palette.
- `Ctrl+S` really reaches Claude Code: ConPTY passes `0x13` through as a key press, and only consoles in line-input (cooked) mode treat it as "pause output"; TUIs run in raw mode.

**Settings → Agent → Agent quick keys:** on/off (on by default) and the buttons per agent (Claude Code, and Codex, which has none by default), one per line as `Label | Keys | Description`. Keys are pressed one after another, separated by spaces: `Ctrl+A`…`Ctrl+Z`, `Alt+<letter/digit>`, `Esc`, `Enter`, `Alt+Enter`, `Tab`, `Shift+Tab`, `Backspace`, `Space`, arrows, `Home`, `End`, `PageUp`, `PageDown`, `Insert`, `Delete`, `F1`–`F12`, a single character, or `text:/compact` (`text:"two words"`) for typed text. For example `Compact | text:/compact Enter`. Raw escape sequences are not accepted: only these named keys.

---

## Restart & resume

Your layout survives anything: Shepherd Term saves `session.json` about a second after every layout change (workspace, tab or pane created, closed, split, renamed, focused) and every 30 s (Settings → Behavior → Auto Save), always atomically. A killed `ShepherdTerm.exe`, a crash or a reboot loses at most the last second.

What happens when Shepherd Term starts again:

| Situation | What you get |
|---|---|
| You closed Shepherd Term, the daemon kept running | Every pane reattaches to its live shell. Agents are still running; nothing is typed. |
| Reboot, killed daemon, crash of the daemon | Shepherd Term starts the daemon, rebuilds every workspace, tab and split, and starts a new shell in each pane's last folder. |

In the second case each pane enters **resume mode**:

- A dim one-line banner (local to the pane, never sent to the shell): `↻ Shepherd Term restarted — previous session ended. Press Enter to resume Claude Code (session 3f2a91c0…) in C:\repo`, or `…restored folder C:\repo; no agent was running.`
- If an agent was running there, its resume command is **typed at the prompt without pressing Enter**, as soon as the prompt is ready (OSC 133;A / 9;9 prompt marker, e.g. from oh-my-posh; else after ~3 s without output): `claude --resume <id>` (or `claude --continue` when the session id is unknown), `codex resume <id>` (or `codex resume --last`). Press Enter to resume, or Ctrl+C to discard it.
- If the daemon dies while Shepherd Term is open, the panes fall back to local shells and get the same treatment.

**How Shepherd Term knows which agent ran where:** every 10 s it looks at each pane's shell process tree (`claude`/`codex`, or `node` running their npm packages) and reads the agent's command line for its permission flags. Only whitelisted flags (`--dangerously-skip-permissions`, `--permission-mode …`, `--dangerously-bypass-approvals-and-sandbox`, `--yolo`, `--full-auto`) and a UUID passed to `--resume` are kept; prompt text never is. The record is saved with the pane in `session.json`. Claude Code hook records, when available, add the exact session id.

**Settings → Behavior → Restore & resume:**

| Setting | Default | |
|---|---|---|
| Pre-type resume commands after restart | on | Off: the banner names the command instead. |
| Show restore banner | on | |
| Resume agents with permission prompts skipped (`--dangerously-skip-permissions`) | Same as started | `Same as started` adds `--dangerously-skip-permissions` (Claude) / `--dangerously-bypass-approvals-and-sandbox` (Codex) only if the agent was originally started with it; `Always`; `Never`. The flag is always visible in the typed command before you press Enter. |
| Command templates | `claude --resume {sessionId}`, `claude --continue`, `codex resume {sessionId}`, `codex resume --last` | `{sessionId}` is the session id; the flag goes at `{flags}` if present, else at the end. |

One line per restored pane goes to `%LOCALAPPDATA%\ShepherdTerm\logs\restore.log`: `REATTACHED`, `RESUME-PREPARED agent=claude session=3f2a91c0… flags=skip pretype=on`, `RESTORED-SHELL-ONLY` or `ERROR`.

**Colors survive restarts.** Restored scrollback (from `session.json` after a restart, or from the daemon when Shepherd Term reattaches) keeps its colors and attributes: palette colors (still recolored by the theme), truecolor, bold/italic/underline/inverse/dim, wide characters and combining marks. The snapshot stores them as compact style runs next to the text, so it stays small (a few kB more per pane) and older Shepherd Term versions still read the text.

## Search all panes

`Ctrl+Alt+F` (or *Search all panes* in the command palette) searches the scrollback and screen of every pane in every workspace and tab. `Ctrl+Shift+F` still searches the focused pane only.

- Type to search (results appear ~0.2 s after you stop typing and stream in pane by pane). **Aa** matches case, **.*** switches to a .NET regular expression (a pattern that takes too long on a line is stopped and the pane is marked *regex timed out*).
- Results are grouped by workspace and pane with the line and a match count; each pane shows at most its 200 newest matches (`200+`).
- Click a result (or press Enter for the first one) to switch to that workspace, tab and pane, scroll to the line and highlight the match. Esc closes the panel.
- The search runs in the background on a copy of each pane's text, so busy agents aren't slowed down.

## Layout presets

Save a workspace's layout and recreate it with one click: right-click a workspace → **Save Layout as Preset…** (or the command palette). A preset stores every tab, the split tree with its sizes, and per pane its name, working directory, shell and an optional **startup command**. The startup command defaults to the agent Shepherd Term detected in that pane (e.g. `claude`); edit or clear it in the save dialog.

**New Workspace from Preset…** (workspace menu or palette) opens the preset list: open one as a new workspace, rename or delete your presets, or **Set as default** so `Ctrl+N` new workspaces start from it.

- Startup commands are typed once the new shell shows its prompt, like resume commands after a restart. They are only **pre-typed** (you press Enter) unless you ticked **Run on open** for that pane, which presses Enter for you. Commands are sanitized: no control characters or line breaks get through.
- Built-in presets: **3 Claude agents** (three panes side by side, each with `claude` pre-typed) and **2×2 grid**. A preset of yours with the same name replaces a built-in.
- Presets are files in `%LOCALAPPDATA%\ShepherdTerm\layouts\` (one `<name>.json` each, written atomically). Invalid files are skipped and listed in the preset window, never deleted.
## Highlighting

Agent CLIs print most of their output in the default color. Shepherd Term adds color while drawing, so tool calls, diffs and problems stand out. It's on by default; turn it (or single rules) off in **Settings → Highlighting**.

| Rule | Example | Color |
|---|---|---|
| Agent tool headers | `⏺ Bash(npm test)`, `Read(src/app.ts)`, Codex `• Ran git status` | tool name bold blue, arguments light cyan |
| Tool results | `  ⎿  Running…` | dim grey |
| Diff lines | `+added`, `-removed`, `   12 +  code`, `@@ -1,3 +1,4 @@` | added blue, removed orange, hunk magenta |
| Errors and warnings | `error`, `Error:`, `FAILED`, `…Exception`, `Traceback`, `fatal` / `warning`, `WARN` | bold orange / yellow |
| File paths | `C:\src\app.cs`, `/c/Users/me`, `/usr/bin/node`, `src/foo.cs`, `foo.py:12` | cyan |
| Durations and tokens | `37s`, `1.2s`, `416340 tokens`, `↓ 375 tokens` | teal |
| URLs | `https://…` | light blue |
| Success words | `passed`, `succeeded`, `done`, `✓` | blue |

The palette avoids telling things apart by red vs green (added/removed are blue/orange).

- Only text in the terminal's **default foreground** is recolored. Anything a program colored itself (`ls` colors, Claude Code's own colors, PowerShell errors) is never changed, nor is inverse, hidden or selected text.
- It's render-only: copy/paste, search, saved sessions and transcripts see the original text and colors.
- On light themes the colors are darkened automatically to stay readable.
- **Custom rules:** add a .NET regular expression, a color (`#RRGGBB`) and optional bold in Settings → Highlighting. Custom rules win over the built-ins; invalid patterns are rejected with a message.
- Stored in `settings.json` as `highlightRulesEnabled`, `disabledBuiltInRules` (rule ids: `tool-headers`, `tool-results`, `diff`, `errors`, `paths`, `durations`, `urls`, `success`) and `customHighlightRules` (`[{ "pattern": "\\bTODO\\b", "color": "#F472B6", "bold": true, "enabled": true }]`).

---

## Command blocks and file links

With shell integration (OSC 133 prompt marks, e.g. oh-my-posh, VS Code's/Windows Terminal's PowerShell integration), every command becomes a **block**: its prompt, command line and output. Turn the parts on or off in **Settings → Terminal → Command blocks & file links** (all on by default).

- **Gutter:** a thin bar along each block plus a mark on its prompt line: **✓** in blue when it exited 0, **✗** in orange with the **exit code** below it when it failed, **⋯** while it runs, **•** when the shell didn't report an exit code. Symbols, not just color.
- **Hover** a block to highlight it and show a toolbar: status and duration (`✗ exit 1 · 2.3 s`), **Cmd** (copy command), **Output** (copy output), **Both**, **Collapse/Expand**, **Re-run** (types the command at the prompt **without Enter**; control characters are stripped, only when the shell is at a prompt).
- **Collapse** hides a block's output in the view and shows one `▸ 1,234 lines hidden` row (click it to expand). It is **display-only** (copy, search, transcripts and the buffer keep everything) and only offered for output that has **already scrolled into history**, so the live screen (cursor, mouse reporting, ConPTY's absolute positions) is never remapped.
- **`Ctrl+Shift+↑` / `Ctrl+Shift+↓`** scroll to the previous/next command (`Ctrl+Shift+↓` past the last one returns to the live view). These keys weren't bound before; without blocks they do what they did (nothing reaches the shell).
- **Sticky header:** while you're scrolled back into a long output, its command stays pinned at the top of the pane; click it to jump to the command.
- Command palette: **Copy Last Command Output** (focused pane, last finished command).
- Blocks are recorded for the **main screen only**; full-screen apps on the alternate screen (vim, less, htop) are one block from the outside and their own marks are ignored. Blocks start when the pane is attached: history restored from a saved session or a reattached daemon session has none. Command text is the input line between the B and C marks (or VS Code's `633;E`); a right-aligned prompt segment (oh-my-posh rprompt) after a wide gap is dropped.

**File paths:** hold `Ctrl` and hover a path to underline it and see where it resolves (and whether it exists); `Ctrl+click` opens it.

- Recognized: `C:\a\b.cs`, `C:/a/b.cs`, Git Bash `/c/Users/…`, WSL `/mnt/c/…`, `~/x`, `./x`, `../x`, relative `src/foo.cs` / `src\foo.cs`, bare `foo.py` (known extensions), with `:12`, `:12:5`, `(12,5)` (MSBuild) or `:line 12` (.NET stack traces). Trailing punctuation and quotes are not part of the path; URLs are left to the URL handler.
- Relative paths resolve against the pane's working directory (OSC 7 / OSC 9;9 / the folder the pane started in).
- Only existing files open; otherwise a small *File not found: …* message appears in the pane. A folder opens in Explorer.
- **Open files with** (`fileLinkOpener`): `Auto` (VS Code if `code` is on PATH, else the default app), `VSCode` (`code -g file:line:col`), `Cursor`, `System` (the file's default app; executables and scripts are only *selected* in Explorer, never run), or `Custom` with `fileLinkCustomCommand`, e.g. `"C:\Program Files\Notepad++\notepad++.exe" -n{line} {file}`.
- Openers are started directly with an argument list, never through a shell: the template is split into arguments first and `{file}`/`{line}`/`{col}` are substituted inside them, so terminal text can't add arguments or commands. A batch-file opener (`.cmd`/`.bat`) is refused for paths containing cmd metacharacters (`& | < > ^ % ! " ( )`).
- Settings keys: `commandBlocksEnabled`, `commandBlockGutter`, `commandBlockStickyHeader`, `commandBlockCollapse`, `fileLinksEnabled`, `fileLinkOpener`, `fileLinkCustomCommand`.

---

## Configuration and where files live

| What | Where |
|---|---|
| App, CLI, daemon binaries | `%LOCALAPPDATA%\Programs\ShepherdTerm\` |
| Settings | `%LOCALAPPDATA%\ShepherdTerm\settings.json` (edit via `Ctrl+,`) |
| Saved sessions / layout (saved continuously, incl. each pane's agent and scrollback colors) | `%LOCALAPPDATA%\ShepherdTerm\session.json` |
| Layout presets (one JSON file each) | `%LOCALAPPDATA%\ShepherdTerm\layouts\*.json` |
| Agent session per pane (from `sterm hook`: agent, session id, cwd) | `%LOCALAPPDATA%\ShepherdTerm\pane-agents.json` (also in `session.json` as `agentSession`) |
| Claude Code / Codex integration (written by `sterm integrate` / Settings) | `~/.claude/settings.json`, `~/.codex/config.toml`; backups next to them as `*.sterm-bak-<timestamp>` |
| Restore decisions after a restart | `%LOCALAPPDATA%\ShepherdTerm\logs\restore.log` |
| Agent timelines (per day, kept 14 days) | `%LOCALAPPDATA%\ShepherdTerm\logs\agent-timeline\<date>.jsonl` |
| Snippets | `%LOCALAPPDATA%\ShepherdTerm\snippets.json` |
| Command logs, transcripts | `%LOCALAPPDATA%\ShepherdTerm\logs\` |
| Agent chat threads | `%LOCALAPPDATA%\ShepherdTerm\agent\` |
| Data from cmux (the former name) | `%LOCALAPPDATA%\cmux`: copied once into `%LOCALAPPDATA%\ShepherdTerm` on first start (not the logs), then left alone as a backup; `migrated-from-cmux.txt` in the new folder says when |
| Daemon log (debugging) | `%LOCALAPPDATA%\ShepherdTerm\daemon-debug.log` |
| Ghostty-style terminal config (optional) | `%USERPROFILE%\.config\ghostty\config` or `%APPDATA%\ghostty\config` |

**Fonts:** the terminal uses the configured font (default *Cascadia Code*). If it isn't installed, Shepherd Term falls back to Cascadia Mono → Consolas → …, then adds an installed Nerd Font (Mono variant preferred) and Segoe UI Symbol/Emoji for icons. Short Nerd Font names like `MesloLGM NF` work too.

**Shell:** by default Shepherd Term picks PowerShell 7 (`pwsh`) if installed, else Windows PowerShell, else `cmd`. Change it in Settings or per pane.

**Pane header color:** **Settings → Appearance → Pane header** colors the strip at the top of each pane (title, status badge, close button) and the sticky command header. Pick a background (`paneHeaderBackground`, `#RRGGBB`); the title turns black or white automatically for contrast, or set your own text color (`paneHeaderForeground`). **Reset** (or empty values) brings back the theme's look. Saving applies it to open panes at once. The agent status line under the header, the **!** badge and the pulse stay on top of any color.

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| Behaviour didn't change after updating | An old `sterm-daemon.exe` is still running. Reinstall with `-Force`, or `Stop-Process -Name sterm-daemon,ShepherdTerm` and start Shepherd Term again. |
| Command output missing; only coloured prompt blocks visible | Old daemon (pre-fix) still running. Same fix as above. |
| Icons/powerline symbols show as boxes | Install a Nerd Font (e.g. `MesloLGM Nerd Font`). Restart Shepherd Term. |
| Typed characters appear twice, or input goes to the wrong place | Make sure only **one** Shepherd Term window is attached to the session. Two windows on the same pane both receive input. |
| `sterm` command not found | Open a **new** terminal after installing (PATH change), or check `%LOCALAPPDATA%\Programs\ShepherdTerm` is on your user PATH. |
| `sterm …` says Shepherd Term isn't running | Start the app first. The CLI talks to the app, not the daemon. |
| Settings reset unexpectedly | `settings.json` had a syntax error. Shepherd Term keeps a copy of the damaged file next to it (`settings.json.<timestamp>.bak`); fix and copy it back. |

For deeper debugging see `%LOCALAPPDATA%\ShepherdTerm\daemon-debug.log` and the transcripts under `logs\terminal\`.

---

## Development

### Build and run

```powershell
dotnet build ShepherdTerm.sln -c Debug
dotnet run --project src/ShepherdTerm/ShepherdTerm.csproj -c Debug
```

Warnings are errors (`Directory.Build.props`), so keep builds clean.

### Tests

```powershell
dotnet test tests/ShepherdTerm.Tests --filter "Category!=Live"   # core: parser, buffer, services, IPC, CLI (~1 s–10 s)
dotnet test tests/ShepherdTerm.UiTests                           # WPF: rendering (pixel tests), input, fonts
```

- `Status=KnownBug` tests document known, not-yet-fixed bugs. Exclude them with `--filter "Category!=Live&Status!=KnownBug"` to see whether you broke anything else.
- `Category=Live` tests spawn a real shell under ConPTY and are skipped unless `STERM_LIVE_TESTS=1` is set:
  ```powershell
  $env:STERM_LIVE_TESTS = '1'; dotnet test tests/ShepherdTerm.Tests --filter "Category=Live" --logger "console;verbosity=detailed"
  ```
- Tests never touch your real `%LOCALAPPDATA%\ShepherdTerm` data or the running daemon.

### Project layout

```text
src/
  ShepherdTerm/          WPF app (ShepherdTerm.exe): views, TerminalControl renderer/input, view models, notification UI
  ShepherdTerm.Core/     terminal engine and shared logic
    Terminal/    VtParser, TerminalBuffer, TerminalSession, ConPTY interop, CharWidth, selection, URLs, OSC
    IPC/         named-pipe server (CLI ↔ app) and DaemonClient (app ↔ daemon)
    Services/    persistence, command logs, snippets, notifications
    Config/      settings, themes, Ghostty config reader
    Models/      SplitNode layout tree, workspace models
  ShepherdTerm.Daemon/   sterm-daemon.exe: owns ConPTY shells so sessions survive app restarts
  ShepherdTerm.Cli/      sterm.exe: command-line client
tests/
  ShepherdTerm.Tests/    xUnit tests for Core, daemon and CLI
  ShepherdTerm.UiTests/  WPF tests (run on an STA thread, offscreen rendering)
scripts/
  install.ps1          build + install for the current user (from source)
  install-release.ps1  download, verify and install a release (no .NET needed)
  build-release.ps1    build the release zip + .sha256 (used by the release workflow)
demo/            demo kit: fake agents, demo presets, teaser recorder (see demo/README.md)
.github/workflows/
  ci.yml         build + tests on every push / PR to main
  release.yml    builds and publishes a GitHub release for a v* tag
  pages.yml      publishes site/ to GitHub Pages (build job, then deploy job)
```

### Continuous integration

[`.github/workflows/ci.yml`](.github/workflows/ci.yml) runs on every push and pull request to `main` (Windows runner, .NET 10): `dotnet build ShepherdTerm.sln -c Release` (warnings are errors), `ShepherdTerm.Tests` without `Live`/`KnownBug` tests, and `ShepherdTerm.UiTests` (offscreen WPF rendering). The `.trx` results are uploaded as the `test-results` artifact.

### Releases

The version lives in one place, `<Version>` in [`Directory.Build.props`](Directory.Build.props); release builds override it from the tag. To cut a release:

```powershell
git tag v1.2.3
git push origin v1.2.3
```

[`.github/workflows/release.yml`](.github/workflows/release.yml) then runs the tests, builds `ShepherdTerm-1.2.3-win-x64.zip` with [`scripts/build-release.ps1`](scripts/build-release.ps1) (app, CLI and daemon published **self-contained** win-x64 with `-p:Version=1.2.3`, plus README, LICENSE and `install-release.ps1`), writes `ShepherdTerm-1.2.3-win-x64.zip.sha256`, and creates the GitHub release with both files and notes listing the commits since the previous tag. A tag with a suffix (`v1.2.3-beta.1`) becomes a pre-release, which the in-app update check ignores. You can also start the workflow by hand (*Actions → Release → Run workflow*) with a version; it tags the selected commit.

Build the same zip locally: `powershell -File scripts\build-release.ps1 -Version 1.2.3` (output in `dist\`).

### Contributing

- Branch from `main` for changes; `upstream-main` is a clean mirror of the original project.
- Add or update tests with every fix. A bug you can't fix yet gets a test tagged `[Trait("Status", "KnownBug")]` with a one-line comment.
- Keep `dotnet build` warning-free and both test projects green.
- Sync the original project: `git fetch upstream && git checkout upstream-main && git merge --ff-only upstream/main && git push origin upstream-main`, then `git checkout main && git merge upstream-main`.

---

## How it works

```text
 sterm.exe (CLI) ──named pipe "sterm"──▶ ShepherdTerm.exe (WPF app) ◀──named pipe "sterm-daemon"──▶ sterm-daemon.exe
                                         │  TerminalControl renders a                       │  owns ConPTY + shells
                                         │  TerminalBuffer fed by VtParser                  │  (survive app restarts)
                                         │                                                  ▼
                                         └──────── notifications ──▶ panel / toast           pwsh / powershell / cmd
```

- The **daemon** runs each shell inside a Windows pseudo console (ConPTY) and streams its raw VT output to the app.
- The **app** parses that output (`VtParser` → `TerminalSession` → `TerminalBuffer`) and draws the cell grid in `TerminalControl`. Keystrokes go back to the daemon as input.
- If the daemon isn't available, the app runs shells locally (no persistence).
- The **CLI** sends commands to the app; the app turns notifications into panel entries and toasts.

---

## License

MIT. See [LICENSE](LICENSE). Formerly cmux for Windows; a fork of [mkurman/cmux-windows](https://github.com/mkurman/cmux-windows).
