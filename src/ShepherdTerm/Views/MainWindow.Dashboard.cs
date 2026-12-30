using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Services;
using ShepherdTerm.ViewModels;

namespace ShepherdTerm.Views;

/// <summary>
/// The agent dashboard panel (right side, Ctrl+Shift+G, toolbar button, command palette "Agent
/// dashboard"). Built in code and added next to the Agent Chat column so MainWindow.xaml stays
/// untouched. Refreshes on the 400 ms status cadence, only while visible and only when something
/// changed (or every 15 s for the "waiting for N min" texts).
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan DashboardTick = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan DashboardClockRefresh = TimeSpan.FromSeconds(15);
    private const double DashboardWidth = 380;

    private AgentDashboardViewModel? _dashboard;
    private AgentDashboardPanel? _dashboardPanel;
    private ColumnDefinition? _dashboardColumn;
    private Button? _dashboardButton;
    private DispatcherTimer? _dashboardTimer;
    private volatile bool _dashboardDirty = true;
    private DateTime _dashboardRefreshedAt;

    private bool IsAgentDashboardVisible => _dashboardPanel?.Visibility == Visibility.Visible;

    private void InitAgentDashboard()
    {
        try
        {
            if (AgentChatPanel.Parent is not Grid content)
                return;
            _dashboard = new AgentDashboardViewModel(AgentDashboardHub.Source, AgentDashboardHub.Navigator, AgentDashboardHub.ResumeCommand);
            _dashboardPanel = new AgentDashboardPanel(_dashboard) { Visibility = Visibility.Collapsed };
            _dashboardPanel.CloseRequested += () => SetAgentDashboardVisible(false);
            _dashboardColumn = new ColumnDefinition { Width = new GridLength(0) };
            content.ColumnDefinitions.Add(_dashboardColumn);
            Grid.SetColumn(_dashboardPanel, content.ColumnDefinitions.Count - 1);
            Grid.SetRow(_dashboardPanel, 0);
            Grid.SetRowSpan(_dashboardPanel, Math.Max(1, content.RowDefinitions.Count));
            content.Children.Add(_dashboardPanel);

            if (ToolbarAgentChatButton.Parent is Panel toolbar)
            {
                _dashboardButton = new Button
                {
                    Style = TryFindResource("IconButton") as Style,
                    ToolTip = "Agent dashboard (Ctrl+Shift+G)",
                    Content = new TextBlock { Text = "\uE9D2", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12 },
                };
                AutomationProperties.SetName(_dashboardButton, "Agent dashboard");
                _dashboardButton.Click += (_, _) => ToggleAgentDashboard();
                toolbar.Children.Insert(toolbar.Children.IndexOf(ToolbarAgentChatButton) + 1, _dashboardButton);
            }
            ApplyAgentDashboardSettings();
            SettingsService.SettingsChanged += () => Dispatcher.BeginInvoke(ApplyAgentDashboardSettings);
            AgentDashboardHub.Changed += () => _dashboardDirty = true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AgentDashboard] init failed: {ex}");
        }
    }

    private void ApplyAgentDashboardSettings()
    {
        if (_dashboardButton != null)
            _dashboardButton.Visibility = SettingsService.Current.AgentDashboardButton ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleAgentDashboard() => SetAgentDashboardVisible(!IsAgentDashboardVisible);

    private void SetAgentDashboardVisible(bool visible)
    {
        if (_dashboardPanel == null || _dashboardColumn == null || _dashboard == null)
            return;
        _dashboardPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _dashboardColumn.Width = new GridLength(visible ? DashboardWidth : 0);
        if (_dashboardButton != null)
            _dashboardButton.Foreground = TryFindResource(visible ? "AccentBrush" : "ForegroundDimBrush") as Brush ?? _dashboardButton.Foreground;

        if (visible)
        {
            RefreshAgentDashboard();
            _dashboardTimer ??= CreateDashboardTimer();
            _dashboardTimer.Start();
        }
        else
        {
            _dashboardTimer?.Stop();
            FocusTerminal();
        }
    }

    private DispatcherTimer CreateDashboardTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = DashboardTick };
        timer.Tick += (_, _) =>
        {
            if (_dashboardDirty || DateTime.UtcNow - _dashboardRefreshedAt >= DashboardClockRefresh)
                RefreshAgentDashboard();
        };
        return timer;
    }

    private void RefreshAgentDashboard()
    {
        _dashboardDirty = false;
        _dashboardRefreshedAt = DateTime.UtcNow;
        try { _dashboard?.Refresh(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[AgentDashboard] refresh failed: {ex}"); }
    }

    private IEnumerable<PaletteItem> AgentDashboardPaletteItems() =>
    [
        new() { Id = "agent-dashboard", Label = "Agent dashboard", Icon = "\uE9D2", Shortcut = "Ctrl+Shift+G", Category = "View", Execute = ToggleAgentDashboard },
        new()
        {
            Id = "agent-timeline", Label = "Agent timeline (focused pane)", Icon = "\uE81C", Category = "View",
            Execute = () =>
            {
                if (ViewModel.SelectedWorkspace?.SelectedSurface?.FocusedPaneId is { } pane)
                    AgentDashboardHub.OpenTimeline(pane, this);
            },
        },
    ];
}
