using Avalonia.Controls;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>The "Restore &amp; resume" card in Behavior (port of the WPF partial).</summary>
public sealed partial class SettingsWindow
{
    private static readonly string[] ResumeSkipLabels = ["Same as started", "Always", "Never"];

    private static readonly ResumeSkipPermissionsMode[] ResumeSkipModes =
        [ResumeSkipPermissionsMode.SameAsStarted, ResumeSkipPermissionsMode.Always, ResumeSkipPermissionsMode.Never];

    internal readonly CheckBox ResumePreTypeCheck = SettingsKit.Check("Pre-type resume commands after restart");
    internal readonly CheckBox ResumeShowBannerCheck = SettingsKit.Check("Show restore banner");
    internal readonly ComboBox ResumeSkipPermissionsCombo = new() { Width = 220, ItemsSource = ResumeSkipLabels };
    internal readonly TextBox ResumeClaudeCommandBox = SettingsKit.Text();
    internal readonly TextBox ResumeClaudeContinueBox = SettingsKit.Text();
    internal readonly TextBox ResumeCodexCommandBox = SettingsKit.Text();
    internal readonly TextBox ResumeCodexLastBox = SettingsKit.Text();

    private Border BuildResumeCard()
    {
        var warning = SettingsKit.Hint("⚠ With permission prompts skipped, the agent edits files and runs commands without asking. \"Same as started\" adds the flag " +
            "(Codex: --dangerously-bypass-approvals-and-sandbox) only if the agent was originally started with it. The flag is always visible in the typed command before you press Enter.", 11.5);
        warning.Foreground = SettingsKit.Warning;
        warning.Margin = new global::Avalonia.Thickness(SettingsKit.LabelWidth, 0, 0, 10);
        return SettingsKit.Card("Restore & resume",
            "The layout is saved continuously. After a reboot or a killed daemon, each pane gets a new shell in its folder; if an agent was running there, " +
            "Shepherd Term types its resume command at the prompt and waits for you to press Enter. It never presses Enter itself.",
            SettingsKit.Row("Pre-type", ResumePreTypeCheck),
            SettingsKit.Row("Banner", ResumeShowBannerCheck),
            SettingsKit.Row("Skip permissions", ResumeSkipPermissionsCombo, bottom: 4),
            warning,
            SettingsKit.Row("Claude (session)", ResumeClaudeCommandBox),
            SettingsKit.Row("Claude (no id)", ResumeClaudeContinueBox),
            SettingsKit.Row("Codex (session)", ResumeCodexCommandBox),
            SettingsKit.Row("Codex (no id)", ResumeCodexLastBox, bottom: 0));
    }

    private void LoadResumeSettings(ShepherdSettings s)
    {
        ResumePreTypeCheck.IsChecked = s.ResumePreTypeCommands;
        ResumeShowBannerCheck.IsChecked = s.ResumeShowBanner;
        var index = Array.IndexOf(ResumeSkipModes, s.ResumeSkipPermissions);
        ResumeSkipPermissionsCombo.SelectedIndex = index >= 0 ? index : 0;
        ResumeClaudeCommandBox.Text = s.ResumeClaudeCommand;
        ResumeClaudeContinueBox.Text = s.ResumeClaudeContinueCommand;
        ResumeCodexCommandBox.Text = s.ResumeCodexCommand;
        ResumeCodexLastBox.Text = s.ResumeCodexLastCommand;
    }

    private void SaveResumeSettings(ShepherdSettings s)
    {
        var defaults = new ShepherdSettings();
        s.ResumePreTypeCommands = ResumePreTypeCheck.IsChecked == true;
        s.ResumeShowBanner = ResumeShowBannerCheck.IsChecked == true;
        var index = ResumeSkipPermissionsCombo.SelectedIndex;
        s.ResumeSkipPermissions = index >= 0 && index < ResumeSkipModes.Length ? ResumeSkipModes[index] : ResumeSkipPermissionsMode.SameAsStarted;
        s.ResumeClaudeCommand = OrDefault(ResumeClaudeCommandBox.Text, defaults.ResumeClaudeCommand);
        s.ResumeClaudeContinueCommand = OrDefault(ResumeClaudeContinueBox.Text, defaults.ResumeClaudeContinueCommand);
        s.ResumeCodexCommand = OrDefault(ResumeCodexCommandBox.Text, defaults.ResumeCodexCommand);
        s.ResumeCodexLastCommand = OrDefault(ResumeCodexLastBox.Text, defaults.ResumeCodexLastCommand);
    }

    private static string OrDefault(string? text, string fallback) =>
        string.IsNullOrWhiteSpace(text) ? fallback : text.Trim();
}
