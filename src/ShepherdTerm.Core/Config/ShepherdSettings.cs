using System.Text.Json.Serialization;

namespace ShepherdTerm.Core.Config;

/// <summary>
/// Application-wide settings with sensible defaults.
/// Serialized to/from settings.json via <see cref="SettingsService"/>.
/// </summary>
public partial class ShepherdSettings
{
    // ── Appearance ──────────────────────────────────────────────

    public string FontFamily { get; set; } = "Cascadia Code";
    public int FontSize { get; set; } = 14;
    public string ThemeName { get; set; } = "Default Dark";
    public bool UseCustomTerminalColors { get; set; } = false;
    public string CustomTerminalBackground { get; set; } = "";
    public string CustomTerminalForeground { get; set; } = "";
    public string CustomTerminalCursor { get; set; } = "";
    public string CustomTerminalSelection { get; set; } = "";
    /// <summary>Background of the strip at the top of each pane (and the sticky command header), hex; empty = theme default.</summary>
    public string PaneHeaderBackground { get; set; } = "";
    /// <summary>Pane header title color, hex; empty = black or white, whichever reads better on the background.</summary>
    public string PaneHeaderForeground { get; set; } = "";
    public double Opacity { get; set; } = 1.0;
    public string CursorStyle { get; set; } = "bar"; // bar | block | underline
    public bool CursorBlink { get; set; } = true;
    public int CursorBlinkMs { get; set; } = 530;
    public double LineHeight { get; set; } = 1.0;
    public int Padding { get; set; } = 0;

    // ── Terminal ────────────────────────────────────────────────

    public string DefaultShell { get; set; } = "";
    public string DefaultShellArgs { get; set; } = "";
    public int ScrollbackLines { get; set; } = 10_000;
    /// <summary>Lines scrolled per mouse-wheel notch; 0 = the Windows setting.</summary>
    public int ScrollLinesPerNotch { get; set; } = 0;
    public bool BellSound { get; set; } = false;
    public bool VisualBell { get; set; } = true;
    public bool BracketedPaste { get; set; } = true;
    public string WordSeparators { get; set; } = " \t\n{}[]()\"'`,:;<>";

    // ── Behavior ────────────────────────────────────────────────

    public bool RestoreSessionOnStartup { get; set; } = true;
    /// <summary>Open the Agent Chat panel when Shepherd Term starts (Ctrl+Shift+A toggles it at any time).</summary>
    public bool AgentChatVisibleOnStartup { get; set; } = true;
    public bool ConfirmOnClose { get; set; } = true;
    public bool AutoCopyOnSelect { get; set; } = false;
    public bool CtrlClickOpensUrls { get; set; } = true;
    public int AutoSaveIntervalSeconds { get; set; } = 30;
    public bool CaptureTranscriptsOnClose { get; set; } = true;
    public bool CaptureTranscriptsOnClear { get; set; } = true;
    // 0 = keep logs forever (no cleanup)
    public int CommandLogRetentionDays { get; set; } = 90;
    // 0 = keep captures forever (no cleanup)
    public int TranscriptRetentionDays { get; set; } = 90;

    // ── Agent status colors ─────────────────────────────────────
    // Everything is on by default; missing keys in an older settings.json keep these defaults.

    /// <summary>Color panes, tabs and workspaces by what their agent is doing (working / idle / needs you).</summary>
    public bool AgentStatusEnabled { get; set; } = true;
    /// <summary>Non-color cues next to the colors: spinner (working), "!" (needs you), hollow ring (idle).</summary>
    public bool AgentStatusGlyphs { get; set; } = true;
    /// <summary>Pulse panes / badges that need you.</summary>
    public bool AgentStatusPulse { get; set; } = true;
    /// <summary>Flash a workspace in the sidebar while one of its panes needs you.</summary>
    public bool AgentStatusFlashWorkspaces { get; set; } = true;
    /// <summary>Flash the taskbar button when a pane starts needing you while Shepherd Term isn't focused.</summary>
    public bool AgentStatusFlashTaskbar { get; set; } = true;
    /// <summary>Restore Shepherd Term if minimized and show it on top (without taking keyboard focus) when a pane starts needing you.</summary>
    public bool AgentStatusPopWindow { get; set; } = true;
    /// <summary>BEL from a pane that isn't focused means it needs you (attention source "Terminal bell").</summary>
    public bool AgentStatusBellMeansAttention { get; set; } = true;
    /// <summary>Status dot on each tab.</summary>
    public bool AgentStatusTabDots { get; set; } = true;
    /// <summary>"2 need you · 1 working" in the status bar.</summary>
    public bool AgentStatusBarCounts { get; set; } = true;
    /// <summary>Output within this many seconds means "working".</summary>
    public int AgentStatusWorkingWindowSeconds { get; set; } = 3;
    /// <summary>Color preset: "Default" (blue / black / red), "ColorBlind" (blue / grey / yellow) or "Custom".</summary>
    public string AgentStatusPreset { get; set; } = AgentStatusColors.DefaultPreset;
    public string AgentStatusWorkingColor { get; set; } = AgentStatusColors.Default.Working;
    public string AgentStatusIdleColor { get; set; } = AgentStatusColors.Default.Idle;
    public string AgentStatusNeedsInputColor { get; set; } = AgentStatusColors.Default.NeedsInput;

