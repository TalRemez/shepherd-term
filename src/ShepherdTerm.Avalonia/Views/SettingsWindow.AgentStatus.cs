using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Views;

// Settings → Notifications: agent status (colours with their symbols), agent attention sources and
// actions, and the Claude Code / Codex integration cards (SettingsWindow.Integration.cs).
public sealed partial class SettingsWindow
{
    internal readonly CheckBox AgentStatusEnabledCheck = SettingsKit.Check("Color agent panes, tabs and workspaces by status");
    internal readonly CheckBox AgentStatusGlyphsCheck = SettingsKit.Check("Show symbols too: spinner = working, ! = needs you");
    internal readonly CheckBox AgentStatusTabDotsCheck = SettingsKit.Check("Status dot on each tab");
    internal readonly CheckBox AgentStatusBarCountsCheck = SettingsKit.Check("Show counts in the status bar (2 need you · 1 working)");
    internal readonly TextBox AgentStatusWorkingWindowBox = SettingsKit.Text(width: 80);
    internal readonly ComboBox AgentStatusPresetCombo = new() { Width = 320 };
    // The swatches carry the same symbols as the badges: colour is never the only cue.
    internal readonly ColorField WorkingColor = new("Working", "⟳");
    internal readonly ColorField IdleColor = new("Idle", "•");
    internal readonly ColorField NeedsInputColor = new("Needs you", "!");

    internal readonly CheckBox AttentionNotificationsCheck = SettingsKit.Check("Notifications from panes (OSC 9/99/777, sterm notify/ask)");
    internal readonly CheckBox AttentionHooksCheck = SettingsKit.Check("Claude Code / Codex hooks (sterm hook)");
    internal readonly CheckBox AttentionHookNotificationCheck = SettingsKit.Check("Hook \"needs your input\" also creates a Shepherd Term notification (panel, badge)");
    internal readonly CheckBox AgentStatusBellCheck = SettingsKit.Check("Terminal bell (BEL) from a pane I'm not looking at");
    internal readonly CheckBox AttentionBellFocusedCheck = SettingsKit.Check("…even from the focused pane");
    internal readonly TextBox AttentionBellDebounceBox = SettingsKit.Text(width: 80);
    internal readonly CheckBox AgentStatusPulseCheck = SettingsKit.Check("Pulse panes and badges that need me");
    internal readonly CheckBox AgentStatusFlashWorkspacesCheck = SettingsKit.Check("Flash workspaces in the sidebar that need me");
    internal readonly CheckBox AgentStatusFlashTaskbarCheck = SettingsKit.Check("Flash the taskbar / dock icon until I switch to Shepherd Term");
    internal readonly CheckBox AgentStatusPopWindowCheck = SettingsKit.Check("Restore Shepherd Term and show it on top (doesn't take keyboard focus)");
    internal readonly CheckBox AttentionSoundCheck = SettingsKit.Check("Play a sound (at most once every 5 s)");

    private bool _suppressAgentStatusEvents;

    private sealed record StatusPreset(string Name, string Label)
    {
        public override string ToString() => Label;
    }

