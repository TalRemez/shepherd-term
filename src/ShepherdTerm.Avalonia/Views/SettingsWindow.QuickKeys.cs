using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// Settings → Agent: the agent dashboard card and the "Agent quick keys" card (the settings only; the
/// key bar itself is another port). Keys go through the whitelist parser
/// (<see cref="AgentQuickKeyParser"/>) before anything is saved.
/// </summary>
public sealed partial class SettingsWindow
{
    internal readonly CheckBox DashboardButtonCheck = SettingsKit.Check("Show the agent dashboard button in the toolbar");
    internal readonly CheckBox TimelinePersistCheck = SettingsKit.Check("Save agent timelines to logs/agent-timeline (no prompt or answer text)");
    internal readonly TextBox TimelineRetentionBox = SettingsKit.Text(width: 80);

    internal readonly CheckBox QuickKeysEnabledCheck = SettingsKit.Check("Show a key bar at the bottom of agent panes");
    internal readonly TextBox ClaudeQuickKeysBox = KeysBox();
    internal readonly TextBox CodexQuickKeysBox = KeysBox();

    private sealed record QuickKeyDraft(bool Enabled, List<AgentQuickKey> Claude, List<AgentQuickKey> Codex);

    private static TextBox KeysBox()
    {
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            MinHeight = 80,
            MaxHeight = 160,
            FontSize = 12,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(box, global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        return box;
    }

    private void BuildAgentSection()
    {
        var s = Section("Agent");
        s.Children.Add(SettingsKit.Card("Agent dashboard",
            $"Every agent pane in one list ({Terminal.Shortcuts.Label("G", shift: true)} or \"Agent dashboard\" in the command palette): who needs you, who is working, " +
            "for how long. Each pane keeps a timeline of status changes, questions and answers (where an answer came from, never its text).",
            SettingsKit.Row("Button", DashboardButtonCheck),
            SettingsKit.Row("Timeline", TimelinePersistCheck),
            SettingsKit.Row("Keep timelines (days)", TimelineRetentionBox, bottom: 0)));

        var resetClaude = SettingsKit.Button("Reset Claude keys");
        resetClaude.Click += (_, _) => ClaudeQuickKeysBox.Text = AgentQuickKeyParser.FormatList(ShepherdSettings.DefaultClaudeQuickKeys());
        var notation = SettingsKit.Hint(
            "One button per line: Label | Keys | Description (optional). Keys, separated by spaces, are pressed one after another: " +
            "Ctrl+A…Ctrl+Z, Alt+<letter/digit>, Esc, Enter, Alt+Enter, Tab, Shift+Tab, Backspace, Space, Up, Down, Left, Right, Home, End, " +
            "PageUp, PageDown, Insert, Delete, F1–F12, a single character, or text:/compact (text:\"two words\"). " +
            "Example: Compact | text:/compact Enter. Raw escape sequences are not allowed.", 11.5);
        notation.Margin = new Thickness(SettingsKit.LabelWidth, 0, 0, 0);
        s.Children.Add(SettingsKit.Card("Agent quick keys",
            "While Claude Code (or Codex) runs in a pane, a slim bar of buttons at the bottom of the pane sends keys that are awkward to type: " +
            "Ctrl+B (move the running command to the background), Ctrl+X Ctrl+S (send now), Esc (interrupt), Shift+Tab (permission modes). " +
            "A click counts as typing. Hide it for one pane from the pane's menu or the command palette.",
            SettingsKit.Row("Quick keys", QuickKeysEnabledCheck),
            SettingsKit.Row("Claude Code", ClaudeQuickKeysBox),
            SettingsKit.Row("", resetClaude),
            SettingsKit.Row("Codex", CodexQuickKeysBox),
            notation));
    }

    private void LoadAgentDashboardSettings(ShepherdSettings s)
    {
        DashboardButtonCheck.IsChecked = s.AgentDashboardButton;
        TimelinePersistCheck.IsChecked = s.AgentTimelinePersist;
        TimelineRetentionBox.Text = Math.Clamp(s.AgentTimelineRetentionDays, 0, 3650).ToString();
    }

    private void SaveAgentDashboardSettings(ShepherdSettings s)
    {
        s.AgentDashboardButton = DashboardButtonCheck.IsChecked == true;
        s.AgentTimelinePersist = TimelinePersistCheck.IsChecked == true;
        if (int.TryParse(TimelineRetentionBox.Text, out var days))
            s.AgentTimelineRetentionDays = Math.Clamp(days, 0, 3650);
    }

    private void LoadQuickKeySettings(ShepherdSettings s)
    {
        QuickKeysEnabledCheck.IsChecked = s.AgentQuickKeysEnabled;
        ClaudeQuickKeysBox.Text = AgentQuickKeyParser.FormatList(s.ClaudeQuickKeys);
        CodexQuickKeysBox.Text = AgentQuickKeyParser.FormatList(s.CodexQuickKeys);
    }

    /// <summary>Validates the key lists (nothing is saved when one is invalid).</summary>
    private bool TryReadQuickKeySettings(out QuickKeyDraft? draft, out string? error)
    {
        draft = null;
        if (!AgentQuickKeyParser.TryParseList(ClaudeQuickKeysBox.Text, out var claude, out var parseError))
        {
            error = $"Agent quick keys (Claude Code), {parseError}.";
            return false;
        }
        if (!AgentQuickKeyParser.TryParseList(CodexQuickKeysBox.Text, out var codex, out parseError))
        {
            error = $"Agent quick keys (Codex), {parseError}.";
            return false;
        }
        draft = new QuickKeyDraft(QuickKeysEnabledCheck.IsChecked == true, claude, codex);
        error = null;
        return true;
    }

    private static void ApplyQuickKeySettings(ShepherdSettings s, QuickKeyDraft? draft)
    {
        if (draft == null)
            return;
        s.AgentQuickKeysEnabled = draft.Enabled;
        s.ClaudeQuickKeys = draft.Claude;
        s.CodexQuickKeys = draft.Codex;
    }
}
