using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.ViewModels;

public partial class WorkspaceViewModel : ObservableObject, IDisposable
{
    public Workspace Workspace { get; }

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private string _iconGlyph;

    [ObservableProperty]
    private string _accentColor;

    [ObservableProperty]
    private ObservableCollection<SurfaceViewModel> _surfaces = [];

    [ObservableProperty]
    private SurfaceViewModel? _selectedSurface;

    [ObservableProperty]
    private string? _gitBranch;

    [ObservableProperty]
    private string? _workingDirectory;

    [ObservableProperty]
    private string? _latestNotificationText;

    [ObservableProperty]
    private int _unreadNotificationCount;

    [ObservableProperty]
    private string _portsDisplay = "";

    [ObservableProperty]
    private bool _hasNotification;

    [ObservableProperty]
    private AgentType _detectedAgent;

    /// <summary>Worst agent status over all tabs and panes.</summary>
    [ObservableProperty]
    private PaneActivity _activity;

    /// <summary>A pane needs the user and they haven't looked at it yet: the sidebar item flashes.</summary>
    [ObservableProperty]
    private bool _needsAttention;

    /// <summary>"2 panes need you · 1 working · 1 idle".</summary>
    [ObservableProperty]
    private string _activityTooltip = "";

    public int NeedsInputCount { get; private set; }
    public int UnseenNeedsInputCount { get; private set; }
    public int WorkingCount { get; private set; }
    public int IdleCount { get; private set; }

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

    public string AgentLabel => AgentDetector.GetLabel(DetectedAgent);
    public string AgentIcon => AgentDetector.GetIcon(DetectedAgent);
    public string IconFontFamily => IsPrivateUseGlyph(IconGlyph) ? "Segoe MDL2 Assets" : "Segoe UI Emoji";

    private readonly NotificationService _notificationService;
    private System.Threading.Timer? _infoRefreshTimer;

    public WorkspaceViewModel(Workspace workspace, NotificationService notificationService)
    {
        Workspace = workspace;
        _name = workspace.Name;
        _iconGlyph = workspace.IconGlyph;
        _accentColor = workspace.AccentColor;
        _notificationService = notificationService;

        // Create surface VMs for existing surfaces
        foreach (var surface in workspace.Surfaces)
        {
            var surfaceVm = new SurfaceViewModel(surface, workspace.Id, notificationService);
            surfaceVm.WorkingDirectoryChanged += OnSurfaceWorkingDirectoryChanged;
            Surfaces.Add(surfaceVm);
        }

        if (workspace.SelectedSurface != null)
        {
            SelectedSurface = Surfaces.FirstOrDefault(s => s.Surface.Id == workspace.SelectedSurface.Id);
        }
        else if (Surfaces.Count > 0)
        {
            SelectedSurface = Surfaces[0];
        }

        // Start periodic info refresh (git branch, ports)
        _infoRefreshTimer = new System.Threading.Timer(_ => RefreshInfo(), null, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    [RelayCommand]
    public void CreateNewSurface()
    {
        var surface = new Surface { Name = $"Terminal {Surfaces.Count + 1}" };
        Workspace.Surfaces.Add(surface);

        var surfaceVm = new SurfaceViewModel(surface, Workspace.Id, _notificationService);
        surfaceVm.WorkingDirectoryChanged += OnSurfaceWorkingDirectoryChanged;
        Surfaces.Add(surfaceVm);
        SelectedSurface = surfaceVm;
    }

    [RelayCommand]
    public void CloseSurface(SurfaceViewModel? surface)
    {
        if (surface == null) return;
        if (Surfaces.Count <= 1) return; // Keep at least one

        int index = Surfaces.IndexOf(surface);
        surface.CaptureAllPaneTranscripts("surface-close");
        surface.ForgetPanes();
        surface.Dispose();
        Surfaces.Remove(surface);
        Workspace.Surfaces.Remove(surface.Surface);

        if (SelectedSurface == surface)
        {
            SelectedSurface = Surfaces[Math.Min(index, Surfaces.Count - 1)];
        }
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

    [RelayCommand]
    public void Rename()
    {
        // This would be handled by the view showing an input box
    }

    private void OnSurfaceWorkingDirectoryChanged(string directory)
    {
        WorkingDirectory = directory;
        Workspace.WorkingDirectory = directory;
    }

    private void RefreshInfo()
    {
        try
        {
            var dir = WorkingDirectory ?? Workspace.WorkingDirectory;
            if (!string.IsNullOrEmpty(dir))
            {
                var branch = GitService.GetBranch(dir);
                if (branch != GitBranch)
                {
                    GitBranch = branch;
                    Workspace.GitBranch = branch;
                }
            }

            // AI agent detection
            var activeSurface = SelectedSurface;
            if (activeSurface?.ShellPid is int pid and > 0)
            {
                var agent = AgentDetector.DetectFromProcessId(pid);
                if (agent != DetectedAgent)
                {
                    DetectedAgent = agent;
                    OnPropertyChanged(nameof(AgentLabel));
                    OnPropertyChanged(nameof(AgentIcon));
                }
            }
        }
        catch
        {
            // Non-critical
        }
    }

    partial void OnUnreadNotificationCountChanged(int value)
    {
        HasNotification = value > 0;
    }

    partial void OnNameChanged(string value)
    {
        Workspace.Name = value;
    }

    partial void OnIconGlyphChanged(string value)
    {
        Workspace.IconGlyph = value;
        OnPropertyChanged(nameof(IconFontFamily));
    }

    partial void OnAccentColorChanged(string value)
    {
        Workspace.AccentColor = value;
    }

    private static bool IsPrivateUseGlyph(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        int codePoint = char.ConvertToUtf32(value, 0);
        return codePoint is >= 0xE000 and <= 0xF8FF;
    }

    public int CaptureAllSurfaceTranscripts(string reason)
    {
        int captured = 0;
        foreach (var surface in Surfaces)
            captured += surface.CaptureAllPaneTranscripts(reason);

        return captured;
    }

    /// <summary>The workspace is being closed by the user: forget its panes' status and agent sessions.</summary>
    public void ForgetPanes()
    {
        foreach (var surface in Surfaces)
            surface.ForgetPanes();
    }

    public void Dispose()
    {
        _infoRefreshTimer?.Dispose();
        foreach (var surface in Surfaces)
            surface.Dispose();
    }
}
