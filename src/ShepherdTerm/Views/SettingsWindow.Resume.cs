using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Views;

/// <summary>The "Restore &amp; resume" card in Behavior.</summary>
public partial class SettingsWindow
{
    private static readonly string[] ResumeSkipLabels = ["Same as started", "Always", "Never"];

    private static readonly ResumeSkipPermissionsMode[] ResumeSkipModes =
        [ResumeSkipPermissionsMode.SameAsStarted, ResumeSkipPermissionsMode.Always, ResumeSkipPermissionsMode.Never];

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