    private void BuildNotificationsSection()
    {
        var s = Section("Notifications");

        AgentStatusPresetCombo.ItemsSource = AgentStatusColors.Presets.Select(p => new StatusPreset(p.Name, p.Label)).ToList();
        AgentStatusPresetCombo.SelectionChanged += (_, _) =>
        {
            if (!_suppressAgentStatusEvents && AgentStatusColors.ForPreset(SelectedStatusPreset) is { } colors)
                SetAgentStatusColors(colors);
        };
        foreach (var field in StatusColorFields)
        {
            var f = field;
            f.Edited += () =>
            {
                // Editing a colour by hand leaves the preset.
                if (!_suppressAgentStatusEvents && !f.Suppress)
                    SelectStatusPreset(AgentStatusColors.CustomPreset);
            };
            f.Picked += async () =>
            {
                var picked = await PickColorAsync(f.Hex);
                if (!string.Equals(picked, f.Hex, StringComparison.OrdinalIgnoreCase) && SettingsKit.NormalizeHexColor(picked) is { } hex)
                    f.Box.Text = hex; // TextChanged switches to Custom
            };
        }

        s.Children.Add(SettingsKit.Card("Agent status",
            "Panes, tabs and workspaces show what their agent is doing: working (⟳ spinner), idle (•), or needs you (\"!\" and a pulse). " +
            "Colors are never the only cue. For exact states, add the sterm hook to your agent's hooks (Claude Code integration below).",
            SettingsKit.Row("Status colors", AgentStatusEnabledCheck),
            SettingsKit.Row("Symbols", AgentStatusGlyphsCheck),
            SettingsKit.Row("Tabs", AgentStatusTabDotsCheck),
            SettingsKit.Row("Status bar", AgentStatusBarCountsCheck),
            SettingsKit.Row("Working window (s)", AgentStatusWorkingWindowBox),
            SettingsKit.Row("Status colors", AgentStatusPresetCombo),
            SettingsKit.Row("⟳  Working", WorkingColor.Panel, bottom: 6),
            SettingsKit.Row("•  Idle", IdleColor.Panel, bottom: 6),
            SettingsKit.Row("!  Needs you", NeedsInputColor.Panel, bottom: 0)));

        AttentionHooksCheck.IsCheckedChanged += (_, _) => UpdateAttentionSubOptions();
        AgentStatusBellCheck.IsCheckedChanged += (_, _) => UpdateAttentionSubOptions();
        s.Children.Add(SettingsKit.Card("Agent attention",
            "What marks a pane as \"needs you\" (\"!\", pulse) and what Shepherd Term does about it. Typing into the pane clears it.",
            SettingsKit.Title("Sources", 12),
            SettingsKit.Row("Notifications", AttentionNotificationsCheck),
            SettingsKit.Row("Agent hooks", AttentionHooksCheck),
            SettingsKit.Row("", AttentionHookNotificationCheck),
            SettingsKit.Row("Bell", AgentStatusBellCheck),
            SettingsKit.Row("", AttentionBellFocusedCheck),
            SettingsKit.Row("Bell debounce (s)", AttentionBellDebounceBox),
            SettingsKit.Title("Actions", 12),
            SettingsKit.Row("Pulse", AgentStatusPulseCheck),
            SettingsKit.Row("Workspaces", AgentStatusFlashWorkspacesCheck),
            SettingsKit.Row("Taskbar", AgentStatusFlashTaskbarCheck),
            SettingsKit.Row("Pop up", AgentStatusPopWindowCheck),
            SettingsKit.Row("Sound", AttentionSoundCheck, bottom: 0)));

        s.Children.Add(BuildClaudeIntegrationCard());
        s.Children.Add(BuildCodexIntegrationCard());
    }

    private ColorField[] StatusColorFields => [WorkingColor, IdleColor, NeedsInputColor];

    private string? SelectedStatusPreset => (AgentStatusPresetCombo.SelectedItem as StatusPreset)?.Name;

    private void SelectStatusPreset(string name)
    {
        var suppress = _suppressAgentStatusEvents;
        _suppressAgentStatusEvents = true;
        AgentStatusPresetCombo.SelectedItem = (AgentStatusPresetCombo.ItemsSource as IEnumerable<StatusPreset>)?.FirstOrDefault(p => p.Name == name);
        _suppressAgentStatusEvents = suppress;
    }

