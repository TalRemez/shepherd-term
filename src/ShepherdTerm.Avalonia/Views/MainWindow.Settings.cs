using Avalonia.Input;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Avalonia.Views;

// Settings: the sidebar button, Ctrl/Cmd+, and re-applying settings to every terminal after a save.
public partial class MainWindow
{
    private bool _settingsOpen;

    /// <summary>Wire-up (coordinator: call from InitializeFeatures).</summary>
    private void InitSettings()
    {
        SettingsButton.Click += (_, _) => _ = OpenSettingsAsync();
        global::Avalonia.Controls.ToolTip.SetTip(SettingsButton, $"Settings ({Terminal.Shortcuts.Label(",")})");
        // Pane header colors: every SplitPaneHost pane (also cached tabs) re-applies on Changed.
        ApplyPaneHeaderSettings();
        SettingsService.SettingsChanged += () => global::Avalonia.Threading.Dispatcher.UIThread.Post(ApplyPaneHeaderSettings);
    }

    private static void ApplyPaneHeaderSettings() =>
        Controls.PaneHeaderSettings.Set(PaneHeaderColors.FromSettings(SettingsService.Current));

    /// <summary>Ctrl/Cmd+, (coordinator: call from FeatureShortcut).</summary>
    private bool SettingsShortcut(Key key, bool primary, bool shift, bool alt)
    {
        if (primary && !shift && !alt && key == Key.OemComma)
        {
            _ = OpenSettingsAsync();
            return true;
        }
        return false;
    }

    /// <summary>Opens Settings (once at a time); after Save every terminal re-reads theme, font, cursor and highlighting.</summary>
    public async Task OpenSettingsAsync(string section = "Appearance")
    {
        if (_settingsOpen)
            return;
        _settingsOpen = true;
        try
        {
            var window = new SettingsWindow(section);
            var saved = await window.ShowDialog<bool>(this);
            // Reset to Defaults writes at once (as in WPF), so it applies even when the window is then cancelled.
            if (saved || window.SettingsWritten)
            {
                ApplySettingsToTerminals();
                ViewModel.RefreshActivity();
            }
        }
        finally
        {
            _settingsOpen = false;
            FocusCurrentTerminal();
        }
    }

    /// <summary>Re-applies the saved settings to every open terminal (all workspaces and tabs).</summary>
    public void ApplySettingsToTerminals()
    {
        foreach (var terminal in SplitHost.AllTerminals)
            terminal.ApplySettings();
    }
}
