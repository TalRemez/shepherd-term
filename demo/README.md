# Demo kit: record the Shepherd Term teaser

Everything needed to record a real-footage teaser of Shepherd Term: scripted fake agents,
a neutral shell with prompt marks, two layout presets and a recorder/composer that runs its own,
isolated Shepherd Term instance and drives it through its CLI only.

```text
demo/
  agents/fake-agent.ps1      scripted fake Claude Code session (-Role api|frontend|docs)
  shell/demo-prompt.ps1      neutral PowerShell for every demo pane: generic prompt + OSC 133 marks,
                             no history/predictions, `claude` = the fake agent for this folder
  shell/commands.txt         the commands the recorder types in the "shell" pane
  projects/                  neutral sample folders (shop-api, web-client, docs)
  layouts/sterm-demo.json     preset "Shepherd Term demo": 3 agents (api | frontend on top, docs below)
  layouts/sterm-demo-2.json   preset "Shepherd Term demo 2": shell pane + 1 agent
  record/record-teaser.py    recorder + composer (Python 3.12)
  out/                       output (git-ignored): frames-*/, sterm-teaser.mp4, sterm-teaser-short.gif
```

## Record

1. Build (the recorder uses this checkout's Release build, else Debug, else `--bin <dir>`; the build
   must support `--instance`):

   ```powershell
   dotnet build ShepherdTerm.sln -c Release
   ```

   Python 3.12 with `pillow numpy imageio imageio-ffmpeg`.

2. Record (≈ 3–4 min of live capture, then ≈ 2–5 min of composing):

   ```powershell
   python demo\record\record-teaser.py
   ```

   Your own Shepherd Term keeps running and is never touched. The recorder:
   - copies `agents/`, `shell/` and `projects/` to `C:\Users\Public\sterm-demo` (no user name in any
     path the footage shows);
   - creates a fresh data folder `%TEMP%\sterm-demo-home` (`--home`) with demo settings (Teams off,
     Agent Chat closed, no update check, a font size that gives each top pane ≈ 92 columns at your
     DPI: `--cols`, `--font-size`) and the two presets;
   - **checks** every generated file (settings, presets, scripts, commands) for your user name and
     profile path and stops if it finds them;
   - starts `sterm-daemon --instance demo --home …` and `ShepherdTerm --instance demo --home …` (pipes
     `sterm-demo` / `sterm-daemon-demo`; it refuses to start if they already exist), checks with
     `sterm --instance demo status` that it reached *that* app (instance name and PID), and that the
     first pane shows the neutral prompt;
   - finds the window by the PID it started, resizes it to 1920×1080, captures it at ~8 fps with
     `PrintWindow`, and runs the timeline below with `sterm.exe` calls. It never sends keystrokes or
     input to any window;
   - checks the pane texts (`sterm pane text`) for your user name / profile path while recording;
     a hit means nothing is composed;
   - stops the app and daemon it started (by PID, with their child processes) at the end.

