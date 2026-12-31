using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// The agent dashboard panel (right side, primary+Shift+G, toolbar button, palette "Agent
/// dashboard"), built in code into <c>RightPanelHost</c>. Refreshes on the 400 ms status cadence,
/// only while visible and only when something changed (or every 15 s for the "waiting for N min"
/// texts).
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan DashboardTick = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan DashboardClockRefresh = TimeSpan.FromSeconds(15);
    private const double DashboardWidth = 380;

    private AgentDashboardViewModel? _dashboard;
    private AgentDashboardPanel? _dashboardPanel;
    private Button? _dashboardButton;
    private DispatcherTimer? _dashboardTimer;
    private volatile bool _dashboardDirty = true;
    private DateTime _dashboardRefreshedAt;

    internal bool IsAgentDashboardVisible => _dashboardPanel?.IsVisible == true;

    /// <summary>The dashboard panel (tests).</summary>
    internal AgentDashboardPanel? AgentDashboardPanel => _dashboardPanel;

    /// <summary>Creates the panel and the toolbar button (from the constructor).</summary>
    private void InitDashboard()
    {
        try
        {
            _dashboard = new AgentDashboardViewModel(AgentDashboardHub.Source, AgentDashboardHub.Navigator, AgentDashboardHub.ResumeCommand);
            _dashboardPanel = new AgentDashboardPanel(_dashboard) { IsVisible = false, Width = DashboardWidth };
            _dashboardPanel.CloseRequested += () => SetAgentDashboardVisible(false);
            RightPanelHost.Children.Add(_dashboardPanel);

            _dashboardButton = new Button { Content = "◉", Name = "AgentDashboardButton" };
            _dashboardButton.Classes.Add("icon");
            ToolTip.SetTip(_dashboardButton, $"Agent dashboard ({Shortcuts.Label("G", shift: true)})");
            AutomationProperties.SetName(_dashboardButton, "Agent dashboard");
            _dashboardButton.Click += (_, _) => ToggleAgentDashboard();
            Toolbar.Children.Add(_dashboardButton);

            ApplyAgentDashboardSettings();
            SettingsService.SettingsChanged += () => Dispatcher.UIThread.Post(ApplyAgentDashboardSettings);
            AgentDashboardHub.Changed += () => _dashboardDirty = true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AgentDashboard] init failed: {ex}");
        }
    }

    /// <summary>primary+Shift+G toggles the dashboard.</summary>
    private bool DashboardShortcut(Key key, bool primary, bool shift, bool alt)
    {
        if (!primary || !shift || alt || key != Key.G)
            return false;
        ToggleAgentDashboard();
        return true;
    }

    private void ApplyAgentDashboardSettings()
    {
        if (_dashboardButton != null)
            _dashboardButton.IsVisible = SettingsService.Current.AgentDashboardButton;
    }

    internal void ToggleAgentDashboard() => SetAgentDashboardVisible(!IsAgentDashboardVisible);

    internal void SetAgentDashboardVisible(bool visible)
    {
        if (_dashboardPanel == null || _dashboard == null)
            return;
        _dashboardPanel.IsVisible = visible;
        if (_dashboardButton != null)
            _dashboardButton.Foreground = SplitPaneHost.Brush(visible ? "AccentBrush" : "ForegroundDimBrush", Colors.Gray);

        if (visible)
        {
            RefreshAgentDashboard();
            _dashboardTimer ??= CreateDashboardTimer();
            _dashboardTimer.Start();
        }
        else
        {
            _dashboardTimer?.Stop();
            FocusCurrentTerminal();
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

    private void FocusCurrentTerminal()
    {
        if (ViewModel.SelectedWorkspace?.SelectedSurface?.FocusedPaneId is { } pane)
            SplitHost.TerminalFor(pane)?.Focus();
    }

    /// <summary>Command palette entries: "Agent dashboard" and "Agent timeline (focused pane)".</summary>
    internal IEnumerable<PaletteEntry> DashboardPaletteItems() =>
    [
        new("Agent dashboard", "View", Shortcuts.Label("G", shift: true), ToggleAgentDashboard),
        new("Agent timeline (focused pane)", "View", null, () =>
        {
            if (ViewModel.SelectedWorkspace?.SelectedSurface?.FocusedPaneId is { } pane)
                AgentDashboardHub.OpenTimeline(pane, this);
        }),
    ];
}
