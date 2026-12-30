# AGENTS.md: instructions for AI coding agents

This file is for AI agents (Claude Code, Codex, Cursor, …) working in this repo. Humans: see [README.md](README.md).

Read this whole file before changing code. The **Invariants** and **Safety rules** sections encode bugs that took real debugging to find. Don't reintroduce them.

---

## 1. What this is

cmux for Windows: a WPF + ConPTY terminal multiplexer (workspaces, tabs, split panes) built for AI-agent workflows. It's a fork of `mkurman/cmux-windows`.

Three executables plus tests:

| Project | Output | Role |
|---|---|---|
| `src/Cmux` | `cmuxw.exe` | WPF app: windows, `TerminalControl` (renderer + keyboard input), view models, settings, notifications UI |
| `src/Cmux.Core` | library | Terminal engine (`Terminal/`), IPC (`IPC/`), services (`Services/`), config (`Config/`), models (`Models/`) |
| `src/Cmux.Daemon` | `cmux-daemon.exe` | Owns ConPTY shells so sessions survive app restarts; streams VT output to the app |
| `src/Cmux.Cli` | `cmux.exe` | CLI → app over named pipe `\\.\pipe\cmux` (`cmux notify`, `cmux split right`, …) |
| `tests/Cmux.Tests` | xUnit | Core, daemon, CLI, services (≈1,200 tests, ~5–25 s) |
| `tests/Cmux.UiTests` | xUnit + WPF | Rendering pixel tests, input, fonts. Runs on STA threads offscreen |

Data flow:

```text
shell ⇄ ConPTY ⇄ cmux-daemon ⇄ (pipe "cmux-daemon", JSON lines, base64 VT bytes) ⇄ DaemonClient
      → TerminalSession.FeedOutput → VtParser → TerminalBuffer (cells) → TerminalControl.OnRender
keys  → TerminalControl.HandleKey/HandleTextInput → TerminalSession.Write → DaemonWrite → daemon → ConPTY
cmux.exe → pipe "cmux" → NamedPipeServer (in app) → handlers (notify, workspace, split, …)
notifications (OSC 9/99/777, cmux notify/ask) → panel / toast / TeamsNotificationService
      → POST {type, attachments, kind, questionId, card, recipient} → one Power Automate flow
Teams card tap → flow "wait for a response" → OneDrive answers\<questionId>.json → TeamsAnswerWatcher
      → TeamsAnswerParser → TeamsAnswerProcessor (questionId → outstanding question → pane) → TeamsPaneHost → TerminalSession.Write
```

If the daemon is unavailable, the app runs a local `TerminalSession.Start()` instead (no persistence).

## 2. Key files