    // ── Agent attention: what marks a pane "needs you" (sources) ──
    // Missing keys in an older settings.json keep these defaults (all on except the focused-pane bell).

    /// <summary>Notifications from panes (OSC 9/99/777, <c>sterm notify</c>/<c>ask</c>) mark the pane.</summary>
    public bool AttentionFromNotifications { get; set; } = true;
    /// <summary>Agent hooks (<c>sterm hook</c>, Claude Code / Codex) set the pane state; off = state reports and the hook's notification are ignored.</summary>
    public bool AttentionFromHooks { get; set; } = true;
    /// <summary>A hook "needs your input" (Notification event) also creates a Shepherd Term notification (panel, badge, Teams).</summary>
    public bool AttentionHookCreatesNotification { get; set; } = true;
    /// <summary>A bell even from the pane the user is looking at (while Shepherd Term is active) marks it. Needs <see cref="AgentStatusBellMeansAttention"/>.</summary>
    public bool AttentionBellFromFocusedPane { get; set; } = false;
    /// <summary>Bells within this many seconds of the last one that counted are one attention event (agents ring repeatedly).</summary>
    public double AttentionBellDebounceSeconds { get; set; } = 2;
    /// <summary>Teams questions (<c>sterm ask</c> sent to Teams) mark the pane.</summary>
    public bool AttentionFromTeamsQuestions { get; set; } = true;
    /// <summary>Play the Windows "exclamation" sound when a pane starts needing you (at most once per 5 s).</summary>
    public bool AttentionPlaySound { get; set; } = false;

    // ── Claude Code integration (Settings → Claude Code integration, sterm integrate claude) ──

    /// <summary>True when Shepherd Term set Claude Code's <c>preferredNotifChannel</c> to <c>terminal_bell</c> and remembers what was there.</summary>
    public bool ClaudeNotifChannelRemembered { get; set; } = false;
    /// <summary>Claude Code's <c>preferredNotifChannel</c> before Shepherd Term set it (null = the key was absent); restored when the bell option is turned off.</summary>
    public string? ClaudePreviousNotifChannel { get; set; }

    // ── Restore & resume (after the pane's shell is gone: reboot, killed daemon) ──

    /// <summary>Pre-type the agent's resume command at the new prompt (never presses Enter).</summary>
    public bool ResumePreTypeCommands { get; set; } = true;
    /// <summary>Add the agent's skip-permissions flag to the resume command: same as started, always or never.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<ResumeSkipPermissionsMode>))]
    public ResumeSkipPermissionsMode ResumeSkipPermissions { get; set; } = ResumeSkipPermissionsMode.SameAsStarted;
    /// <summary>Show the one-line "Shepherd Term restarted" notice in restored panes.</summary>
    public bool ResumeShowBanner { get; set; } = true;
    /// <summary>Claude Code with a known session id. <c>{sessionId}</c>; optional <c>{flags}</c>.</summary>
    public string ResumeClaudeCommand { get; set; } = "claude --resume {sessionId}";
    /// <summary>Claude Code when the session id is unknown.</summary>
    public string ResumeClaudeContinueCommand { get; set; } = "claude --continue";
    /// <summary>Codex with a known session id.</summary>
    public string ResumeCodexCommand { get; set; } = "codex resume {sessionId}";
    /// <summary>Codex when the session id is unknown.</summary>
    public string ResumeCodexLastCommand { get; set; } = "codex resume --last";

    // ── Microsoft Teams notifications ───────────────────────────
    // The webhook URL itself is a bearer-capability secret and is stored in
    // the DPAPI secret store (see TeamsNotificationService.WebhookSecretName),
    // never in settings.json.

    public bool TeamsNotificationsEnabled { get; set; } = false;

    /// <summary>
    /// Show experimental features (currently the Microsoft Teams integration) in the UI. Off by
    /// default; anyone who already turned Teams on keeps seeing it (<see cref="ExperimentalVisible"/>).
    /// </summary>
    public bool ShowExperimentalFeatures { get; set; } = false;

