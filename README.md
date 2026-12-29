# cmux for Windows

A dark, keyboard-first terminal multiplexer for Windows, built natively with WPF + ConPTY, and designed for working alongside AI coding agents (Claude Code, Codex, …): workspaces, tabs, split panes, sessions that survive restarts, and notifications when an agent needs you, including in **Microsoft Teams**.

> This repository is a fork of [mkurman/cmux-windows](https://github.com/mkurman/cmux-windows). `main` mirrors upstream; the `fixes` branch carries the fixes and additions described below (terminal emulation fixes, Unicode/Nerd Font support, a large test suite, Teams notifications). Pull requests go against `fixes`.

> 🤖 **Are you an AI agent?** Read [`AGENTS.md`](AGENTS.md) instead. It has the architecture map, exact commands, and the rules for working in this repo.

---

## Contents

- [Features](#features)
- [Install](#install)
- [First five minutes](#first-five-minutes)
- [Keyboard shortcuts](#keyboard-shortcuts)
- [The `cmux` CLI](#the-cmux-cli)
- [Notifications from AI agents](#notifications-from-ai-agents)
- [Microsoft Teams notifications](#microsoft-teams-notifications)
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
| Missing an agent waiting for input | **Agent notifications** (OSC 9/99/777, `cmux notify`), unread tracking, **Teams forwarding** | `Ctrl+I` notifications, `Ctrl+Shift+U` jump to latest unread |
| Losing sessions on restart/crash | **Session daemon + persistence**: shells keep running when the window closes | Automatic |
| Finding what you ran | **Command logs + history picker**, transcripts, Session Vault | `Ctrl+Shift+L`, `Ctrl+Alt+H`, `Ctrl+Shift+V` |
| Fancy prompts render as boxes | **Nerd Font / emoji / CJK aware** rendering with automatic font fallback | Automatic |
| Scripting the UI | **Named-pipe CLI** (`cmux`) | `cmux workspace create`, `cmux split right`, … |
| Personal taste | Themes, fonts, cursor, Ghostty config import | `Ctrl+,` |

---

## Install

### Requirements

- Windows 10 or 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build: `winget install Microsoft.DotNet.SDK.10`
- WebView2 Runtime (already present on Windows 11; needed for the browser pane)
- Recommended: a [Nerd Font](https://www.nerdfonts.com/) if your prompt uses icons (oh-my-posh, Starship). cmux finds an installed Nerd Font automatically.

### Build and install (recommended)

```powershell
git clone https://github.com/TalRemez/cmux_windows.git
cd cmux_windows
git checkout fixes
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -Launch
```

The script:

1. builds the app (`cmuxw.exe`), CLI (`cmux.exe`) and session daemon (`cmux-daemon.exe`);
2. installs them to `%LOCALAPPDATA%\Programs\cmux`;
3. adds that folder to your user `PATH` (open a new terminal to use `cmux`);
4. creates a **cmux** Start Menu shortcut.

Options: `-InstallDir <path>`, `-Configuration Debug`, `-NoPath`, `-NoShortcut`, `-Launch`, `-Force` (see below).

### Updating

```powershell
git pull
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -Force -Launch
```

**Important:** the background `cmux-daemon.exe` keeps your shells alive after the window closes, so it keeps running old code after an update until it's stopped. `-Force` stops cmux and the daemon from the install folder before copying. This **closes any open cmux shells**. Without `-Force`, the script refuses to install while cmux is running.

### Uninstall

1. Quit cmux, then stop the daemon: `Stop-Process -Name cmux-daemon`
2. Delete `%LOCALAPPDATA%\Programs\cmux` and the Start Menu shortcut (`%APPDATA%\Microsoft\Windows\Start Menu\Programs\cmux.lnk`)
3. Remove `%LOCALAPPDATA%\Programs\cmux` from your user `PATH`
4. Optional: delete your data in `%LOCALAPPDATA%\cmux` (settings, sessions, logs; see [below](#configuration-and-where-files-live))

---

## First five minutes

1. Launch **cmux** from the Start Menu (or run `cmuxw`).
2. `Ctrl+N` to create a workspace for a repo.
3. `Ctrl+T` for another tab; `Ctrl+D` / `Ctrl+Shift+D` to split.
4. `Ctrl+Shift+P` opens the command palette for everything else.
5. `Ctrl+,` opens Settings: theme, font, cursor, default shell, notifications (Teams).

Close the window whenever you like: your shells keep running in the daemon and reattach next time.

---

## Keyboard shortcuts

**Workspaces**: `Ctrl+N` new · `Ctrl+1..8` jump · `Ctrl+9` last · `Ctrl+Shift+W` close · `Ctrl+Shift+R` rename · `Ctrl+B` toggle sidebar

**Surfaces (tabs)**: `Ctrl+T` new · `Ctrl+W` close · `Ctrl+Shift+]` / `Ctrl+Shift+[` next/previous · `Ctrl+Tab` / `Ctrl+Shift+Tab` cycle

**Panes**: `Ctrl+D` split right · `Ctrl+Shift+D` split down · `Ctrl+Alt+Arrow` focus neighbour · `Ctrl+Shift+Z` zoom

**Productivity**: `Ctrl+Shift+P` command palette · `Ctrl+Shift+F` search · `Ctrl+Shift+L` command logs · `Ctrl+Shift+V` session vault · `Ctrl+Alt+H` history picker · `Ctrl+I` notifications · `Ctrl+Shift+U` latest unread · `Ctrl+,` settings

**In the terminal**: `Ctrl+C` copies when text is selected, otherwise interrupts · `Ctrl+V` / `Shift+Insert` paste · `Ctrl+Backspace` delete word · `Ctrl+←/→` word movement · `Alt+<key>` is sent as Meta to the shell

---

## The `cmux` CLI

The CLI talks to the running app over a named pipe (`\\.\pipe\cmux`).

```powershell
cmux notify --title "Claude Code" --body "Waiting for input"
cmux workspace list
cmux workspace create --name "My Project"
cmux workspace select --index 0
cmux surface create
cmux split right
cmux split down
cmux status
cmux --help
```

If you see *"cmux is not running?"*, start the app first.

---

## Notifications from AI agents

cmux raises a notification (sidebar badge, notification panel, Windows toast, and optionally Teams) when:

- a program prints an OSC notification sequence (`OSC 9`, `OSC 99`, `OSC 777;notify`), as many agent CLIs do; or
- something runs `cmux notify`.

### Claude Code

Add hooks to `~/.claude/settings.json` so Claude Code pings you when it's waiting or done:

```json
{
  "hooks": {
    "Notification": [
      { "hooks": [ { "type": "command", "command": "cmux notify --title \"Claude Code\" --body \"Needs your input\"" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "cmux notify --title \"Claude Code\" --body \"Finished\"" } ] }
    ]
  }
}
```

Any other tool works the same way: call `cmux notify` from its hook or completion command.

---

## Microsoft Teams notifications

cmux can forward notifications to a Teams chat or channel through a Teams **Workflows** webhook. No Azure app registration is needed.

### 1. Create the webhook in Teams

1. In Teams open **Apps → Workflows** (or the channel's **⋯ → Workflows**, or [make.powerautomate.com](https://make.powerautomate.com)).
2. **Create** → search **"webhook"** → choose
   - **Send webhook alerts to a chat** (e.g. a chat only you are in), or
   - **Send webhook alerts to a channel**.
3. Pick the chat/channel, finish, and copy the **URL** it shows. (Later: open the workflow; the URL is on its first step, *When a Teams webhook request is received*.)

If Workflows is missing, your organisation has probably disabled it; ask IT to allow Workflows / Power Automate's Teams webhook trigger.

### 2. Give cmux the URL (kept out of git)

Put it in **`%LOCALAPPDATA%\cmux\cmux.env`**:

```dotenv
# %LOCALAPPDATA%\cmux\cmux.env
CMUX_TEAMS_WEBHOOK_URL=https://<env>.environment.api.powerplatform.com:443/powerautomate/automations/direct/.../invoke?api-version=1&sp=...&sv=1.0&sig=...
```

or as a Windows user environment variable:

```powershell
[Environment]::SetEnvironmentVariable('CMUX_TEAMS_WEBHOOK_URL', '<url>', 'User')
```

cmux looks the URL up **fresh on every send**, first match wins: `cmux.env`, then the user environment variable, then a URL pasted into Settings (stored encrypted with Windows DPAPI). Changes apply without restarting.

> ⚠️ Anyone with the URL can post into that chat/channel. Don't commit it, paste it into issues, or share screenshots of it. This repo's `.gitignore` blocks `*.env` files as a safety net.

### 3. Enable and test

**Settings → Notifications**: turn on Teams forwarding, then **Send test notification**. Options:

- **Only when cmux isn't focused** (default on): no pings for things you're already looking at.
- **Only agent notifications**: skip everything except agent events.
- **Rate limit**: bursts from one pane are collapsed into one card ("+N more").
- **Include working directory** in the card.

The settings page shows where the URL came from, never the URL itself, plus the result of the last send.

### Replying from Teams

Several agents (in different panes and workspaces) can post into **one** Teams chat, and you can answer each one from Teams, for example from your phone. Every card that accepts replies shows a short **reply code** such as **#K7Q**. A reply that contains the code is typed into that pane, and only that pane.

**How it works:** a Power Automate flow saves every new chat message as a JSON file in a OneDrive folder. OneDrive syncs it to this PC and cmux watches the synced folder (default `%OneDriveCommercial%\cmux\inbox`, else `%OneDrive%\cmux\inbox`). No Azure app registration and no open ports are needed.

**1. Create the flow** (in [make.powerautomate.com](https://make.powerautomate.com) → *Create → Automated cloud flow*):

1. Trigger: **Microsoft Teams → When a new chat message is added**. Pick the chat the webhook posts into.
2. Action: **Microsoft Teams → Get message details**. Message: the trigger's `Message id`; Message type: *Chat*; Chat: the trigger's `Conversation id` (or the same chat).
3. Action: **OneDrive for Business → Create file**.
   - Folder path: `/cmux/inbox`
   - File name: `@{utcNow('yyyyMMddHHmmssfff')}-@{triggerOutputs()?['body/id']}.json`
   - File content: the **Body** output of *Get message details* (the whole message JSON).
4. Save. In File Explorer right-click `OneDrive - <org>\cmux` → **Always keep on this device**, so new files download straight away.

The parser accepts the raw Graph chat message, a `{"body": {...}}` wrapper, or a flat object (`content`/`text`, `senderId`/`fromId`, `senderName`, `chatId`, `id`, `createdDateTime`), so other mappings work too. Files that aren't valid JSON are moved to `inbox\rejected` with a `.reason.txt`; handled files go to `inbox\processed` (the newest 200 of each are kept).

**2. Turn it on and pair.** Settings → Notifications → **Replies from Teams**: tick *Route Teams replies into panes*, check the inbox folder, **Save**, then **Show pairing code**. In the Teams chat send `pair <code>` (e.g. `pair 7KQ4MX`) within 10 minutes. cmux records your Teams user id and the chat id; from then on only messages from **you, in that chat** are acted on. *Unpair* undoes it. Teams notifications (above) must be on as well: codes and confirmations travel over the webhook. While replies are on, the status bar shows **Teams inbound**.

**3. Reply.** Put the code anywhere in your message (case doesn't matter). If you use Teams' *Reply* on a card, the quoted card's code counts too, but a code you type wins.

| You send | cmux does |
|---|---|
| `#K7Q yes, option 2` | types `yes, option 2` into that pane, then Enter |
| `#K7Q !enter` / `!esc` / `!up` / `!down` / `!left` / `!right` / `!tab` | sends that key (menus such as Claude Code's permission prompt) |
| `#K7Q !1` … `!9`, `!y`, `!n`, `!ctrl-c` | sends that key |
| `#K7Q !down !enter` | several keys in order (up to 10) |
| `#K7Q !screen` | replies with the pane's last 25 lines (ANSI stripped, likely secrets redacted). Off unless *Allow screen replies* is on |
| `status` (or `cmux status`) | lists active codes → workspace / pane, and whether each is waiting |
| `help` | syntax and active codes |

After routing, cmux posts a short confirmation (`✅ #K7Q → Backend / claude: sent 'yes, option 2'`). A message without a code, with several codes, or with an expired code gets a help card listing the active codes.

**Codes:** one code per pane. While the pane keeps asking without an answer, its cards reuse the same code; after you answer (or after the code lifetime, default 24 h, measured from the pane's last notification), the next card from that pane gets a fresh code and the old one stops working. Codes survive restarts (`%LOCALAPPDATA%\cmux\teams-inbound-state.json`). Smart quotes and dashes from phone keyboards are turned into ASCII (setting).

**Security model:**

- Off by default; nothing is routed until you pair, and only the paired user in the paired chat is obeyed. Everything else is rejected and logged.
- Text is only ever **typed** into a pane as input (control characters removed, one Enter at the end). cmux never runs anything itself, but whatever you type reaches the agent or shell in that pane, exactly as if you typed it at the keyboard.
- Only panes that exist and raised a notification within the code's lifetime can be reached.
- Bot/flow posts (including cmux's own cards echoed back by the flow) never trigger anything, and text that looks like a cmux card is ignored, so there is no reply loop.
- Messages older than 15 minutes (configurable) or longer than 2000 characters are rejected, so a OneDrive sync backlog is never replayed. Each message id is acted on at most once.
- Every decision is logged to `%LOCALAPPDATA%\cmux\logs\teams-inbound.log` with the reason, never the message text or the webhook URL.
- Anyone who can write files into your synced inbox folder could impersonate a message, so keep that folder private (it is in your own OneDrive by default).

---

## Configuration and where files live

| What | Where |
|---|---|
| App, CLI, daemon binaries | `%LOCALAPPDATA%\Programs\cmux\` |
| Settings | `%LOCALAPPDATA%\cmux\settings.json` (edit via `Ctrl+,`) |
| Local secrets (Teams webhook) | `%LOCALAPPDATA%\cmux\cmux.env` (not in any repo) |
| Teams replies: pairing + reply codes / decision log | `%LOCALAPPDATA%\cmux\teams-inbound-state.json` / `%LOCALAPPDATA%\cmux\logs\teams-inbound.log` |
| Teams replies inbox (synced by OneDrive) | `%OneDriveCommercial%\cmux\inbox` (configurable) |
| Saved sessions / layout | `%LOCALAPPDATA%\cmux\session.json` |
| Snippets | `%LOCALAPPDATA%\cmux\snippets.json` |
| Command logs, transcripts | `%LOCALAPPDATA%\cmux\logs\` |
| Agent chat threads | `%LOCALAPPDATA%\cmux\agent\` |
| Daemon log (debugging) | `%LOCALAPPDATA%\cmux\daemon-debug.log` |
| Ghostty-style terminal config (optional) | `%USERPROFILE%\.config\ghostty\config` or `%APPDATA%\ghostty\config` |

**Fonts:** the terminal uses the configured font (default *Cascadia Code*). If it isn't installed, cmux falls back to Cascadia Mono → Consolas → …, then adds an installed Nerd Font (Mono variant preferred) and Segoe UI Symbol/Emoji for icons. Short Nerd Font names like `MesloLGM NF` work too.

**Shell:** by default cmux picks PowerShell 7 (`pwsh`) if installed, else Windows PowerShell, else `cmd`. Change it in Settings or per pane.

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| Behaviour didn't change after updating | An old `cmux-daemon.exe` is still running. Reinstall with `-Force`, or `Stop-Process -Name cmux-daemon,cmuxw` and start cmux again. |
| Command output missing; only coloured prompt blocks visible | Old daemon (pre-fix) still running. Same fix as above. |
| Icons/powerline symbols show as boxes | Install a Nerd Font (e.g. `MesloLGM Nerd Font`). Restart cmux. |
| Typed characters appear twice, or input goes to the wrong place | Make sure only **one** cmux window is attached to the session. Two windows on the same pane both receive input. |
| `cmux` command not found | Open a **new** terminal after installing (PATH change), or check `%LOCALAPPDATA%\Programs\cmux` is on your user PATH. |
| `cmux …` says it isn't running | Start the app first. The CLI talks to the app, not the daemon. |
| Teams card not arriving | In Teams Workflows open the workflow's **Run history**: a failed run shows why. Check the URL in `cmux.env` and the status line in Settings. |
| Teams reply does nothing | Check the status line under *Replies from Teams* in Settings and `%LOCALAPPDATA%\cmux\logs\teams-inbound.log` (one line per message: accepted/rejected + reason). Is the file in the OneDrive `cmux\inbox` folder on this PC? Did the reply include the card's `#CODE`? Check the flow's run history. |
| Settings reset unexpectedly | `settings.json` had a syntax error. cmux keeps a copy of the damaged file next to it (`settings.json.<timestamp>.bak`); fix and copy it back. |

For deeper debugging see `%LOCALAPPDATA%\cmux\daemon-debug.log` and the transcripts under `logs\terminal\`.

---

## Development

### Build and run

```powershell
dotnet build Cmux.sln -c Debug
dotnet run --project src/Cmux/Cmux.csproj -c Debug
```

Warnings are errors (`Directory.Build.props`), so keep builds clean.

### Tests

```powershell
dotnet test tests/Cmux.Tests --filter "Category!=Live"   # core: parser, buffer, services, IPC, CLI (~1 s–10 s)
dotnet test tests/Cmux.UiTests                           # WPF: rendering (pixel tests), input, fonts
```

- `Status=KnownBug` tests document known, not-yet-fixed bugs. Exclude them with `--filter "Category!=Live&Status!=KnownBug"` to see whether you broke anything else.
- `Category=Live` tests spawn a real shell under ConPTY and are skipped unless `CMUX_LIVE_TESTS=1` is set:
  ```powershell
  $env:CMUX_LIVE_TESTS = '1'; dotnet test tests/Cmux.Tests --filter "Category=Live" --logger "console;verbosity=detailed"
  ```
- Tests never touch your real `%LOCALAPPDATA%\cmux` data or the running daemon.

### Project layout

```text
src/
  Cmux/          WPF app (cmuxw.exe): views, TerminalControl renderer/input, view models, Teams/notification UI
  Cmux.Core/     terminal engine and shared logic
    Terminal/    VtParser, TerminalBuffer, TerminalSession, ConPTY interop, CharWidth, selection, URLs, OSC
    IPC/         named-pipe server (CLI ↔ app) and DaemonClient (app ↔ daemon)
    Services/    persistence, command logs, snippets, notifications, Teams
    Config/      settings, themes, Ghostty config reader
    Models/      SplitNode layout tree, workspace models
  Cmux.Daemon/   cmux-daemon.exe: owns ConPTY shells so sessions survive app restarts
  Cmux.Cli/      cmux.exe: command-line client
tests/
  Cmux.Tests/    xUnit tests for Core, daemon and CLI
  Cmux.UiTests/  WPF tests (run on an STA thread, offscreen rendering)
scripts/
  install.ps1    build + install for the current user
```

### Publishing a portable build

```powershell
dotnet publish src/Cmux/Cmux.csproj        -c Release -r win-x64 --self-contained true -o publish/cmux-win-x64
dotnet publish src/Cmux.Cli/Cmux.Cli.csproj -c Release -r win-x64 --self-contained true -o publish/cmux-win-x64
dotnet publish src/Cmux.Daemon/Cmux.Daemon.csproj -c Release -r win-x64 --self-contained true -o publish/cmux-win-x64
```

### Contributing

- Branch from `fixes`; keep `main` as a clean mirror of upstream.
- Add or update tests with every fix. A bug you can't fix yet gets a test tagged `[Trait("Status", "KnownBug")]` with a one-line comment.
- Keep `dotnet build` warning-free and both test projects green.
- Sync upstream: `git fetch upstream && git checkout main && git merge upstream/main && git push origin main`, then merge `main` into `fixes`.

---

## How it works

```text
 cmux.exe (CLI) ──named pipe "cmux"──▶ cmuxw.exe (WPF app) ◀──named pipe "cmux-daemon"──▶ cmux-daemon.exe
                                         │  TerminalControl renders a                       │  owns ConPTY + shells
                                         │  TerminalBuffer fed by VtParser                  │  (survive app restarts)
                                         │                                                  ▼
                                         └──────── notifications ──▶ panel / toast / Teams   pwsh / powershell / cmd
```

- The **daemon** runs each shell inside a Windows pseudo console (ConPTY) and streams its raw VT output to the app.
- The **app** parses that output (`VtParser` → `TerminalSession` → `TerminalBuffer`) and draws the cell grid in `TerminalControl`. Keystrokes go back to the daemon as input.
- If the daemon isn't available, the app runs shells locally (no persistence).
- The **CLI** sends commands to the app; the app turns notifications into panel entries, toasts and, if configured, Teams cards.

---

## License

MIT. See [LICENSE](LICENSE).