| Area | File(s) |
|---|---|
| VT parsing (UTF-8, CSI/OSC/DCS/ESC, colon SGR normalisation) | `src/Cmux.Core/Terminal/VtParser.cs` |
| Escape-sequence semantics, SGR, modes, replies (CPR/DA/DSR) | `src/Cmux.Core/Terminal/TerminalSession.cs` |
| Cell grid, cursor, scroll regions, scrollback, alt screen, resize, snapshots, `SyncRoot`, `CopyViewport` | `src/Cmux.Core/Terminal/TerminalBuffer.cs` |
| Cell/color types (`TerminalCell`, `TerminalColor` incl. palette indexes) | `src/Cmux.Core/Terminal/TerminalAttribute.cs` |
| Character widths (must match ConPTY) | `src/Cmux.Core/Terminal/CharWidth.cs` (generated from Unicode 15.1 EastAsianWidth.txt) |
| ConPTY + process creation | `src/Cmux.Core/Terminal/PseudoConsole.cs`, `TerminalProcess.cs`, `ConPtyInterop.cs` |
| OSC handling (title, cwd OSC 7 / 9;9, notifications 9/99/777, OSC 133/633 and the prompt-drawn signal) | `src/Cmux.Core/Terminal/OscHandler.cs` |
| Selection, URL detection | `src/Cmux.Core/Terminal/TerminalSelection.cs`, `UrlDetector.cs` |
| Renderer + input | `src/Cmux/Controls/TerminalControl.cs`, `TerminalFontResolver.cs` |
| Highlight rules (render-time recoloring) | `src/Cmux.Core/Terminal/HighlightRules.cs` (rules, built-ins, `HighlightRuleSet`, `HighlightRowCache`), renderer glue `src/Cmux/Controls/TerminalControl.Highlight.cs`, settings `CustomHighlightRule.cs` + `src/Cmux/Views/SettingsWindow.Highlight.cs` |
| Session wiring (daemon vs local, snapshots) | `src/Cmux/ViewModels/SurfaceViewModel.cs` |
| App ↔ daemon client | `src/Cmux.Core/IPC/DaemonClient.cs`; server side `src/Cmux.Daemon/DaemonPipeServer.cs`, `DaemonSessionManager.cs` |
| CLI ↔ app pipe | `src/Cmux.Core/IPC/NamedPipeServer.cs` (server + `NamedPipeClient`), `src/Cmux.Cli/Program.cs` |
| Settings, themes, Ghostty config | `src/Cmux.Core/Config/` |
| Teams forwarding | `src/Cmux.Core/Services/TeamsNotificationService.cs`, `TeamsCardBuilder.cs` (payload + question cards) (+ Settings window section) |
| Teams ask & answer | `src/Cmux.Core/Services/TeamsAsk/` (question store, answer parser/processor/watcher, key map, stale-answer pane state `TeamsPaneState.cs`, "still waiting" follow-ups `TeamsFollowUpService`, "Message an agent" card `TeamsMessageCardService`, OSC `[update]` marker `TeamsUpdateMarker`, recipient, round-trip test); app glue `src/Cmux/Services/TeamsNotificationBridge.cs` (static services), `TeamsForwarding.cs` (testable notification → context → service path), `TeamsPaneHost.cs`, `PaneNotificationRelay.cs` (pane OSC → NotificationService on the UI thread); Away toggle `src/Cmux/ViewModels/TeamsAwayState.cs` + `Controls/TeamsAwayToggle.xaml`; flow setup `docs/teams-flow.md` |
| Agent status colors (working / idle / needs you) | state machine `src/Cmux.Core/Services/PaneActivityTracker.cs`; presets `src/Cmux.Core/Config/AgentStatusColors.cs`; `cmux hook` payload/mapping + pipe handler `src/Cmux.Core/Services/AgentHook.cs`; per-pane agent session record `src/Cmux.Core/Models/AgentSessionInfo.cs` + `Services/PaneAgentSessionStore.cs` (`pane-agents.json`, also `PaneStateSnapshot.AgentSession`); app glue `src/Cmux/Services/PaneActivityHub.cs`; visuals `src/Cmux/Controls/ActivityVisuals.cs` (`ActivityBadge`, `AttentionFlash`, `PaneActivityChrome`) |
| Restart & resume | `src/Cmux.Core/Services/SessionAutoSaver.cs` (debounced + periodic session.json saves); `src/Cmux.Core/Services/Resume/` (`PaneRestoreService` reattach/resume/shell-only decision + `RestoreLog`, `ResumeTyper` prompt wait + pre-typing, `ResumeCommandBuilder` + `RestoreBanner`, `AgentCommandLine` flag parsing, `ProcessTree` (Toolhelp/WMI + `AgentProcessDetector`), `PaneAgentTracker` + `IPaneAgentSessionSource` + `CompositeAgentSessionSource`); model `src/Cmux.Core/Models/AgentSessionInfo.cs` (`PaneStateSnapshot.AgentSession`); local banner `TerminalSession.WriteLocalNotice`; app glue `src/Cmux/Services/PaneResume.cs`, `src/Cmux/ViewModels/MainViewModel.AutoSave.cs`, Settings card `src/Cmux/Views/SettingsWindow.Resume.cs` |
| Agent attention sources + agent integration installers | sources/bell debounce in `PaneActivityTracker` (`AttentionSource`, `PaneActivityOptions.FromSettings`), hook toggles on `AgentHookHandler` (`ReportsEnabled`, `NotificationsEnabled`), sound/taskbar/pop-up in `PaneActivityHub.MaybeFlashTaskbar`; installers `src/Cmux.Core/Services/Integration/` (`ClaudeSettingsInstaller`, `CodexConfigInstaller`, `ClaudeBellOption`, `IntegrationFile` backup + atomic write, `CmuxExeLocator`); CLI `src/Cmux.Cli/IntegrateCommand.cs` (`cmux integrate`); Settings cards `src/Cmux/Views/SettingsWindow.Integration.cs`; `scripts/install.ps1 -ClaudeHooks` |
| Agent dashboard & timeline | pure logic `src/Cmux.Core/Services/AgentDashboard/` (`AgentDashboard` rows/order/duration text, `AgentTimelineRecorder` per-pane ring buffer + source inference, `AgentTimelineText` cleaning/icons, `AgentTimelineLog` daily JSONL + retention); settings `src/Cmux.Core/Config/CmuxSettings.AgentDashboard.cs`; app glue `src/Cmux/Services/AgentDashboardHub.cs` (event subscriptions, live source, navigator); UI `src/Cmux/ViewModels/AgentDashboardViewModel.cs`, `src/Cmux/Controls/AgentDashboardPanel.cs`, `src/Cmux/Views/AgentTimelineWindow.cs`, `src/Cmux/Views/MainWindow.Dashboard.cs`, `src/Cmux/Views/SettingsWindow.AgentDashboard.cs` |
| Command blocks (OSC 133) & file links | recording `src/Cmux.Core/Terminal/CommandBlock.cs` (`CommandBlock`, `CommandBlockTracker`, owned by `TerminalSession.Blocks`, fed by `OscHandler.CommandMark`), absolute line numbers `TerminalBuffer.LinesEvicted`, collapse row mapping `BlockViewMap.cs`, path detection/resolution `FilePathDetector.cs`, opener command builder `src/Cmux.Core/Services/FileOpener.cs`; UI `src/Cmux/Controls/TerminalControl.Blocks.cs` (gutter, hover toolbar, collapse, `Ctrl+Shift+Up/Down`, sticky header) and `TerminalControl.FileLinks.cs` (Ctrl+hover/click, toast); settings `CmuxSettings.Blocks.cs` + `src/Cmux/Views/SettingsWindow.Blocks.cs`; palette action `MainWindow.Blocks.cs` |
| Pane env vars for shells (`CMUX_PANE_ID`, …) | `src/Cmux.Core/Terminal/ProcessEnvironment.cs` (env block for `CreateProcess`), set in `SurfaceViewModel` for local and daemon sessions |

## 3. Commands

Run from the repo root (PowerShell or bash both fine):

```powershell
dotnet build Cmux.sln -c Debug                                           # must be warning-free (TreatWarningsAsErrors)
dotnet test tests/Cmux.Tests --filter "Category!=Live&Status!=KnownBug"  # the gate: must be 100% green
dotnet test tests/Cmux.Tests --filter "Category!=Live"                   # also shows KnownBug failures (expected)
dotnet test tests/Cmux.UiTests                                           # WPF tests: must be green
dotnet test tests/Cmux.Tests --filter "FullyQualifiedName~VtParser"      # focused run
```

