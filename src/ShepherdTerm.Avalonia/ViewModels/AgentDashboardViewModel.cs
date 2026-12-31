using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.ViewModels;

/// <summary>Where the dashboard's panes come from (the app: workspaces, tracker, recorder; tests: a fake).</summary>
public interface IAgentDashboardSource
{
    IReadOnlyList<AgentDashboardPane> Snapshot();
}

/// <summary>What the dashboard's row actions do (the app: select workspace/tab, focus the pane, …; tests: a fake).</summary>
public interface IAgentPaneNavigator
{
    void Navigate(AgentDashboardPane pane);
    void OpenTimeline(AgentDashboardPane pane);
    void CopyText(string text);
}

/// <summary>
/// The agent dashboard: one row per pane that has or had an agent, needs-you first. Refreshed by the
/// owner on the status recompute cadence (never per output chunk); rows are replaced only when
/// something visible changed.
/// </summary>
public sealed partial class AgentDashboardViewModel : ObservableObject
{
    private readonly IAgentDashboardSource _source;
    private readonly IAgentPaneNavigator _navigator;
    private readonly Func<AgentDashboardPane, string?> _resumeCommand;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeZoneInfo? _zone;

    /// <param name="resumeCommand">The resume command for a pane, or null when no session is known.</param>
    public AgentDashboardViewModel(
        IAgentDashboardSource source,
        IAgentPaneNavigator navigator,
        Func<AgentDashboardPane, string?>? resumeCommand = null,
        Func<DateTimeOffset>? utcNow = null,
        TimeZoneInfo? zone = null)
    {
        _source = source;
        _navigator = navigator;
        _resumeCommand = resumeCommand ?? (_ => null);
        _now = utcNow ?? (() => DateTimeOffset.UtcNow);
        _zone = zone;
    }

    public ObservableCollection<AgentDashboardRow> Rows { get; } = [];

    /// <summary>"2 need you · 3 working · 1 idle".</summary>
    [ObservableProperty]
    private string _headerText = "No agents running";

    /// <summary>Rebuilds the rows (UI thread). Returns true when they changed.</summary>
    public bool Refresh()
    {
        var rows = AgentDashboard.Build(_source.Snapshot(), _now(), _zone);
        HeaderText = AgentDashboard.HeaderText(rows);
        if (rows.SequenceEqual(Rows))
            return false;
        Rows.Clear();
        foreach (var row in rows)
            Rows.Add(row);
        return true;
    }

    /// <summary>Clicking a row: jump to that pane.</summary>
    public void Activate(AgentDashboardRow row) => _navigator.Navigate(row.Pane);

    public void OpenTimeline(AgentDashboardRow row) => _navigator.OpenTimeline(row.Pane);

    public string? ResumeCommandFor(AgentDashboardRow row) =>
        string.IsNullOrEmpty(row.Pane.SessionId) ? null : _resumeCommand(row.Pane);

    /// <summary>Copies the resume command when a session is known. False when there is none.</summary>
    public bool CopyResumeCommand(AgentDashboardRow row)
    {
        var command = ResumeCommandFor(row);
        if (string.IsNullOrEmpty(command))
            return false;
        _navigator.CopyText(command);
        return true;
    }
}
