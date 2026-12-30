using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Views;

/// <summary>
/// The "Agent dashboard" card at the top of the Agent section. Built in code (no XAML edits) so it
/// stays out of the way of the other settings cards.
/// </summary>
public partial class SettingsWindow
{
    private CheckBox? _dashboardButtonCheck;
    private CheckBox? _timelinePersistCheck;
    private TextBox? _timelineRetentionBox;

    private void EnsureAgentDashboardCard()
    {
        if (_dashboardButtonCheck != null)
            return;

        _dashboardButtonCheck = new CheckBox { Content = "Show the agent dashboard button in the toolbar", Style = TryFindResource("SettingsCheck") as Style };
        _timelinePersistCheck = new CheckBox { Content = "Save agent timelines to logs\\agent-timeline (no prompt or answer text)", Style = TryFindResource("SettingsCheck") as Style };
        _timelineRetentionBox = new TextBox { Width = 80, HorizontalAlignment = HorizontalAlignment.Left, Style = TryFindResource("SettingsTextBox") as Style };

        var card = new StackPanel();
        card.Children.Add(new TextBlock
        {
            Text = "Agent dashboard",
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            Foreground = TryFindResource("ForegroundBrush") as Brush ?? Brushes.White,
            Margin = new Thickness(0, 0, 0, 4),
        });
        card.Children.Add(new TextBlock
        {
            Text = "Every agent pane in one list (Ctrl+Shift+G or \"Agent dashboard\" in the command palette): who needs you, who is working, for how long. Each pane keeps a timeline of status changes, questions and answers (where an answer came from, never its text).",
            Foreground = TryFindResource("ForegroundDimBrush") as Brush ?? Brushes.Gray,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        });
        card.Children.Add(Row("Button", _dashboardButtonCheck));
        card.Children.Add(Row("Timeline", _timelinePersistCheck));
        card.Children.Add(Row("Keep timelines (days)", _timelineRetentionBox));

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = card,
        };
        // Right below the section title.
        AgentSection.Children.Insert(Math.Min(1, AgentSection.Children.Count), border);

        Grid Row(string label, FrameworkElement control)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(new TextBlock { Text = label, Style = TryFindResource("SectionLabel") as Style });
            Grid.SetColumn(control, 1);
            grid.Children.Add(control);
            return grid;
        }
    }

    private void LoadAgentDashboardSettings(ShepherdSettings s)
    {
        EnsureAgentDashboardCard();
        _dashboardButtonCheck!.IsChecked = s.AgentDashboardButton;
        _timelinePersistCheck!.IsChecked = s.AgentTimelinePersist;
        _timelineRetentionBox!.Text = Math.Clamp(s.AgentTimelineRetentionDays, 0, 3650).ToString();
    }

    private void SaveAgentDashboardSettings(ShepherdSettings s)
    {
        if (_dashboardButtonCheck == null)
            return;
        s.AgentDashboardButton = _dashboardButtonCheck.IsChecked == true;
        s.AgentTimelinePersist = _timelinePersistCheck!.IsChecked == true;
        if (int.TryParse(_timelineRetentionBox!.Text, out var days))
            s.AgentTimelineRetentionDays = Math.Clamp(days, 0, 3650);
    }
}