Live tests (spawn a real shell under ConPTY with the user's profile; slow; opt-in):

```powershell
$env:CMUX_LIVE_TESTS = '1'
dotnet test tests/Cmux.Tests --filter "Category=Live" --logger "console;verbosity=detailed"
```

Install for the user (only when asked; see Safety rules): `powershell -ExecutionPolicy Bypass -File scripts\install.ps1 [-Force] [-Launch] [-ClaudeHooks]`.

Toolchain: .NET 10 SDK, C# 14 (`LangVersion 14`), nullable enabled, implicit usings, `TreatWarningsAsErrors`, `WarningLevel 7` (see `Directory.Build.props`). The UI targets `net10.0-windows10.0.17763.0`; Core/tests `net10.0-windows`.

## 4. Invariants (do not break)

**ConPTY / processes**
- `TerminalProcess` must set `STARTF_USESTDHANDLES` (with null handles) in `STARTUPINFOEX`. Without it, a shell spawned by a process whose stdio is redirected or absent (the daemon, test hosts) inherits those handles and writes its output **there instead of into ConPTY**. Symptom: missing output, only coloured prompt blocks visible.
- ConPTY emits `CSI ?9001h` (win32-input-mode) and `CSI ?1004h` at start. We ignore them on purpose; ConPTY falls back to plain VT input.

**Daemon-backed sessions**
- The UI-side `TerminalSession` mirrors output the daemon's own session also parses. Only the daemon may answer terminal queries (CPR `CSI 6n`, DA, DSR…). When `DaemonWrite != null`, the UI session must **not** reply, or the shell receives duplicate replies.
- The daemon outlives the app. After changing daemon or Core code, a running `cmux-daemon.exe` keeps the old code until it's stopped.

**Cells and text**
- A wide character occupies a `Width = 2` cell followed by a `Width = 0` continuation cell whose `Character` is `'\0'`. Never split a pair. Erase/insert/delete/resize must blank both halves.
- Supplementary-plane characters (emoji, Nerd Font Material icons U+F0000+): `Character` = high surrogate, `LowSurrogate` = low surrogate. Zero-width marks (combining, ZWJ, VS16) are attached to the previous cell's `Combining` string.
- Use `TerminalBuffer.AppendCellText` / `GetLineText` to turn cells into text. Code that needs column index == string index (URL detection, search) uses one char per cell (`UrlDetector.GetRowText`, placeholder `UrlDetector.WideContinuation`).
- `CharWidth.Of` must agree with ConPTY: East Asian Wide/Fullwidth and emoji-presentation code points = 2; text-presentation emoji, ambiguous width and Private Use Area (Nerd Font icons) = 1. A mismatch shifts the cursor relative to the shell and garbles PSReadLine redraws (e.g. doubled characters).

**Parser contract**
- `VtParser.OnPrint(char)` receives UTF-16 units (surrogate pairs as two calls). Invalid UTF-8 prints U+FFFD.
- `OnEscSequence(intermediates, final)` fires for **every** ESC sequence. `TerminalSession` wires only this one. `OnEscDispatch(byte)` fires only for intermediate-free escapes; don't wire both.
- The CSI `qualifier` carries private markers (`? > = <`) and intermediates (`SP ! $ …`). Plain commands in `HandleCsi` run only when `qualifier == ""`.
- Colon SGR sub-parameters (`38:2::r:g:b`, `4:3`) are normalised to semicolon form in the parser. `HandleSgr` only sees semicolons.
- OSC strings end on BEL or `ESC \`; raw 0x9C is **not** ST (it's a UTF-8 continuation byte). OSC payloads are UTF-8 decoded.

**Colors**
- `default(TerminalAttribute)` / `default(TerminalColor)` means **explicit black**, not "default colour". Always initialise with `TerminalAttribute.Default` / `TerminalColor.Default` (this caused black-on-black text once).
- Palette colours (SGR 30–37/40–47/90–97/100–107, `38;5;n`) are stored as **indexes** (`TerminalColor.FromPalette`) and resolved through the active theme's palette at render time (`Resolve(palette)`). Don't bake RGB at parse time. Truecolor stays RGB.

**Threading**
- The read thread mutates `TerminalBuffer` while the UI thread renders. Any UI-thread read of the buffer must hold `session.SyncRoot` (same object as `TerminalBuffer.SyncRoot`). The renderer copies the viewport under the lock (`CopyViewport`) and draws outside it.
- Session events (title, cwd, bell, notifications, Redraw, OutputReceived) are raised **outside** the lock. Never call `Dispatcher.Invoke` while holding it.
- Session events fire on the **read thread** (ConPTY reader / daemon listener), and `TerminalSession` swallows handler exceptions (`Debug.WriteLine` only). `NotificationService` is UI-affine (its collection is bound to the notification panel, the toast handler reads `Application.MainWindow`), so pane notifications go through `PaneNotificationRelay`, which adds them on the UI dispatcher. Adding from the read thread threw inside the collection-changed notification: the entry showed up but `NotificationAdded` never fired, so pane OSC notifications silently never reached Teams.

**Teams ask & answer (inbound)**
- One payload serves both flows: always send the Workflows envelope (`type`, `attachments`) **and** `kind` (`notify`/`question`), `card` (the Adaptive Card as a JSON **string**), `title`, `text`, `recipient` (user UPN), plus `questionId` for questions. The user's flow reads `card` and `recipient` for every Teams action; old template flows read `attachments`.
- The **question id is the capability** (128-bit random, `TeamsQuestionStore.NewId`). `TeamsAnswerProcessor` acts on an answer file only if, in this order: it parses → the id is well formed → the file name equals `data.questionId` → the id is a question this cmux issued (persisted in `teams-ask-state.json`) → not answered yet → not expired → responder soft check (`responder.userPrincipalName` must equal the configured Recipient or the account learned from the first valid answer; skipped when either is unknown) → valid action → the pane still exists. The question is **claimed before typing** (`TryClaim`, atomic, persisted): an answer is delivered at most once, also across restarts. Never weaken or reorder these checks.
- Answers are only **typed** into a pane via `TerminalSession.Write`: `SanitizeTypedText` strips every control character (no smuggled ESC/Ctrl sequences), newlines become spaces, and Enter is a separate write after `EnterDelay` (Claude Code/Codex treat text+CR in one chunk as a paste). Question cards have **no option buttons**: the question, the choices as a text hint (`--options` → "Reply with one of: …", `--menu` → "Reply with the number: 1) …"), a text box (`answer`) and one **Send** button with action `text` (types the text box, then Enter; **empty text = Enter alone**). Key buttons and type-without-Enter buttons left agents waiting on the phone; don't bring them back. The parser still accepts older cards' actions: `text:<label>` (types the label, then Enter) and keys from the `TeamsAnswerKeys.KeySequences` whitelist (`!1`…`!9`, `!y`, `!n`, `!enter`, `!esc`, `!up`, `!down`, `!tab`, `!ctrl-c`; no Enter). Never execute anything host-side.
- **Never type a stale answer into a shell prompt.** A question records the pane's state when issued (`TeamsQuestion.IssuedState`: `TerminalSession.PromptCount`, raised by OSC 133;A / 633;A / 9;12 / 9;9 via `OscHandler.PromptDrawn`, and whether the shell had a child process, `ShellChildProcesses`; shell pid from `TerminalSession.ShellProcessId`, which daemon sessions get from `DaemonSessionInfo.ProcessId`). Right after the claim and before typing, `TeamsPaneSnapshot.IsStale` compares it with now: a prompt drawn since, or child then / none now, means the agent exited. Then nothing is typed, the answer stays claimed, the file goes to `rejected/` (`agent finished`), and `TeamsAnswerProcessor.NotifyUser` sends a not-rate-limited notify card (`TeamsNotificationService.SendNoticeAsync`). No signal = deliver as before. Follow-up questions inherit the original question's baseline (`TeamsFollowUpService.BaselineFor`), and no follow-up is sent once the pane is back at a prompt. `IssuedState` is in memory only (counters restart with the app).
- `--menu` questions persist `MenuCount`; a `text` answer that is exactly one digit 1..n (n ≤ 9, after trimming) is typed **without** Enter (`TeamsAnswerProcessor.IsMenuDigit`): single-key menus (`ReadKey`) leave the Enter in the input buffer, where it answered the agent's next prompt. Everything else keeps text + Enter.
- A card takes one response (the flow then shows "✅ Sent to cmux"), so after delivering an answer `TeamsFollowUpService` watches that pane's raw output (`ITeamsPaneHost.WatchOutput` → `TerminalSession.RawOutputReceived`, raised by the ConPTY read loop **and** `FeedOutput`; subscribed before typing, unsubscribed when the window ends). No `\n` within `TeamsFollowUpSeconds` (default 8, 0 = off) → a new "<pane> is still waiting" question for the same pane via the normal dispatch path (`Send` → `TeamsForwarding.Forward`, so focus/defer/Away apply), with the original body, options and menu. At most `MaxFollowUps` (3) per original question; none after local input (`OnLocalInput`) or pane close. Only questions issued through `TeamsAskService.IssueQuestionFor` (the dispatch question provider) are remembered (in memory). Logs `FOLLOWUP sent q=… after=… pane=…` / `FOLLOWUP skipped reason=…`; the typed summary goes on the card only, never into the log.
- Questions are never rate limited (each is its own card and flow run); only `notify` cards are. Several outstanding questions per pane are fine; an older card still works if it is outstanding and the pane exists.
- **Only when cmux isn't focused** drops plain notifications raised while cmux is focused, but never drops questions: they wait in `TeamsNotificationService`'s pending queue (per pane, in order) and go out on `OnAppFocusChanged(false)` (main window deactivated/minimized) or after `TeamsQuestionIdleSeconds` of system-wide idle (`UserIdle`, `ProcessPendingAsync` on a 5 s timer in the bridge). Keyboard/paste input to a pane (`TerminalControl.UserInputWritten` → `OnLocalInput`) cancels that pane's unsent questions only; sent questions stay answerable. Teams answers typed via `TeamsPaneHost` do not count as local input. **Away from cmux** (`CmuxSettings.TeamsAway`, title bar pill / `Ctrl+Shift+Y`) overrides focus: nothing is dropped or deferred for focus, and turning it on flushes the pending queue (`OnAwayChanged(true)`).
- The answers folder is OneDrive-synced: never read a file on first sight. Handle it only after size+mtime are stable for `StableFor`, it opens with `FileShare.Read` (no writer), and the name isn't a temp/placeholder (`~$*`, `.*`, `*.tmp`, `*.partial`). FileSystemWatcher is only a hint; the periodic rescan is the source of truth. Handled files move to `processed/` or `rejected/` (+ `.reason.txt`), capped at 200.
- The inbound log records decision + reason + a 6-char question-id prefix + pane id only: never answer text, full question ids or file names (they are the id), or the webhook URL.
- **Updates** (`TerminalNotification.IsUpdate`: `cmux notify --update`, or an OSC notification whose title/body starts with `[update]`, stripped by `TeamsUpdateMarker` in `PaneNotificationRelay`) don't wait for a reply. `TeamsNotificationService.DispatchUpdateAsync` applies the **plain-notification** rules (skipped while focused unless Away, agent filter, per-pane rate limit on its own `update|<pane>` slot, bursts counted) and never defers. Only once it is really sent does it get a question (`TeamsQuestion.Kind = "update"`, via `IssueQuestionFor`, which does **not** `Remember` it: no follow-ups), sent as `kind: question` (title "ℹ <pane>: <title>", placeholder "Reply (optional)…", button "Send to agent"); a pane-less update is a plain `notify` card. A reply is typed like an answer (same claim, sanitization, stale rule) except that an **empty reply types nothing** (`empty message`) and only the plain `text` action is accepted. Pane status trackers must ignore `IsUpdate` (the agent isn't waiting).
- **"Message an agent" card** (`TeamsMessageCardService`, setting `TeamsMessageCardEnabled`, default on): one live card (`TeamsAskState.MessageCardId`, persisted), `kind: question`, `TeamsQuestion.Kind = "message"`, no pane of its own. Its `Input.ChoiceSet` `pane` offers open panes ("workspace / pane title") whose values are random per-card tokens (`TeamsQuestion.Choices`, persisted); **raw pane ids never go on a card**. The answer's `data.pane` must be a token of **that** card (`FindChoice`, exact match) mapping to a pane that still exists; then the usual checks, claim, and typing apply, plus: empty text types nothing, and nothing is typed when the pane's shell has no child process (`TeamsAnswerProcessor.IsAtShellPrompt`; there is no issue-time baseline), with a notice instead. Any submission of the live card (`TeamsAnswerProcessor.Handled`) posts a fresh one at once; otherwise a new card only when none/expired, or the **set of pane ids** changed and the last card is ≥ 5 min old (`RefreshInterval`); a failed post retries after 1 min; no panes = no card. Titles changing don't count. A replaced card gets `SupersededBy` and keeps working. Log: `MESSAGECARD posted|failed q=… reason=…`.
- Card lifetime: `TeamsQuestionLifetimeHours`, clamped by `TeamsAskOptions.LifetimeFromHours` to 1 h … 720 h (the flow's 30-day wait limit). Any outstanding card (question, update, message) of an existing pane can be answered until then.
- Teams forwarding is **never silent**: `TeamsNotificationService.DispatchAsync` logs one `DISPATCH outcome=… kind=question|notify|update pane=… src=…` line per notification (not when Teams is off), `IssueQuestion` logs `ISSUED` / `NOT ISSUED (reason)`, and the bridge logs `ERROR <where>: <ExceptionType>: <redacted message>` instead of empty `catch {}` blocks. Keep it that way when adding code paths.
- cmux sets `CMUX_PANE_ID`, `CMUX_SURFACE_ID`, `CMUX_WORKSPACE_ID` in every shell (local: `TerminalProcess` env block; daemon: `DaemonRequest.Environment`). `cmux notify`/`ask` send them so the app attributes the call to that pane.

**Agent status colors**
- The state machine lives in Core (`PaneActivityTracker`), pure and clock-injectable; test transitions there, not in the UI. Signal order: pending attention (notification / `cmux ask` / Teams question / BEL from an unfocused pane / hook `needs-input`; cleared by local input, a delivered Teams answer, a prompt marker or a hook `working`/`idle`) → explicit hook report (until the next report or 10 min without output) → OSC 9;4 progress → recent output in an agent pane → Idle in an agent pane → None. A pane without agent signs (process match, hook, notification, progress) is never decorated; a prompt marker (OSC 133;A / 633;A / 9;12 / 9;9) means the agent exited.
- **No per-chunk UI work.** `OnOutput` runs on the read thread for every ConPTY chunk: it only updates fields under the tracker's lock (O(1), no allocation, no events). States are recomputed and `StateChanged` raised only by `Tick()`, which `PaneActivityHub` calls on the UI thread from a 400 ms `DispatcherTimer` and right after UI-thread edge events; read-thread edges (bell, prompt) queue one coalesced dispatcher flush. Only real state changes reach the view models. Keep it that way: never `Dispatcher.Invoke` from a session output handler.
- Output within 300 ms of a local keystroke and within a per-keystroke byte budget is treated as echo (`EchoBytesPerInput`), not work.
- Colors are never the only cue (the user is red/green color-blind): working shows a spinner (static ⟳ without Windows animations), needs-you a "!" and an opacity pulse (40 % → 100 %), and badges set tooltips and `AutomationProperties.Name`. The visual controls are code-only so they render without the app's theme resources (UI tests). All agent status settings default to on; missing keys in an old settings.json keep the initializer values.
- `cmux hook` must stay silent (no stdout: agents may read hook output), fast, and exit 0 in every case, including cmux not running (`NamedPipeClient.PipeExists` answers without waiting for a connect timeout). It forwards only the event name, session id, cwd and the Notification message, never the prompt, tool input or transcript; `AgentSessionInfo` stores ids, cwd and agent name only.
- **Never block the agent's hooks.** Starting `cmux.exe` takes up to ~1 s, so every hook cmux installs is `"async": true` (Claude Code doesn't wait for it) and only for the five events the status needs (`ClaudeSettingsInstaller.Events`: SessionStart, UserPromptSubmit, Notification, Stop, SessionEnd). Don't add per-tool events (`PreToolUse`/`PostToolUse`: one process per tool call) or synchronous hooks; a synchronous cmux entry counts as not installed (`Partial`) and Install/Repair makes it async. Hooks point at the **installed** `cmux.exe` (`CmuxExeLocator`: next to the app unless that's a `bin\Debug|Release` build, else `%LOCALAPPDATA%\Programs\cmux`, else PATH), written as `"C:/…/cmux.exe" hook --agent claude` (forward slashes work from cmd, PowerShell and Git Bash).
- **Attention sources are settings** (all default on except `AttentionBellFromFocusedPane`; `AttentionPlaySound` off): notifications and Teams questions are gated in `PaneActivityTracker.OnAttention(pane, AttentionSource)`, the bell in `OnBell` (focused-pane sub-option, per-pane debounce `BellDebounce` measured from the last bell that *counted*, so a burst can't re-mark a pane the user just answered or re-flash an acknowledged one), hooks in `AgentHookHandler` (off = no state report and no notification, but the session record for resume is still kept). Updates (`IsUpdate`) never mark a pane. The sound is throttled to once per 5 s (`Throttle`).

**Agent dashboard & timeline**
- The dashboard and timeline only **consume** pane state (`PaneActivityTracker.StateChanged`, `NotificationService.NotificationAdded`, `TeamsAskService.QuestionIssued`, `TeamsAnswerProcessor.Handled`, `PaneAgentSessionStore.Changed`, `PaneRestoreService.ResumePrepared`, the wrapped `TeamsFollowUpService.Send`); they never feed the tracker. `AgentDashboardHub.Attach` runs right after `PaneActivityHub.Attach` (it subscribes to the store the hub just created). Local input reaches the recorder **before** `PaneActivityHub.OnLocalInput`, so the first keystroke while a pane needs you is recorded as "answered (typed locally)".
- **No per-chunk work, no UI work while hidden.** The recorder is fed by edge events only. The panel refreshes on a 400 ms `DispatcherTimer` only while visible, and only when something changed (or every 15 s for the duration texts); rows are rebuilt only when the computed list differs.
- **Privacy:** the timeline never stores prompt or answer text. Answer events carry the source (`input` / `teams`) and at most a length; follow-ups record the card title only (the card body quotes the typed answer). Notification titles/bodies go through `AgentTimelineText.Clean` (one line, control characters dropped, `CommandLogService.RedactSecrets`, URLs cut to their host, truncated). Session ids are stored as 8-char prefixes. The JSONL path is injectable (`AgentTimelineLog` directory); tests use temp folders.
- State-change sources are inferred: the edge signal noted within 2 s before the change wins (hook / notification / teams / input); otherwise needs-you = bell, None = shell prompt, else output. A closed pane's final None is not recorded. Sorting: needs you (longest waiting first) → working (longest first) → idle (most recent first) → agent exited.
- Shortcut `Ctrl+Shift+G` (`Ctrl+Shift+A` is Agent Chat). The panel, column and toolbar button are created in code next to the Agent Chat column (`MainWindow.Dashboard.cs`); `MainWindow.xaml` has no dashboard markup.

**Restart & resume**
- The layout must never depend on a clean exit: `MainViewModel` saves session.json ~1 s after layout changes (workspaces/surfaces collections, `RootNode`, `FocusedPaneId`, names, selection) and every `AutoSaveIntervalSeconds` via `SessionAutoSaver`. The state is built on the UI thread (`Dispatcher.Invoke`), the file written on the timer thread through the atomic `SessionPersistenceService.Save`. `SaveSession` (close) calls `StopAutoSave()` first, and `SessionAutoSaver.Dispose` waits for an in-flight write, so an older autosave can never overwrite the final save. New `PaneStateSnapshot` fields must also be copied in `SessionPersistenceService.ClonePaneSnapshot` and `MainViewModel.RestoreSession`.
- Restored panes are registered (`PaneResume.ExpectRestore`) before their sessions start. Daemon `CreateSession` with `IsExisting` = reattach: **nothing is typed** (the agents still run). A new shell (new daemon session, local fallback, daemon lost while running) = resume mode. Panes from splits/duplicates are never registered, so they never get a banner or a command.
- Resume mode **never presses Enter** and never runs anything: the command goes through `TeamsAnswerKeys.SanitizeTypedText`, session ids must match `[A-Za-z0-9._-]` (else "continue last"), and it is typed only once the new shell is at its prompt (prompt marker + short settle, or ~3 s of output silence; nothing after 30 s).
- The banner is written with `TerminalSession.WriteLocalNotice`: directly into the buffer under the lock, on the blank row below the cursor, cursor untouched. Don't feed it through the parser (it could land inside a sequence the read thread split across chunks) or move the cursor (ConPTY's absolute cursor positions would then be a row off). Don't write it before the shell's first output: ConPTY's startup `CSI 2J` clears it.
- `AgentSessionInfo.LaunchArgs` holds whitelisted flags only and session ids parsed from a command line must be UUIDs: prompt text from an agent's command line must never be stored or logged. `restore.log` has one line per pane with 8-char pane/session prefixes.

**Rendering**
- Non-ASCII glyphs (icons, emoji, CJK, anything with `Combining`) are drawn individually at their grid column (fallback fonts have different advance widths). ASCII is batched into runs.
- **Highlighting is render-only and default-fg-only.** Highlight rules run in `TerminalControl.Render` on the row copy taken under the lock (`ApplyRowHighlights` changes `_rowFg` and the `_rowCells` copy), never on `TerminalBuffer`, so copy, search, snapshots and transcripts are unaffected. Only cells with `Foreground.IsDefault`, not inverse/hidden/selected, are recolored (`HighlightRuleSet.IsEligible`); colors a program chose always win. Results are cached per row text (`HighlightRowCache`), nothing runs per output chunk. Regexes are compiled once (shared `HighlightRuleSet.FromSettings`) with a 5 ms per-match timeout: a timed-out row isn't cached and a rule that keeps timing out is suspended. Match indexes map to columns through the one-char-per-cell row text (`HighlightRuleSet.BuildRowText`, same scheme as `UrlDetector.GetRowText`). Keep the built-in palette color-blind safe (blue/orange/cyan/yellow/magenta; no red-vs-green distinctions).
- **Command blocks are render-only and main-screen-only.** Marks (OSC 133/633 A/B/C/D, 633;E) are recorded by `CommandBlockTracker.OnMark` inside the parser, under the buffer lock, at the cursor where the shell printed them: O(1) bookkeeping per mark, nothing per output chunk, no events. Marks while the alternate screen is active are ignored. Blocks use **absolute line numbers** (`TerminalBuffer.LinesEvicted` + scrollback index / + `ScrollbackCount` + screen row), stable under scrolling, resize and scrollback trimming; `Prune` drops blocks whose lines were all evicted. Any new code that adds main-screen lines to `_scrollback` must go through `AddScrollbackLine`, and code that drops them must bump `_linesEvicted` (`EvictAllScrollback`), or block positions drift. A new prompt (A) drops blocks at/below its line (clear screen overwrote them).
- The renderer snapshots visible blocks in `PrepareViewport` while it holds the lock for `CopyViewport` and draws from the snapshot. The cell grid is drawn under a `TranslateTransform(GridLeft)` when the gutter is on: mouse code must convert points with `CellFromPoint`, never `pos.X / _cellWidth`.
- **Collapse never remaps the live screen.** Only finished blocks whose output is entirely in the scrollback can be collapsed (`CommandBlockTracker.CanCollapse`), so at the live view (cursor, mouse reporting, search highlights in screen rows, ConPTY's absolute positions) rows are always 1:1. When scrolled back with collapsed rows in view, view rows map to lines through `_rowAbs`/`_rowPlaceholder` (`BlockViewMap`): selection copy (`GetSelectedTextLocked`), word selection (`ScrollOffsetForRow`), wheel scrolling (`ScrollByLines`, a placeholder counts as one row) and URL/path hover (which read the rendered `_viewport` row) all go through that map. The buffer, transcripts, snapshots and search are unchanged.
- Block status cues are never color alone: ✓ blue / ✗ orange + exit code (`BlockSuccessColor`/`BlockFailureColor`, the highlight palette), ⋯ running, • unknown.
- **File links never go through a shell.** `FileOpenerCommandBuilder` returns an executable + argument list (`ProcessStartInfo.ArgumentList`); custom templates are split into arguments before `{file}`/`{line}`/`{col}` are substituted, the executable token can't contain placeholders, batch-file openers are refused for paths with cmd metacharacters, and the System opener only selects executables/scripts in Explorer. Only existing files are opened. Path detection runs only on Ctrl+hover (row text of the rendered row, one char per cell), with a regex timeout + one retry.
- Re-run types `CommandBlockTracker.SanitizeForRetype(command)` (no control characters, newlines → spaces) and never presses Enter, and only while the shell is at a prompt (`IsAtPrompt`).
- Terminal fonts go through `TerminalFontResolver.Resolve`: configured font → monospace fallback → installed Nerd Font (Mono preferred) → Segoe UI Symbol/Emoji. Fonts may be per-user installs (`%LOCALAPPDATA%\Microsoft\Windows\Fonts`), so don't check `C:\Windows\Fonts` only.

## 5. Safety rules

- **Never touch the user's real data** in tests or experiments: `%LOCALAPPDATA%\cmux\` (settings, sessions, logs, `cmux.env`). Use temp directories via the services' injectable storage paths.
- **Never connect to, stop, or replace the user's running `cmux-daemon.exe` / `cmuxw.exe`** without explicit permission: stopping them closes the user's shells. Tests must use unique random pipe names and in-process servers.
- **Secrets:** the Teams webhook URL lives in `%LOCALAPPDATA%\cmux\cmux.env` (`CMUX_TEAMS_WEBHOOK_URL=`) and/or the user environment variable of the same name. Anyone with it can post to the user's Teams. Never print, log, commit, or paste it (including in test output, commit messages, PR text). Tests must never send real HTTP requests. Use a fake `HttpMessageHandler`. `.gitignore` blocks `*.env`.
- **Teams answers:** tests must use temp folders for the answers folder, state (`teams-ask-state.json`) and log (`teams-inbound.log`) via the injectable paths on `TeamsAskService` (see `AskHarness`), never the real OneDrive folder or `%LOCALAPPDATA%\cmux`. Never drop files into the user's real `OneDrive\cmux\answers`: a running cmux would type an answer to an outstanding question into a live pane. Never weaken the questionId / outstanding / answered-once / pane-exists / responder checks to make a test pass.
- Don't push, open PRs, or install over the user's copy unless asked.
- **Agent config files** (`~/.claude/settings.json`, `~/.codex/config.toml`): tests and experiments use temp files only (`ClaudeSettingsInstaller` / `CodexConfigInstaller` take the path; `cmux integrate` has hidden `--settings-path` and `--cmux-settings`). The installers must never break the user's file: parse leniently (comments, trailing commas) but refuse and write nothing when it isn't valid JSON / has an unexpected shape; keep unknown keys and other events', matchers' and programs' hooks; back up to `<file>.cmux-bak-<timestamp>` before every write; write atomically (temp in the same folder + rename); don't rewrite when nothing changes (idempotent); touch only entries whose command contains `cmux.exe" hook` / `cmux.exe hook` / `cmux hook` (Codex: a single-line top-level `notify` whose program is cmux and second item `hook`; anything else is refused). The bell option remembers Claude Code's previous `preferredNotifChannel` in cmux's settings (`ClaudeNotifChannelRemembered` / `ClaudePreviousNotifChannel`) and only restores it if the value is still `terminal_bell`. `cmux integrate` may print (unlike `cmux hook`) and works without the app running.

## 6. Testing conventions

- xUnit + FluentAssertions; match the style of existing tests. One behaviour per test; name `Thing_Condition_Expected`.
- **Assert correct behaviour** (what xterm / Windows Terminal does), not what the code currently does.
- A real bug you won't fix now: keep the failing test, tag `[Trait("Status", "KnownBug")]`, add a one-line comment saying what's wrong and where. When you fix it, remove the trait.
- Real-shell tests: `[Trait("Category", "Live")]` and return early unless `CMUX_LIVE_TESTS=1`.
- Terminal tests can drive a `TerminalSession` without a process: `session.FeedOutput(Encoding.UTF8.GetBytes("..."))`, then inspect `session.Buffer`. Write ESC as `\u001b` in C# literals (`"\x1b7"` parses as `\x1b7` = U+01B7).
- Feed realistic output split at every byte boundary when testing the parser (ConPTY chunks arbitrarily).
- UI tests: use the STA helper (`tests/Cmux.UiTests/Sta.cs`) and `TerminalHarness` (offscreen `RenderTargetBitmap`). The harness turns highlight rules off (independent of the user's settings); pass `highlight: HighlightRules.Build(true, null, null)` to test them. Command blocks/file links are off too (`blocks: BlockOptions.AllOn` to test them; `CellRect` accounts for the gutter); block copies go to `harness.Copied`, never the real clipboard. Drive the mouse with `HandleMouseMoveAt` / `HandleLeftButtonDown` (they take the modifier keys) and file opening with a fake `IFileLinkOpener`.
- Every bug fix comes with a test that fails before and passes after.
- Tests that wait on real timers or assert wall-clock budgets go in `[Collection("RealTimeTimers")]` (or `"DaemonIpc"`), which run without parallelization: in a parallel full run, delays stretch and such tests flake. Prefer an injectable clock when you can.

## 7. Code conventions

- Match surrounding code: naming, comment density, file-scoped namespaces, `var` usage, expression-bodied members.
- Comments explain *why* (protocol quirks, ConPTY behaviour), not *what*.
- Keep `dotnet build` warning-free; don't suppress warnings to get there.
- Repo stores LF line endings (git normalises; working copies may be CRLF). Don't mass-reformat files.

## 8. Git workflow

- Remotes: `origin` = `TalRemez/cmux_windows` (this fork), `upstream` = `mkurman/cmux-windows`.
- Branches: `main` is the current version; work goes on a feature branch off `main`. `upstream-main` mirrors `upstream/main` (never commit to it). `fixes` is a legacy alias of `main` and may be deleted.
- Commit messages: imperative summary line, body explaining why. End with the co-author trailer your harness specifies.
- **Parallel agents:** give each agent its own `git worktree` (`git worktree add ../cmux-wt-<name> -b swarm-<name> main`) and a disjoint set of files it owns. Parallel `dotnet build`s in one folder fight over `obj/`. Merge branches into `main` one at a time and run the full gate after each merge. **While several agents run in parallel, each agent runs only the tests around what it touched** (`dotnet test … --filter "FullyQualifiedName~<Area>"`, once) plus one warning-free `dotnet build Cmux.sln` at the end, and lists its filters in its report; the coordinator runs the full suites when merging. Parallel full-suite runs saturate the machine. Cross-agent API changes go through the coordinator.

## 9. Debugging recipes

- **What did the shell actually send?** Use the live repro test (`tests/Cmux.Tests/LiveShellRepro.cs`, `CMUX_LIVE_TESTS=1`). It dumps screen text, per-cell colours, and writes raw ConPTY bytes to `%TEMP%\cmux-raw.bin` (`od -c` it). Set `CMUX_REPRO_CMD` / `CMUX_REPRO_WAIT` (ms) to change the shell/wait.
- **What does the window look like?** Capture the `cmuxw` window with `PrintWindow` (PowerShell + `user32.dll` `GetWindowRect`/`PrintWindow`, `SetProcessDPIAware` first) to a PNG and look at it. Crop and zoom regions to inspect cells.
- **Daemon issues:** `%LOCALAPPDATA%\cmux\daemon-debug.log`. Transcripts at session close: `%LOCALAPPDATA%\cmux\logs\terminal\<date>\`. An empty transcript means the buffer was empty, i.e. output never reached the emulator.
- **Swallowed exceptions:** `TerminalSession` catches parser exceptions per chunk and `TerminalControl` catches render exceptions (`RenderFailures` counter, `Debug.WriteLine`). Attach a `TraceListener` in tests to surface them.
- **Compare against the original code:** `git worktree add ../cmux-orig <commit>` and run the same test there.

## 10. Definition of done

1. `dotnet build Cmux.sln` succeeds with no warnings.
2. `dotnet test tests/Cmux.Tests --filter "Category!=Live&Status!=KnownBug"` and `dotnet test tests/Cmux.UiTests` are fully green.
3. New behaviour and fixed bugs have tests; fixed `KnownBug` tests have their trait removed.
4. No secrets, user data, or machine-specific paths in the diff.
5. README.md / AGENTS.md updated if you changed install steps, commands, file locations, or an invariant above.
