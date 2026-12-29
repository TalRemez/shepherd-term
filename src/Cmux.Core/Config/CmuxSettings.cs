namespace Cmux.Core.Config;

/// <summary>
/// Application-wide settings with sensible defaults.
/// Serialized to/from settings.json via <see cref="SettingsService"/>.
/// </summary>
public class CmuxSettings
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
    public bool BellSound { get; set; } = false;
    public bool VisualBell { get; set; } = true;
    public bool BracketedPaste { get; set; } = true;
    public string WordSeparators { get; set; } = " \t\n{}[]()\"'`,:;<>";

    // ── Behavior ────────────────────────────────────────────────

    public bool RestoreSessionOnStartup { get; set; } = true;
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

    // ── Microsoft Teams notifications ───────────────────────────
    // The webhook URL itself is a bearer-capability secret and is stored in
    // the DPAPI secret store (see TeamsNotificationService.WebhookSecretName),
    // never in settings.json.

    public bool TeamsNotificationsEnabled { get; set; } = false;
    /// <summary>Only forward when no cmux window is focused/active.</summary>
    public bool TeamsOnlyWhenInactive { get; set; } = true;
    /// <summary>Only forward notifications that come from a coding agent.</summary>
    public bool TeamsOnlyAgentNotifications { get; set; } = false;
    /// <summary>Max one Teams message per pane per this many seconds (0 = no limit).</summary>
    public int TeamsMinIntervalSeconds { get; set; } = 10;
    public bool TeamsIncludeWorkingDirectory { get; set; } = true;

    // ── Teams replies (inbound) ─────────────────────────────────
    // Off by default; also needs pairing (stored in teams-inbound-state.json, not here).

    public bool TeamsInboundEnabled { get; set; } = false;
    /// <summary>OneDrive-synced inbox folder ("" = %OneDriveCommercial%\cmux\inbox, else %OneDrive%\cmux\inbox).</summary>
    public string TeamsInboundFolder { get; set; } = "";
    /// <summary>Allow "#CODE !screen" to post the pane's last lines to Teams.</summary>
    public bool TeamsInboundAllowScreen { get; set; } = false;
    public int TeamsInboundCodeLifetimeHours { get; set; } = 24;
    /// <summary>Ignore messages older than this (protects against replaying a backlog after a sync outage).</summary>
    public int TeamsInboundMaxMessageAgeMinutes { get; set; } = 15;
    /// <summary>Map smart quotes/dashes from mobile keyboards to ASCII.</summary>
    public bool TeamsInboundNormalizePunctuation { get; set; } = true;
    /// <summary>Codes expire a fixed time after the pane's last notification (replies don't extend them).</summary>
    public bool TeamsInboundRequireRecentNotification { get; set; } = true;

    // ── Collections ─────────────────────────────────────────────

    public List<ShellProfile> ShellProfiles { get; set; } = [];
    public Dictionary<string, string> KeyBindings { get; set; } = [];
    public List<string> RecentDirectories { get; set; } = [];
    public AgentSettings Agent { get; set; } = new();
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
