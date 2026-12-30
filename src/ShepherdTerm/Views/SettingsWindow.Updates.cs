using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Updates;
using ShepherdTerm.Services;

namespace ShepherdTerm.Views;

/// <summary>The "Updates" card in Behavior, built in code into <c>UpdatesSettingsHost</c>.</summary>
public partial class SettingsWindow
{
    private CheckBox? _updateAutoCheck;
    private TextBox? _updateRepoBox;
    private TextBox? _updateSkippedBox;
    private TextBlock? _updateRepoError;

    private void LoadUpdateSettings(ShepherdSettings s)
    {
        if (_updateAutoCheck == null)
            BuildUpdatesCard();
        _updateAutoCheck!.IsChecked = s.CheckForUpdatesAutomatically;
        _updateRepoBox!.Text = UpdateService.EffectiveRepository(s);
        _updateSkippedBox!.Text = s.SkippedUpdateVersion ?? "";
        _updateRepoError!.Visibility = Visibility.Collapsed;
    }

    private void SaveUpdateSettings(ShepherdSettings s)
    {
        if (_updateAutoCheck == null)
            return;
        s.CheckForUpdatesAutomatically = _updateAutoCheck.IsChecked == true;
        var repo = (_updateRepoBox!.Text ?? "").Trim();
        // An invalid repository keeps the previous value rather than breaking the check.
        if (repo.Length == 0)
            s.UpdateRepository = UpdateService.DefaultRepository;
        else if (UpdateService.IsValidRepository(repo))
            s.UpdateRepository = repo;
        var skipped = (_updateSkippedBox!.Text ?? "").Trim();
        s.SkippedUpdateVersion = SemVersion.TryParse(skipped, out var v) ? v.ToString() : "";
    }

    private void BuildUpdatesCard()
    {
        var dim = (Brush)FindResource("ForegroundDimBrush");
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = "Updates",
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            Foreground = (Brush)FindResource("ForegroundBrush"),
            Margin = new Thickness(0, 0, 0, 4),
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"Running Shepherd Term {UpdateHub.DisplayVersion}. Shepherd Term asks GitHub for a newer release and shows a notice; it only installs when you click Update.",
            Foreground = dim,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        });

        _updateAutoCheck = new CheckBox { Style = (Style)FindResource("SettingsCheck"), Content = "Check for updates automatically" };
        panel.Children.Add(UpdatesRow("Automatic check", _updateAutoCheck));

        _updateRepoBox = new TextBox { Style = (Style)FindResource("SettingsTextBox"), ToolTip = "GitHub owner/name whose releases are checked (for forks)." };
        _updateRepoBox.TextChanged += (_, _) =>
        {
            var text = _updateRepoBox.Text.Trim();
            _updateRepoError!.Visibility = text.Length == 0 || UpdateService.IsValidRepository(text) ? Visibility.Collapsed : Visibility.Visible;
        };
        panel.Children.Add(UpdatesRow("Repository", _updateRepoBox));
        _updateRepoError = new TextBlock
        {
            Text = "Expected owner/name, e.g. TalRemez/shepherd-term. The previous value is kept.",
            Foreground = Brushes.Orange,
            FontSize = 11,
            Margin = new Thickness(160, -6, 0, 8),
            Visibility = Visibility.Collapsed,
        };
        panel.Children.Add(_updateRepoError);

        _updateSkippedBox = new TextBox { Style = (Style)FindResource("SettingsTextBox"), Width = 120, HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "Automatic checks don't offer this version. Clear it to be asked again." };
        var clear = new Button { Content = "Clear", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2) };
        clear.Click += (_, _) => _updateSkippedBox.Text = "";
        var check = new Button { Content = "Check now", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2) };
        check.Click += async (_, _) => await UpdateHub.CheckNowAsync();
        var skippedRow = new StackPanel { Orientation = Orientation.Horizontal };
        skippedRow.Children.Add(_updateSkippedBox);
        skippedRow.Children.Add(clear);
        skippedRow.Children.Add(check);
        panel.Children.Add(UpdatesRow("Skipped version", skippedRow, bottom: 0));

        UpdatesSettingsHost.Content = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = panel,
        };
    }

    private Grid UpdatesRow(string label, UIElement content, double bottom = 10)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, bottom) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("SectionLabel") });
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
        return grid;
    }
}
