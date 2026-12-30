using System.Windows;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Updates;

namespace ShepherdTerm.Views;

/// <summary>About page: "Show experimental features" switch and the running version.</summary>
public partial class SettingsWindow
{
    private void LoadExperimentalSettings(ShepherdSettings s)
    {
        AboutVersionText.Text = "v" + SemVersion.CurrentText;
        ShowExperimentalCheck.IsChecked = s.ExperimentalVisible;
        ApplyExperimentalVisibility(s.ExperimentalVisible);
    }

    private void SaveExperimentalSettings(ShepherdSettings s) =>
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
