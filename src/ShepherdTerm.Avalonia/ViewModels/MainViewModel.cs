using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.ViewModels;

/// <summary>
/// The window's model: workspaces (sidebar), selection, sidebar/panel visibility, status bar
/// counts, session restore and save. Port of the WPF MainViewModel; partials add autosave
/// (<c>MainViewModel.AutoSave.cs</c>), the CLI pipe (<c>.Pipe.cs</c>) and layout presets (<c>.Layouts.cs</c>).
/// </summary>
public partial class MainViewModel : ObservableObject
{
    [ObservableProperty] private ObservableCollection<WorkspaceViewModel> _workspaces = [];
    [ObservableProperty] private WorkspaceViewModel? _selectedWorkspace;
    [ObservableProperty] private bool _sidebarVisible = true;
    [ObservableProperty] private double _sidebarWidth = 280;
    [ObservableProperty] private bool _compactSidebar;
    [ObservableProperty] private bool _notificationPanelVisible;
    [ObservableProperty] private int _totalUnreadCount;

    /// <summary>Status bar: "● 2 need you · 1 working" (agent status counts over all workspaces).</summary>
    [ObservableProperty] private string _activityStatusText = "";
    [ObservableProperty] private string _activityStatusTooltip = "";
    [ObservableProperty] private bool _activityStatusVisible;

    private double _sidebarWidthBeforeCompact = 280;

    public bool IsSidebarExpanded => !CompactSidebar;

    /// <summary>Panes that need the user and haven't been looked at (drives the attention request).</summary>
    public int ActivityNeedsAttentionCount { get; private set; }

    public NotificationService Notifications { get; }

    public MainViewModel()
    {
        Notifications = AppServices.Notifications;
        Notifications.UnreadCountChanged += () =>
        {
            TotalUnreadCount = Notifications.UnreadCount;
            UpdateWorkspaceNotificationCounts();
        };
        PaneActivityHub.Attach(this);
        AgentDashboardHub.Attach(this);

        // Same as the WPF app: the layout is always restored (the RestoreSessionOnStartup setting is not consulted there either).
        var session = SessionPersistenceService.Load();
        if (session != null && session.Workspaces.Count > 0)
            RestoreSession(session);
        else
            CreateNewWorkspace();

        StartAutoSave(session?.Window);
    }

    /// <summary>The saved window placement (applied by the window before it opens).</summary>
    public Core.Models.WindowState? SavedWindow => _lastKnownWindow;

    /// <summary>Recomputes every tab and workspace aggregate (after a settings change).</summary>
    public void RefreshActivity()
    {
        foreach (var workspace in Workspaces)
        {
            foreach (var surface in workspace.Surfaces)
                surface.RefreshActivity();
            workspace.RefreshActivity();
        }
        RefreshActivityCounts();
    }

    /// <summary>Recomputes the status bar counts from the workspace aggregates.</summary>
    public void RefreshActivityCounts()
    {
        int needs = 0, unseen = 0, working = 0, idle = 0;
        foreach (var workspace in Workspaces)
        {
            needs += workspace.NeedsInputCount;
            unseen += workspace.UnseenNeedsInputCount;
            working += workspace.WorkingCount;
            idle += workspace.IdleCount;
        }
        ActivityNeedsAttentionCount = unseen;
        var settings = SettingsService.Current;
        ActivityStatusText = StatusBarActivityText(needs, working);
        ActivityStatusTooltip = PaneActivityTracker.Describe(needs, working, idle);
        ActivityStatusVisible = settings.AgentStatusEnabled && settings.AgentStatusBarCounts && ActivityStatusText.Length > 0;
    }

    /// <summary>"● 2 need you · 1 working" (empty when no pane needs you or works).</summary>
    public static string StatusBarActivityText(int needsInput, int working)
    {
        var parts = new List<string>(2);
        if (needsInput > 0)
            parts.Add($"{needsInput} need{(needsInput == 1 ? "s" : "")} you");
        if (working > 0)
            parts.Add($"{working} working");
        return parts.Count == 0 ? "" : "● " + string.Join(" · ", parts);
    }