    /// <summary>Whether experimental UI is shown: the switch is on, or Teams is already in use.</summary>
    [JsonIgnore]
    public bool ExperimentalVisible => ShowExperimentalFeatures || TeamsNotificationsEnabled;
    /// <summary>
    /// Only forward when no Shepherd Term window is focused/active. Plain notifications raised while Shepherd Term is
    /// focused are dropped; questions wait until Shepherd Term loses focus or the user goes idle.
    /// </summary>
    public bool TeamsOnlyWhenInactive { get; set; } = true;
    /// <summary>A question that waits because Shepherd Term was focused is sent after this many seconds without input.</summary>
    public int TeamsQuestionIdleSeconds { get; set; } = 60;
    /// <summary>
    /// After an answer from Teams is typed into a pane, wait this many seconds for the pane to print a
    /// new line; if it doesn't, the agent is probably still waiting and Shepherd Term sends a "still waiting"
    /// card. 0 turns the follow-up off.
    /// </summary>
    public int TeamsFollowUpSeconds { get; set; } = 8;
    /// <summary>Only forward notifications that come from a coding agent.</summary>
    public bool TeamsOnlyAgentNotifications { get; set; } = false;
    /// <summary>Max one Teams message per pane per this many seconds (0 = no limit).</summary>
    public int TeamsMinIntervalSeconds { get; set; } = 10;
    public bool TeamsIncludeWorkingDirectory { get; set; } = true;
    /// <summary>
    /// "Away from Shepherd Term" (main window toggle): treat Shepherd Term as inactive for Teams, so questions and
    /// notifications go out right away even while Shepherd Term is focused. Persisted across restarts.
    /// </summary>
    public bool TeamsAway { get; set; } = false;
    /// <summary>Turn Away off again when the user comes back (keyboard/mouse input in Shepherd Term).</summary>
    public bool TeamsAwayAutoOff { get; set; } = false;

    // ── Teams two-way (ask & answer cards) ──────────────────────
    // Questions are answered by tapping a button / typing on the Teams card; a Power Automate
    // flow saves the card submission as <questionId>.json into a OneDrive-synced folder.
    // Outstanding questions live in teams-ask-state.json, not here.

    /// <summary>Pane notifications become question cards that can be answered from Teams.</summary>
    public bool TeamsTwoWayReplies { get; set; } = true;
    /// <summary>OneDrive-synced answers folder ("" = %OneDriveCommercial%\cmux\answers, else %OneDrive%\cmux\answers).</summary>
    public string TeamsAnswersFolder { get; set; } = "";
    /// <summary>
    /// A question, update or "Message an agent" card can be answered for this many hours (1-720:
    /// up to the flow's 30-day wait limit).
    /// </summary>
    public int TeamsQuestionLifetimeHours { get; set; } = 24;
    /// <summary>
    /// Keep one "Message an agent" card in the Teams chat (pick a pane, type a message). Only used
    /// when Teams forwarding is configured. Missing in older settings.json files = on.
    /// </summary>
    public bool TeamsMessageCardEnabled { get; set; } = true;
    /// <summary>
    /// Your Teams sign-in (UPN): sent as "recipient" so the flow knows whom to message, and (when
    /// set here) the only responder whose answers are accepted. Empty = the Windows sign-in UPN,
    /// else the responder learned from the first valid answer.
    /// </summary>
    public string TeamsRecipient { get; set; } = "";

    // ── Highlighting (render-time recoloring of default-colored output) ──

    /// <summary>Master switch for highlight rules (on by default, also for older settings files).</summary>
    public bool HighlightRulesEnabled { get; set; } = true;
    /// <summary>Ids of built-in rules the user turned off (see <c>HighlightRules.BuiltIns</c>).</summary>
    public List<string> DisabledBuiltInRules { get; set; } = [];
    public List<CustomHighlightRule> CustomHighlightRules { get; set; } = [];

    // ── Updates (see Services/Updates/UpdateService) ────────────

    /// <summary>Check GitHub for a newer release 30 s after startup and every 24 h. Never installs by itself.</summary>
    public bool CheckForUpdatesAutomatically { get; set; } = true;
    /// <summary>A version the user chose to skip ("Skip this version"); automatic checks don't offer it again.</summary>
    public string SkippedUpdateVersion { get; set; } = "";
    /// <summary>GitHub "owner/name" whose releases are checked (forks can point at their own).</summary>
    public string UpdateRepository { get; set; } = "TalRemez/shepherd-term";

    // ── Collections ─────────────────────────────────────────────

    public List<ShellProfile> ShellProfiles { get; set; } = [];
    public Dictionary<string, string> KeyBindings { get; set; } = [];
    public List<string> RecentDirectories { get; set; } = [];
    public AgentSettings Agent { get; set; } = new();
}

/// <summary>Whether a resumed agent gets its skip-permissions flag (<c>--dangerously-skip-permissions</c> / <c>--dangerously-bypass-approvals-and-sandbox</c>).</summary>
public enum ResumeSkipPermissionsMode
{
    /// <summary>Only if the agent was originally started with it.</summary>
    SameAsStarted,
    Always,
    Never,
}

/// <summary>
/// A named shell profile used to launch terminal sessions.
/// </summary>
public class ShellProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "Default";
    public string Command { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public Dictionary<string, string> Environment { get; set; } = [];
    public string? ThemeOverride { get; set; }
    public bool IsDefault { get; set; }
}