    private void LoadAgentStatusSettings(ShepherdSettings s)
    {
        AgentStatusEnabledCheck.IsChecked = s.AgentStatusEnabled;
        AgentStatusGlyphsCheck.IsChecked = s.AgentStatusGlyphs;
        AgentStatusPulseCheck.IsChecked = s.AgentStatusPulse;
        AgentStatusFlashWorkspacesCheck.IsChecked = s.AgentStatusFlashWorkspaces;
        AgentStatusFlashTaskbarCheck.IsChecked = s.AgentStatusFlashTaskbar;
        AgentStatusPopWindowCheck.IsChecked = s.AgentStatusPopWindow;
        AgentStatusBellCheck.IsChecked = s.AgentStatusBellMeansAttention;
        AgentStatusTabDotsCheck.IsChecked = s.AgentStatusTabDots;
        AgentStatusBarCountsCheck.IsChecked = s.AgentStatusBarCounts;
        AttentionNotificationsCheck.IsChecked = s.AttentionFromNotifications;
        AttentionHooksCheck.IsChecked = s.AttentionFromHooks;
        AttentionHookNotificationCheck.IsChecked = s.AttentionHookCreatesNotification;
        AttentionBellFocusedCheck.IsChecked = s.AttentionBellFromFocusedPane;
        AttentionBellDebounceBox.Text = PaneActivityOptions.FromSettings(s).BellDebounce.TotalSeconds.ToString(CultureInfo.InvariantCulture);
        AttentionSoundCheck.IsChecked = s.AttentionPlaySound;
        UpdateAttentionSubOptions();
        AgentStatusWorkingWindowBox.Text = Math.Clamp(s.AgentStatusWorkingWindowSeconds, 1, 60).ToString();

        _suppressAgentStatusEvents = true;
        SelectStatusPreset(AgentStatusColors.Presets.Any(p => p.Name == s.AgentStatusPreset) ? s.AgentStatusPreset : AgentStatusColors.CustomPreset);
        SetAgentStatusColors(AgentStatusColors.Resolve(s));
        _suppressAgentStatusEvents = false;
    }

    private void SaveAgentStatusSettings(ShepherdSettings s)
    {
        s.AgentStatusEnabled = AgentStatusEnabledCheck.IsChecked == true;
        s.AgentStatusGlyphs = AgentStatusGlyphsCheck.IsChecked == true;
        s.AgentStatusPulse = AgentStatusPulseCheck.IsChecked == true;
        s.AgentStatusFlashWorkspaces = AgentStatusFlashWorkspacesCheck.IsChecked == true;
        s.AgentStatusFlashTaskbar = AgentStatusFlashTaskbarCheck.IsChecked == true;
        s.AgentStatusPopWindow = AgentStatusPopWindowCheck.IsChecked == true;
        s.AgentStatusBellMeansAttention = AgentStatusBellCheck.IsChecked == true;
        s.AgentStatusTabDots = AgentStatusTabDotsCheck.IsChecked == true;
        s.AgentStatusBarCounts = AgentStatusBarCountsCheck.IsChecked == true;
        s.AttentionFromNotifications = AttentionNotificationsCheck.IsChecked == true;
        s.AttentionFromHooks = AttentionHooksCheck.IsChecked == true;
        s.AttentionHookCreatesNotification = AttentionHookNotificationCheck.IsChecked == true;
        s.AttentionBellFromFocusedPane = AttentionBellFocusedCheck.IsChecked == true;
        if (double.TryParse(AttentionBellDebounceBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var debounce) && double.IsFinite(debounce))
            s.AttentionBellDebounceSeconds = Math.Clamp(debounce, 0, 60);
        s.AttentionPlaySound = AttentionSoundCheck.IsChecked == true;
        if (int.TryParse(AgentStatusWorkingWindowBox.Text, out var window))
            s.AgentStatusWorkingWindowSeconds = Math.Clamp(window, 1, 60);
        s.AgentStatusPreset = SelectedStatusPreset ?? AgentStatusColors.DefaultPreset;
        s.AgentStatusWorkingColor = SettingsKit.NormalizeHexColor(WorkingColor.Hex) ?? AgentStatusColors.Default.Working;
        s.AgentStatusIdleColor = SettingsKit.NormalizeHexColor(IdleColor.Hex) ?? AgentStatusColors.Default.Idle;
        s.AgentStatusNeedsInputColor = SettingsKit.NormalizeHexColor(NeedsInputColor.Hex) ?? AgentStatusColors.Default.NeedsInput;
    }

    /// <summary>Sub-options only matter when their parent source is on.</summary>
    private void UpdateAttentionSubOptions()
    {
        AttentionHookNotificationCheck.IsEnabled = AttentionHooksCheck.IsChecked == true;
        AttentionBellFocusedCheck.IsEnabled = AgentStatusBellCheck.IsChecked == true;
    }

    private void SetAgentStatusColors(AgentStatusColorSet colors)
    {
        var suppress = _suppressAgentStatusEvents;
        _suppressAgentStatusEvents = true;
        WorkingColor.SetHex(colors.Working);
        IdleColor.SetHex(colors.Idle);
        NeedsInputColor.SetHex(colors.NeedsInput);
        _suppressAgentStatusEvents = suppress;
    }
}
