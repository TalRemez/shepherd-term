# Demo kit: record the cmux teaser

Everything needed to record a real-footage teaser of cmux for Windows: scripted fake agents,
a shell with prompt marks, two layout presets and a recorder/composer that drives the **installed**
app through its CLI only.

```text
demo/
  agents/fake-agent.ps1      scripted fake Claude Code session (-Role api|frontend|docs)
  shell/demo-commands.ps1    OSC 133 prompt marks for the "shell" pane (command blocks)
  shell/commands.txt         the commands the recorder types there
  layouts/cmux-demo.json     preset "cmux demo": 3 agents (api / frontend / docs), run on open
  layouts/cmux-demo-2.json   preset "cmux demo 2": shell pane + 1 agent
  record/record-teaser.py    recorder + composer (Python 3.12)
  out/                       output (git-ignored): frames-*/, cmux-teaser.mp4, cmux-teaser-short.gif
```

## Record

1. Install this build and start it (the recorder needs `cmuxw.exe` running and `cmux.exe` on PATH
   or in `%LOCALAPPDATA%\Programs\cmux`):

   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -Force -Launch
   ```

2. Before recording:
   - **Teams:** the fake agents call `cmux notify`. If Teams forwarding is set up, turn it off or
     keep cmux focused and **Away** off, or the demo questions reach your phone. (Or start the
     agents with `-NoNotify`; the panes still turn "needs you" through `cmux state`.)
   - Close other workspaces you don't want in the sidebar, pick a theme, and put the window on a
     screen at least 1920×1080 (physical pixels).
   - Python 3.12 with `pillow numpy imageio imageio-ffmpeg`.

3. Record (≈ 75 s of live capture, then ≈ 2–5 min of composing):

   ```powershell
   python demo\record\record-teaser.py
   ```

   It finds the `cmuxw` window, copies the two presets into `%LOCALAPPDATA%\cmux\layouts` (with
   `{repo}` replaced by this checkout's path), resizes the window to 1920×1080 (put back at the
   end; `--no-resize` to skip), captures it at ~8 fps with `PrintWindow`, and runs the timeline
   below with `cmux.exe` calls. It never sends keystrokes to any window.

4. Output: `demo\out\cmux-teaser.mp4` (1920×1080, H.264, yuv420p, 30 fps, ≈ 70 s) and
   `demo\out\cmux-teaser-short.gif` (15 s, 640 px). The raw frames stay in
   `demo\out\frames-<timestamp>\`; re-compose without re-recording:

   ```powershell
   python demo\record\record-teaser.py --frames-dir demo\out\frames-20261230-140000
   ```

5. Afterwards close the "cmux demo" and "cmux demo 2" workspaces (type `/exit` in an agent pane to
   end it), and delete the two presets from `%LOCALAPPDATA%\cmux\layouts` if you don't want them.

Options: `--dry-run` (title cards and placeholders only; no app needed, for testing the
composer), `--out <dir>`, `--cmux <path>`, `--capture-fps 8`, `--answer-after 7` (seconds a
question waits before the recorder answers it), `--agent-speed 1.0` (adds `-Speed` to the fake
agents in the installed presets).

## Timeline

| # | Chapter (caption) | What happens |
|---|---|---|
| 1 | cmux — a terminal multiplexer for AI coding agents | title card |
| 2 | Run many agents side by side | `cmux workspace create --name "cmux demo" --preset "cmux demo"`: three agents start |
| 3 | Agent output, highlighted | `cmux focus --pane <api>` + `cmux palette run "Zoom Pane"`: tool headers, results, diffs, paths, durations, tokens |
| 4 | Know who needs you | first `needs-input` (api, ≈ 20 s): red pulsing pane + sidebar flash |
| 5 | Agent dashboard | `cmux palette run "Agent dashboard"` while the frontend agent asks (mixed states) |
| 6 | Answer agents from Teams — even from your phone | generated card: phone + Teams-style question card (labelled "illustration") |
| 7 | Command blocks | `cmux workspace create --preset "cmux demo 2"`, then `cmux send` of each line of `shell/commands.txt` at a real prompt: ✓ / ✗ gutter |
| 8 | Search every pane | `cmux search-all "redis"` |
| 9 | Restart-proof: sessions resume | title card (text only: the restore banner can't be captured without restarting cmux) |
| 10 | github.com/TalRemez/cmux_windows | outro card |

Questions are answered by the recorder (`cmux send --pane <id> --text 1 --enter`) once they
have waited `--answer-after` seconds, in every demo workspace, also while another workspace is
shown. Live chapters get a lower-third caption, a light zoom/pan and 1 s crossfades.

## The fake agent

```powershell
& .\demo\agents\fake-agent.ps1 -Role api        # or frontend / docs
  -Speed 1.5                  # pacing multiplier (2 = twice as fast)
  -AutoContinueSeconds 8      # answer its own question when nobody types
  -NoNotify                   # no `cmux notify` (no toast, nothing to Teams)
  -ExitWhenDone               # exit after the summary instead of waiting at an idle "> " prompt
```

Windows PowerShell 5.1 and PowerShell 7. It prints Claude Code-style output that cmux's highlight
rules color (`⏺ Read(src/api/cache.ts)`, `  ⎿  Read 120 lines`, `⏺ Bash(npm test)` with `PASS …
(1.2s)` and `Tests: 42 passed`, numbered `+`/`-` diffs, `src/api/cache.ts:43`, `↓ 1,204 tokens`,
a warning and an error), at typing speed. Inside cmux (`CMUX_PANE_ID` set) it reports
`cmux state working` → `needs-input` (plus `cmux notify --title "Claude Code (<role>)" --body
"Permission needed: …"`) → `working` after one line of input → `idle` at the end. Nothing real
runs: no files are read or changed.

| Role | Story | Asks at (Speed 1) |
|---|---|---|
| api | Redis cache layer: reads, `npm install redis` permission, edit, a TypeScript error, fix, 42 tests pass | ≈ 20 s |
| frontend | `ProductCard` component + tests: one failing test, fix, lint warning | ≈ 33 s |
| docs | README / docs edits, dead link, rings the terminal bell when done | ≈ 46 s |

Each role runs ≈ 70 s plus the time its question waits. After the summary it stays at an idle
`> ` prompt like a real agent (a shell prompt would mark the agent as exited); `/exit` ends it.

## Command blocks

Command blocks need OSC 133 prompt marks from the shell. `shell/demo-commands.ps1` adds them to
the current PowerShell session only (prompt + a `PSConsoleHostReadLine` wrapper for `133;C`; no
profile changes). The "cmux demo 2" preset loads it with `Invoke-Expression (Get-Content -Raw …)`
(works under any execution policy), and the recorder then types each line of
`shell/commands.txt` with `cmux send … --enter`, so the commands really run at a real prompt and
the marks come from the real shell: `git log --oneline -3` ✓, `dotnet --version` ✓,
`Get-Item nope.txt` ✗ 1, `Get-ChildItem src …` ✓.