    [RelayCommand]
    public void CreateNewWorkspace()
    {
        if (TryCreateWorkspaceFromDefaultPreset())
            return;
        var workspace = new Workspace { Name = $"Workspace {Workspaces.Count + 1}" };
        var surface = new Surface { Name = "Terminal 1" };
        workspace.Surfaces.Add(surface);
        workspace.SelectedSurface = surface;
        var vm = new WorkspaceViewModel(workspace, Notifications);
        Workspaces.Add(vm);
        SelectedWorkspace = vm;
    }

    [RelayCommand]
    public void CloseWorkspace(WorkspaceViewModel? workspace)
    {
        if (workspace == null || Workspaces.Count <= 1) return; // keep at least one
        int index = Workspaces.IndexOf(workspace);
        workspace.CaptureAllSurfaceTranscripts("workspace-close");
        workspace.ForgetPanes();
        workspace.Dispose();
        Workspaces.Remove(workspace);
        if (SelectedWorkspace == workspace)
            SelectedWorkspace = Workspaces[Math.Min(index, Workspaces.Count - 1)];
        RefreshActivityCounts();
    }

    [RelayCommand]
    public void SelectWorkspace(int index)
    {
        if (index >= 0 && index < Workspaces.Count)
            SelectedWorkspace = Workspaces[index];
    }

    [RelayCommand]
    public void NextWorkspace()
    {
        if (Workspaces.Count == 0) return;
        int index = SelectedWorkspace != null ? Workspaces.IndexOf(SelectedWorkspace) : -1;
        SelectedWorkspace = Workspaces[(index + 1) % Workspaces.Count];
    }

    [RelayCommand]
    public void PreviousWorkspace()
    {
        if (Workspaces.Count == 0) return;
        int index = SelectedWorkspace != null ? Workspaces.IndexOf(SelectedWorkspace) : 0;
        SelectedWorkspace = Workspaces[(index - 1 + Workspaces.Count) % Workspaces.Count];
    }

    /// <summary>Moves a workspace in the sidebar (drag and drop).</summary>
    public void MoveWorkspace(WorkspaceViewModel workspace, int newIndex)
    {
        int old = Workspaces.IndexOf(workspace);
        if (old < 0 || newIndex < 0 || newIndex >= Workspaces.Count || old == newIndex) return;
        Workspaces.Move(old, newIndex);
    }

    [RelayCommand] public void ToggleSidebar() => SidebarVisible = !SidebarVisible;
    [RelayCommand] public void ToggleCompactSidebar() => CompactSidebar = !CompactSidebar;
    [RelayCommand] public void ToggleNotificationPanel() => NotificationPanelVisible = !NotificationPanelVisible;

    partial void OnCompactSidebarChanged(bool value)
    {
        if (value)
        {
            if (SidebarWidth > 120)
                _sidebarWidthBeforeCompact = SidebarWidth;
            SidebarWidth = 92;
        }
        else
        {
            SidebarWidth = Math.Max(220, _sidebarWidthBeforeCompact);
        }
        OnPropertyChanged(nameof(IsSidebarExpanded));
    }

    [RelayCommand]
    public void JumpToLatestUnread()
    {
        var latest = Notifications.GetLatestUnread();
        if (latest == null) return;
        var workspace = Workspaces.FirstOrDefault(w => w.Workspace.Id == latest.WorkspaceId);
        if (workspace != null)
        {
            SelectedWorkspace = workspace;
            var surface = workspace.Surfaces.FirstOrDefault(s => s.Surface.Id == latest.SurfaceId);
            if (surface != null)
            {
                workspace.SelectedSurface = surface;
                if (latest.PaneId != null)
                    surface.FocusPane(latest.PaneId);
            }
        }
        Notifications.MarkAsRead(latest.Id);
    }