3. Output: `demo\out\sterm-teaser.mp4` (1920×1080, H.264, yuv420p, 30 fps, ≈ 60 s) and
   `demo\out\sterm-teaser-short.gif` (15 s, 640 px). The raw frames stay in
   `demo\out\frames-<timestamp>\`; re-compose without re-recording:

   ```powershell
   python demo\record\record-teaser.py --frames-dir demo\out\frames-20261230-140000
   ```

Options: `--dry-run` (title cards and placeholders only; no app needed, for testing the
composer), `--out <dir>`, `--bin <dir>`, `--home <dir>`, `--cols 92`, `--font-size <n>`,
`--capture-fps 8`, `--answer-after 7` (seconds a question waits before the recorder answers it),
`--agent-speed 1.0` (`STERM_DEMO_SPEED` for the fake agents).

### A separate Shepherd Term instance by hand

The same isolation works without the recorder (demos, testing next to your real Shepherd Term):

```powershell
$env:STERM_INSTANCE = 'demo'; $env:STERM_HOME = "$env:TEMP\sterm-demo-home"
sterm-daemon.exe      # or let the app start it: it passes --instance/--home on
ShepherdTerm.exe            # pipe "sterm-demo", data in STERM_HOME
sterm.exe status      # the CLI follows STERM_INSTANCE (or: sterm --instance demo status)
```

`--instance <name>` / `--home <dir>` on the command line do the same. Shells in that instance get
`STERM_INSTANCE`, `STERM_PIPE_TAG` and `STERM_HOME`, so `sterm.exe` inside its panes talks to it. A named
instance without a home uses `%LOCALAPPDATA%\ShepherdTerm-<name>`; with its own home it reads a Ghostty
config only from `<home>\ghostty\config`.

## Timeline

Chapters start on state, not on fixed delays.

| # | Chapter (caption) | What happens |
|---|---|---|
| 1 | Shepherd Term — a terminal multiplexer for AI coding agents | title card |
| 2 | Run many agents side by side | `sterm workspace create --name "Shepherd Term demo" --preset "Shepherd Term demo"`: three agents start (the instance's initial workspace is closed, so the sidebar shows only the demo) |
| 3 | Agent output, highlighted | once a pane printed its first `⏺ Tool(` line (`sterm pane text`): `sterm focus --pane <id>` + `sterm palette run "Zoom Pane"`, ≈ 6.5 s of output |
| 4 | Know who needs you | first `needs-input` (api, ≈ 20 s): red pulsing pane + sidebar flash. From here questions wait |
| 5 | Agent dashboard | `sterm palette run "Agent dashboard"`, captured once ≥ 2 panes need input; then the recorder answers them |
| 6 | Answer agents from Teams — even from your phone | generated card: phone + Teams-style question card (labelled "illustration") |
| 7 | Command blocks | `sterm workspace create --preset "Shepherd Term demo 2"`; after the prompt is up, each line of `shell/commands.txt` is sent with `sterm send` and the next one waits until its block finished (exit code reported by `sterm pane text`): ✓ / ✗ gutter |
| 8 | Search every pane | `sterm search-all "redis"` |
| 9 | Restart-proof: sessions resume | title card (text only: the restore banner can't be captured without restarting Shepherd Term) |
| 10 | github.com/TalRemez/shepherd-term | outro card |

Questions are answered by the recorder (`sterm send --pane <id> --text 1 --enter`) once they
have waited `--answer-after` seconds, in every demo workspace, also while another workspace is
shown (except during chapters 4–5). Live chapters get a lower-third caption, a light zoom/pan and
1 s crossfades.

## The fake agent

In a demo pane, `claude` starts it with the role of the current folder (`shop-api` = api,
`web-client` = frontend, `docs` = docs). Directly:

```powershell
& .\demo\agents\fake-agent.ps1 -Role api        # or frontend / docs
  -Speed 1.5                  # pacing multiplier (2 = twice as fast)
  -AutoContinueSeconds 8      # answer its own question when nobody types
  -NoNotify                   # no `sterm notify` (no toast, nothing to Teams)
  -ExitWhenDone               # exit after the summary instead of waiting at an idle "> " prompt
  -StermPath <sterm.exe>        # the CLI it reports its state with
```

Windows PowerShell 5.1 and PowerShell 7. It prints Claude Code-style output that Shepherd Term's highlight
rules color (`⏺ Read(src/api/cache.ts)`, `  ⎿  Read 120 lines`, `⏺ Bash(npm test)` with `PASS …
(1.2s)` and `Tests: 42 passed`, numbered `+`/`-` diffs, `src/api/cache.ts:43`, `↓ 1,204 tokens`,
a warning and an error), at typing speed, with a made-up project path (`~/shop-api`,
`~/web-client`, `~/docs`). Inside Shepherd Term (`STERM_PANE_ID` set) it reports `sterm state working` →
`needs-input` (plus `sterm notify --title "Claude Code (<role>)" --body "Permission needed: …"`) →
`working` after one line of input → `idle` at the end. Nothing real runs: no files are read or
changed.

| Role | Story | Asks at (Speed 1) |
|---|---|---|
| api | Redis cache layer: reads, `npm install redis` permission, edit, a TypeScript error, fix, 42 tests pass | ≈ 20 s |
| frontend | `ProductCard` component + tests: one failing test, fix, lint warning | ≈ 33 s |
| docs | README / docs edits, dead link, rings the terminal bell when done | ≈ 46 s |

Each role runs ≈ 70 s plus the time its question waits. After the summary it stays at an idle
`> ` prompt like a real agent (a shell prompt would mark the agent as exited); `/exit` ends it.

## Command blocks

Command blocks need OSC 133 prompt marks from the shell. Every demo pane starts
`powershell.exe -NoLogo -NoProfile -NoExit -File <demo>\shell\demo-prompt.ps1`, whose prompt
(`PS ~/shop-api> `) prints the marks (and a `PSConsoleHostReadLine` wrapper `133;C`), with no
profile, no OSC 7 / 9;9 current directory and no PSReadLine history. The recorder types each line
of `shell/commands.txt` with `sterm send … --enter` in `~/shop-api`: `Get-ChildItem -Name` ✓,
`Select-String … redis` ✓, `Get-Item missing.txt` ✗ 1, `Get-Content package.json` ✓.
