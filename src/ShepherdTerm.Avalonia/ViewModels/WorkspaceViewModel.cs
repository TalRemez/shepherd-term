using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.ViewModels;

/// <summary>A workspace (sidebar entry) and its tabs. Port of the WPF WorkspaceViewModel.</summary>
public partial class WorkspaceViewModel : ObservableObject, IDisposable
{
    public Workspace Workspace { get; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _iconGlyph;
    [ObservableProperty] private string _accentColor;
    [ObservableProperty] private ObservableCollection<SurfaceViewModel> _surfaces = [];
    [ObservableProperty] private SurfaceViewModel? _selectedSurface;
    [ObservableProperty] private string? _gitBranch;
    [ObservableProperty] private string? _workingDirectory;
    [ObservableProperty] private string? _latestNotificationText;
    [ObservableProperty] private int _unreadNotificationCount;
    [ObservableProperty] private bool _hasNotification;
    [ObservableProperty] private AgentType _detectedAgent;

    /// <summary>Worst agent status over all tabs and panes.</summary>
    [ObservableProperty] private PaneActivity _activity;

    /// <summary>A pane needs the user and they haven't looked at it yet: the sidebar item pulses.</summary>
    [ObservableProperty] private bool _needsAttention;

    /// <summary>"2 panes need you · 1 working · 1 idle".</summary>
    [ObservableProperty] private string _activityTooltip = "";

    public int NeedsInputCount { get; private set; }
    public int UnseenNeedsInputCount { get; private set; }
    public int WorkingCount { get; private set; }
    public int IdleCount { get; private set; }

    public string AgentLabel => AgentDetector.GetLabel(DetectedAgent);
    public string AgentIcon => AgentDetector.GetIcon(DetectedAgent);

    private readonly NotificationService _notifications;
    private readonly Timer _infoRefreshTimer;
    private int _refreshing;

    public WorkspaceViewModel(Workspace workspace, NotificationService notifications)
    {
        Workspace = workspace;
        _name = workspace.Name;
        _iconGlyph = workspace.IconGlyph;
        _accentColor = workspace.AccentColor;
        _workingDirectory = workspace.WorkingDirectory;
        _notifications = notifications;

        foreach (var surface in workspace.Surfaces)
            Surfaces.Add(NewSurfaceViewModel(surface));

        SelectedSurface = workspace.SelectedSurface != null
            ? Surfaces.FirstOrDefault(s => s.Surface.Id == workspace.SelectedSurface.Id)
            : Surfaces.FirstOrDefault();

        // Git branch and agent detection every 5 s, off the UI thread (results applied on it).
        _infoRefreshTimer = new Timer(_ => RefreshInfo(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
    }

    private SurfaceViewModel NewSurfaceViewModel(Surface surface)
    {
        var vm = new SurfaceViewModel(surface, Workspace.Id, _notifications);
        vm.WorkingDirectoryChanged += dir => Dispatcher.UIThread.Post(() =>
        {
            WorkingDirectory = dir;
            Workspace.WorkingDirectory = dir;
        });
        return vm;
    }

    /// <summary>Recomputes the aggregate from the panes (UI thread).</summary>
    public void RefreshActivity()
    {
        int needs = 0, unseen = 0, working = 0, idle = 0;
        foreach (var surface in Surfaces)
        {
            var c = surface.ActivityCounts();
            needs += c.NeedsInput;
            unseen += c.Unseen;
            working += c.Working;
            idle += c.Idle;
        }
        (NeedsInputCount, UnseenNeedsInputCount, WorkingCount, IdleCount) = (needs, unseen, working, idle);
        Activity = needs > 0 ? PaneActivity.NeedsInput
            : working > 0 ? PaneActivity.Working
            : idle > 0 ? PaneActivity.Idle
            : PaneActivity.None;
        NeedsAttention = unseen > 0;
        ActivityTooltip = PaneActivityTracker.Describe(needs, working, idle);
    }

    [RelayCommand]
    public void CreateNewSurface()
    {
        var surface = new Surface { Name = $"Terminal {Surfaces.Count + 1}" };
        Workspace.Surfaces.Add(surface);
        var vm = NewSurfaceViewModel(surface);
        Surfaces.Add(vm);
        SelectedSurface = vm;
    }

    /// <summary>Adds an already built surface (layout presets) and selects it.</summary>
    public SurfaceViewModel AddSurface(Surface surface)
    {
        Workspace.Surfaces.Add(surface);
        var vm = NewSurfaceViewModel(surface);
        Surfaces.Add(vm);
        SelectedSurface = vm;
        return vm;
    }

    [RelayCommand]
    public void CloseSurface(SurfaceViewModel? surface)
    {
        if (surface == null || Surfaces.Count <= 1) return; // keep at least one
        int index = Surfaces.IndexOf(surface);
        surface.CaptureAllPaneTranscripts("surface-close");
        surface.ForgetPanes();
        surface.Dispose();
        Surfaces.Remove(surface);
        Workspace.Surfaces.Remove(surface.Surface);
        if (SelectedSurface == surface)
            SelectedSurface = Surfaces[Math.Min(index, Surfaces.Count - 1)];
        RefreshActivity();
    }

    [RelayCommand]
    public void NextSurface()
    {
        if (Surfaces.Count == 0) return;
        int index = SelectedSurface != null ? Surfaces.IndexOf(SelectedSurface) : -1;
        SelectedSurface = Surfaces[(index + 1) % Surfaces.Count];
    }

    [RelayCommand]
    public void PreviousSurface()
    {
        if (Surfaces.Count == 0) return;
        int index = SelectedSurface != null ? Surfaces.IndexOf(SelectedSurface) : 0;
        SelectedSurface = Surfaces[(index - 1 + Surfaces.Count) % Surfaces.Count];
    }

    private void RefreshInfo()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1)
            return;
        try
        {
            var dir = WorkingDirectory ?? Workspace.WorkingDirectory;
            string? branch = string.IsNullOrEmpty(dir) ? null : GitService.GetBranch(dir);
            var agent = Dispatcher.UIThread.Invoke(() => SelectedSurface?.ShellPid) is int pid and > 0
                ? AgentDetector.DetectFromProcessId(pid)
                : AgentType.None;
            Dispatcher.UIThread.Post(() =>
            {
                if (branch != null && branch != GitBranch)
                {
                    GitBranch = branch;
                    Workspace.GitBranch = branch;
                }
                if (agent != DetectedAgent)
                {
                    DetectedAgent = agent;
                    OnPropertyChanged(nameof(AgentLabel));
                    OnPropertyChanged(nameof(AgentIcon));
                }
            });
        }
        catch
        {
            // Non-critical (git/process lookups).
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    partial void OnUnreadNotificationCountChanged(int value) => HasNotification = value > 0;
    partial void OnNameChanged(string value) => Workspace.Name = value;
    partial void OnIconGlyphChanged(string value) => Workspace.IconGlyph = value;
    partial void OnAccentColorChanged(string value) => Workspace.AccentColor = value;
    partial void OnSelectedSurfaceChanged(SurfaceViewModel? value) => Workspace.SelectedSurface = value?.Surface;

    public int CaptureAllSurfaceTranscripts(string reason) => Surfaces.Sum(s => s.CaptureAllPaneTranscripts(reason));

    /// <summary>The workspace is being closed by the user: forget its panes' status and agent sessions.</summary>
    public void ForgetPanes()
    {
        foreach (var surface in Surfaces)
            surface.ForgetPanes();
    }

    public void Dispose()
    {
        _infoRefreshTimer.Dispose();
        foreach (var surface in Surfaces)
            surface.Dispose();
    }
}