    [RelayCommand] public void MarkAllNotificationsRead() => Notifications.MarkAllAsRead();

    private void UpdateWorkspaceNotificationCounts()
    {
        foreach (var ws in Workspaces)
        {
            ws.UnreadNotificationCount = Notifications.GetUnreadCount(ws.Workspace.Id);
            ws.LatestNotificationText = Notifications.GetLatestText(ws.Workspace.Id);
        }
    }

    /// <summary>Final save on close: transcripts, snapshots, layout (autosave stopped first so it can't overwrite this).</summary>
    public void SaveSession(double x, double y, double width, double height, bool isMaximized)
    {
        StopAutoSave();
        foreach (var workspace in Workspaces)
        {
            foreach (var surface in workspace.Surfaces)
            {
                surface.CaptureAllPaneTranscripts("session-close");
                surface.CapturePaneSnapshotsForPersistence();
            }
        }
        var state = SessionPersistenceService.BuildState(
            Workspaces.Select(w => w.Workspace).ToList(),
            SelectedWorkspace != null ? Workspaces.IndexOf(SelectedWorkspace) : null,
            x, y, width, height, isMaximized, SidebarWidth, SidebarVisible, CompactSidebar);
        SessionPersistenceService.Save(state);
    }

    private void RestoreSession(SessionState session)
    {
        foreach (var wsState in session.Workspaces)
        {
            var workspace = new Workspace
            {
                Id = wsState.Id,
                Name = wsState.Name,
                IconGlyph = string.IsNullOrWhiteSpace(wsState.IconGlyph) ? "" : wsState.IconGlyph,
                AccentColor = string.IsNullOrWhiteSpace(wsState.AccentColor) ? "#FF818CF8" : wsState.AccentColor,
                WorkingDirectory = wsState.WorkingDirectory,
            };
            foreach (var surfState in wsState.Surfaces)
            {
                var surface = new Surface
                {
                    Id = surfState.Id,
                    Name = surfState.Name,
                    FocusedPaneId = surfState.FocusedPaneId,
                    PaneCustomNames = new Dictionary<string, string>(surfState.PaneCustomNames),
                    // New PaneStateSnapshot fields must be copied here too (AGENTS.md).
                    PaneSnapshots = surfState.PaneSnapshots.ToDictionary(
                        kvp => kvp.Key,
                        kvp => new PaneStateSnapshot
                        {
                            CapturedAt = kvp.Value.CapturedAt,
                            WorkingDirectory = kvp.Value.WorkingDirectory,
                            Shell = kvp.Value.Shell,
                            CommandHistory = kvp.Value.CommandHistory.ToList(),
                            BufferSnapshot = kvp.Value.BufferSnapshot?.Clone(),
                            AgentSession = kvp.Value.AgentSession?.Copy(),
                        }),
                };
                if (surfState.RootNode != null)
                    surface.RootSplitNode = SessionPersistenceService.DeserializeSplitNode(surfState.RootNode);
                workspace.Surfaces.Add(surface);
            }
            workspace.SelectedSurface = wsState.SelectedSurfaceIndex is int si && si >= 0 && si < workspace.Surfaces.Count
                ? workspace.Surfaces[si]
                : workspace.Surfaces.FirstOrDefault();

            // Before the sessions start: each pane then reattaches or enters resume mode.
            foreach (var restoredSurface in workspace.Surfaces)
                PaneResume.ExpectRestore(restoredSurface);

            Workspaces.Add(new WorkspaceViewModel(workspace, Notifications));
        }

        SelectedWorkspace = session.SelectedWorkspaceIndex is int wi && wi >= 0 && wi < Workspaces.Count
            ? Workspaces[wi]
            : Workspaces.FirstOrDefault();

        if (session.Window != null)
        {
            SidebarWidth = Math.Clamp(session.Window.SidebarWidth, 220, 500);
            SidebarVisible = session.Window.SidebarVisible;
            CompactSidebar = false;
        }
    }
}
