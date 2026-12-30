using System.Windows;
using Cmux.Core.Config;
using Cmux.Core.Services.Updates;

namespace Cmux.Views;

/// <summary>About page: "Show experimental features" switch and the running version.</summary>
public partial class SettingsWindow
{
    private void LoadExperimentalSettings(CmuxSettings s)
    {
        AboutVersionText.Text = "v" + SemVersion.CurrentText;
        ShowExperimentalCheck.IsChecked = s.ExperimentalVisible;
        ApplyExperimentalVisibility(s.ExperimentalVisible);
    }

    private void SaveExperimentalSettings(CmuxSettings s) =>
        s.ShowExperimentalFeatures = ShowExperimentalCheck.IsChecked == true;

    private void ShowExperimental_Changed(object sender, RoutedEventArgs e) =>
        ApplyExperimentalVisibility(ShowExperimentalCheck.IsChecked == true);

    /// <summary>Hides the Teams card and the Teams attention source unless experimental features are shown.</summary>
    private void ApplyExperimentalVisibility(bool visible)
    {
        var v = visible ? Visibility.Visible : Visibility.Collapsed;
        if (TeamsCard != null) TeamsCard.Visibility = v;
        if (AttentionTeamsRow != null) AttentionTeamsRow.Visibility = v;
    }
}
