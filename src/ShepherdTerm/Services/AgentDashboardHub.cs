using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Resume;
using ShepherdTerm.ViewModels;
using ShepherdTerm.Views;

namespace ShepherdTerm.Services;

/// <summary>
/// App glue for the agent dashboard and the per-pane agent timeline. Consumes the existing status
/// events (never changes them): <see cref="PaneActivityTracker.StateChanged"/>, notifications, Teams
/// questions / answers / follow-ups, agent session records and resume. Records into
/// <see cref="Recorder"/> (in memory, 500 events per pane) and appends to the daily JSONL files.
/// Nothing here runs per output chunk.
/// </summary>
public static class AgentDashboardHub
{
    private static MainViewModel? _viewModel;
    private static bool _attached;

    public static AgentTimelineRecorder Recorder { get; } = new();

    public static AgentTimelineLog TimelineLog { get; private set; } =
        new(AgentTimelineLog.DefaultDirectory, () => SettingsService.Current.AgentTimelineRetentionDays);

    /// <summary>Something the dashboard shows may have changed (any thread; the dashboard coalesces).</summary>
    public static event Action? Changed;

    /// <summary>Starts recording (called by <see cref="MainViewModel"/> right after <see cref="PaneActivityHub.Attach"/>).</summary>
    public static void Attach(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        if (_attached)
            return;
        _attached = true;
        try
        {
            TimelineLog = new AgentTimelineLog(AgentTimelineLog.DefaultDirectory,
                () => SettingsService.Current.AgentTimelineRetentionDays) { Log = LogError };
            Recorder.Recorded += e =>
            {
                if (SettingsService.Current.AgentTimelinePersist)
                    TimelineLog.Append(e);
                Changed?.Invoke();
            };

            PaneActivityHub.Tracker.StateChanged += OnStateChanged;
            App.NotificationService.NotificationAdded += n =>
            {
                if (string.IsNullOrEmpty(n.PaneId))
                    return;
                Recorder.OnNotification(n.PaneId, n.Title, n.Body, question: n.Ask || n.Options != null || n.Menu != null);
            };

            var ask = TeamsNotificationBridge.Ask;
            ask.QuestionIssued += q =>
            {
                if (!q.IsTest && !q.IsUpdate && !q.IsMessageCard && !string.IsNullOrEmpty(q.PaneId))
                    Recorder.OnTeamsQuestion(q.PaneId);
            };
            // Handled (not Answered): a "Message an agent" answer's pane is the decision's target.
            ask.Processor.Handled += d =>
            {
                if (d.Delivered && d.Question is { IsTest: false } && d.Target is { } target && !string.IsNullOrEmpty(target.PaneId))
                    Recorder.OnTeamsAnswer(target.PaneId);
            };
            // Follow-ups only have a send hook (set by the Teams bridge, which attaches first): wrap it.
            if (ask.FollowUps.Send is { } send)
            {
                ask.FollowUps.Send = n =>
                {
                    if (!string.IsNullOrEmpty(n.PaneId))
                        Recorder.OnFollowUp(n.PaneId, n.Title);
                    return send(n);
                };
            }

            foreach (var (pane, info) in PaneActivityHub.AgentSessions.All())
                Recorder.OnAgentSession(pane, info);
            PaneActivityHub.AgentSessions.Changed += (pane, info) => Recorder.OnAgentSession(pane, info);
            PaneResume.Restore.ResumePrepared += (pane, agent) => Recorder.OnResumePrepared(pane, agent.Agent, agent.SessionId);

            if (Application.Current != null)
                Application.Current.Exit += (_, _) => TimelineLog.Flush();
        }
        catch (Exception ex)
        {
            LogError($"attach: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void OnStateChanged(string paneId, PaneActivityInfo info)
    {
        // Tick runs on the UI thread; RemovePane (pane closed) may not.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => OnStateChanged(paneId, info));
            return;
        }
        // A closed pane publishes a final None while its session is still being torn down: look
        // again once the close has finished, so that isn't recorded as "the agent exited".
        if (info.State == PaneActivity.None && dispatcher != null)
        {
            dispatcher.BeginInvoke(DispatcherPriority.Background, () => RecordState(paneId, PaneActivity.None));
            return;
        }
        RecordState(paneId, info.State);
    }

    private static void RecordState(string paneId, PaneActivity state)
    {
        try
        {
            if (state == PaneActivity.None && FindPane(paneId) == null)
                return;
            Recorder.OnStateChanged(paneId, state);
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            LogError($"state pane={paneId}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>The user typed into a pane (UI thread, per keystroke; called before the status hub sees it).</summary>
    public static void OnLocalInput(string paneId)
    {
        try { Recorder.OnLocalInput(paneId); }
        catch (Exception ex) { LogError($"input: {ex.GetType().Name}"); }
    }

    // ── Dashboard data ──────────────────────────────────────────

    /// <summary>The live dashboard source over the main view model.</summary>
    public static IAgentDashboardSource Source { get; } = new LiveSource();

    public static IAgentPaneNavigator Navigator { get; } = new LiveNavigator();

    /// <summary>The resume command for a pane with a known session (Settings → resume templates).</summary>
    public static string? ResumeCommand(AgentDashboardPane pane)
    {
        var info = PaneResume.AgentSessionFor(pane.PaneId);
        return info?.SessionId == null ? null : ResumeCommandBuilder.Build(info, ResumeOptions.FromSettings(SettingsService.Current));
    }

    private sealed class LiveSource : IAgentDashboardSource
    {
        public IReadOnlyList<AgentDashboardPane> Snapshot()
        {
            var list = new List<AgentDashboardPane>();
            if (_viewModel == null)
                return list;
            var order = 0;
            foreach (var workspace in _viewModel.Workspaces)
            {
                foreach (var surface in workspace.Surfaces)
                {
                    foreach (var paneId in surface.PaneIds)
                    {
                        order++;
                        var state = PaneActivityHub.Tracker.GetInfo(paneId).State;
                        var summary = Recorder.Summary(paneId);
                        var agentInfo = PaneResume.AgentSessionFor(paneId);
                        var (agent, sessionId) = AgentDashboard.AgentOf(agentInfo);
                        if (state == PaneActivity.None && summary?.HadAgent != true && agent == null)
                            continue;
                        var session = surface.GetSession(paneId);
                        var folder = session?.WorkingDirectory ?? agentInfo?.Cwd;
                        list.Add(new AgentDashboardPane
                        {
                            PaneId = paneId,
                            WorkspaceId = workspace.Workspace.Id,
                            SurfaceId = surface.Surface.Id,
                            WorkspaceName = workspace.Name,
                            PaneName = surface.GetPaneTitle(paneId, session?.Title),
                            State = state,
                            StateSince = summary?.State == state ? summary.StateSince : null,
                            Agent = agent,
                            SessionId = sessionId,
                            Folder = folder,
                            // The branch is known per workspace folder only (no git call per pane).
                            GitBranch = folder == null || AgentDashboard.SameFolder(folder, workspace.WorkingDirectory) ? workspace.GitBranch : null,
                            LastMessage = summary?.LastMessage,
                            TeamsQuestionPending = summary?.TeamsQuestionPending == true,
                            HadAgent = summary?.HadAgent == true || agent != null,
                            Order = order,
                        });
                    }
                }
            }
            return list;
        }
    }

    private sealed class LiveNavigator : IAgentPaneNavigator
    {
        public void Navigate(AgentDashboardPane pane) => NavigateTo(pane.WorkspaceId, pane.SurfaceId, pane.PaneId);

        public void OpenTimeline(AgentDashboardPane pane) => AgentDashboardHub.OpenTimeline(pane.PaneId);

        public void CopyText(string text)
        {
            try { Clipboard.SetText(text); }
            catch (Exception ex) { LogError($"copy: {ex.GetType().Name}"); }
        }
    }

    /// <summary>Selects the pane's workspace and tab and focuses the pane (UI thread).</summary>
    public static bool NavigateTo(string workspaceId, string surfaceId, string paneId)
    {
        var vm = _viewModel;
        if (vm == null)
            return false;
        var workspace = vm.Workspaces.FirstOrDefault(w => w.Workspace.Id == workspaceId)
            ?? vm.Workspaces.FirstOrDefault(w => w.Surfaces.Any(s => s.PaneIds.Contains(paneId)));
        var surface = workspace?.Surfaces.FirstOrDefault(s => s.PaneIds.Contains(paneId))
            ?? workspace?.Surfaces.FirstOrDefault(s => s.Surface.Id == surfaceId);
        if (workspace == null || surface == null)
            return false;
        vm.SelectedWorkspace = workspace;
        workspace.SelectedSurface = surface;
        surface.FocusPane(paneId);
        return true;
    }

    /// <summary>"workspace / pane" for a pane id, or null when it doesn't exist (UI thread).</summary>
    public static string? PaneLabel(string paneId)
    {
        if (FindPane(paneId) is not ({ } workspace, { } surface))
            return null;
        return $"{workspace.Name} / {surface.GetPaneTitle(paneId, surface.GetSession(paneId)?.Title)}";
    }

    private static (WorkspaceViewModel Workspace, SurfaceViewModel Surface)? FindPane(string paneId)
    {
        if (_viewModel == null || string.IsNullOrEmpty(paneId))
            return null;
        foreach (var workspace in _viewModel.Workspaces)
        {
            foreach (var surface in workspace.Surfaces)
            {
                if (surface.GetSession(paneId) != null)
                    return (workspace, surface);
            }
        }
        return null;
    }

    // ── Timeline window ─────────────────────────────────────────

    /// <summary>Opens (or brings up) the pane's agent timeline (UI thread).</summary>
    public static void OpenTimeline(string paneId, Window? owner = null)
    {
        try
        {
            var existing = Application.Current?.Windows.OfType<AgentTimelineWindow>().FirstOrDefault(w => w.PaneId == paneId);
            if (existing != null)
            {
                existing.Activate();
                return;
            }
            var window = new AgentTimelineWindow(Recorder, paneId, PaneLabel(paneId) ?? "Pane");
            owner ??= Application.Current?.MainWindow;
            if (owner != null && owner.IsLoaded)
                window.Owner = owner;
            window.Show();
        }
        catch (Exception ex)
        {
            LogError($"open timeline: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>"Agent timeline…" for a pane header's context menu.</summary>
    public static MenuItem CreateTimelineMenuItem(string paneId)
    {
        var item = new MenuItem { Header = "Agent timeline…" };
        item.Click += (_, _) => OpenTimeline(paneId);
        return item;
    }

    private static void LogError(string message)
    {
        // The dashboard is informational: never throw, never fail silently.
        System.Diagnostics.Debug.WriteLine($"[AgentDashboard] {message}");
        try { App.DaemonLog($"[AgentDashboard] ERROR {message}"); }
        catch (Exception) { /* logging must not throw */ }
    }
}
