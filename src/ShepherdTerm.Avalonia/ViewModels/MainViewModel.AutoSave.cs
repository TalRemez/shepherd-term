using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using SavedWindowState = ShepherdTerm.Core.Models.WindowState;

namespace ShepherdTerm.Avalonia.ViewModels;

/// <summary>
/// Continuous session saving (port of the WPF autosave): session.json ~1 s after every layout
/// change and every AutoSaveIntervalSeconds, so a forced stop never loses the layout. Layout
/// changes reuse buffer snapshots; the periodic save refreshes snapshots of panes that had output
/// on the timer thread (never the UI thread). Saves never overlap; closing stops autosave first.
/// </summary>
public partial class MainViewModel
{
    private static readonly TimeSpan AutoSaveDebounce = TimeSpan.FromSeconds(1);

    private static readonly HashSet<string> MainLayoutProperties =
    [
        nameof(SelectedWorkspace), nameof(SidebarVisible), nameof(SidebarWidth), nameof(CompactSidebar),
    ];

    private static readonly HashSet<string> WorkspaceLayoutProperties =
    [
        nameof(WorkspaceViewModel.Name), nameof(WorkspaceViewModel.IconGlyph), nameof(WorkspaceViewModel.AccentColor),
        nameof(WorkspaceViewModel.SelectedSurface), nameof(WorkspaceViewModel.WorkingDirectory),
    ];

    private static readonly HashSet<string> SurfaceLayoutProperties =
    [
        nameof(SurfaceViewModel.Name), nameof(SurfaceViewModel.RootNode), nameof(SurfaceViewModel.FocusedPaneId),
    ];

    private SessionAutoSaver? _autoSaver;
    private readonly PaneBufferSnapshotCache _autoSaveBuffers = new();
    private SavedWindowState? _lastKnownWindow;

    /// <summary>The window reports its placement here (UI thread) for autosaves.</summary>
    public Func<SavedWindowState?>? WindowBoundsProvider { get; set; }

    private void StartAutoSave(SavedWindowState? savedWindow)
    {
        _lastKnownWindow = savedWindow;
        var interval = TimeSpan.FromSeconds(Math.Clamp(SettingsService.Current.AutoSaveIntervalSeconds, 5, 3600));
        _autoSaver = new SessionAutoSaver(
            CaptureStateForAutoSave,
            _autoSaveBuffers,
            state => SessionPersistenceService.Save(state),
            AutoSaveDebounce,
            interval,
            ex => AppServices.Log($"[AutoSave] failed: {ex.GetType().Name}: {ex.Message}"));

        PropertyChanged += OnMainLayoutPropertyChanged;
        Workspaces.CollectionChanged += OnWorkspacesChanged;
        foreach (var ws in Workspaces)
            WatchWorkspace(ws);
    }

    /// <summary>Stops autosaving before the final save on close (which must not be overwritten).</summary>
    private void StopAutoSave()
    {
        var saver = _autoSaver;
        _autoSaver = null;
        saver?.Dispose();
    }

    /// <summary>A layout-only save soon (also used by views after splitter drags).</summary>
    public void RequestAutoSave() => _autoSaver?.RequestLayoutSave();

    private void OnMainLayoutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != null && MainLayoutProperties.Contains(e.PropertyName))
            RequestAutoSave();
    }

    private void OnWorkspacesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var ws in e.OldItems?.OfType<WorkspaceViewModel>() ?? [])
            UnwatchWorkspace(ws);
        foreach (var ws in e.NewItems?.OfType<WorkspaceViewModel>() ?? [])
            WatchWorkspace(ws);
        RequestAutoSave();
    }

    private void WatchWorkspace(WorkspaceViewModel ws)
    {
        ws.PropertyChanged += OnWorkspaceLayoutPropertyChanged;
        ws.Surfaces.CollectionChanged += OnSurfacesChanged;
        foreach (var surface in ws.Surfaces)
            surface.PropertyChanged += OnSurfaceLayoutPropertyChanged;
    }

    private void UnwatchWorkspace(WorkspaceViewModel ws)
    {
        ws.PropertyChanged -= OnWorkspaceLayoutPropertyChanged;
        ws.Surfaces.CollectionChanged -= OnSurfacesChanged;
        foreach (var surface in ws.Surfaces)
            surface.PropertyChanged -= OnSurfaceLayoutPropertyChanged;
    }

    private void OnWorkspaceLayoutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != null && WorkspaceLayoutProperties.Contains(e.PropertyName))
            RequestAutoSave();
    }

    private void OnSurfacesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var s in e.OldItems?.OfType<SurfaceViewModel>() ?? [])
            s.PropertyChanged -= OnSurfaceLayoutPropertyChanged;
        foreach (var s in e.NewItems?.OfType<SurfaceViewModel>() ?? [])
            s.PropertyChanged += OnSurfaceLayoutPropertyChanged;
        RequestAutoSave();
    }

    private void OnSurfaceLayoutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != null && SurfaceLayoutProperties.Contains(e.PropertyName))
            RequestAutoSave();
    }

    /// <summary>
    /// Runs on a timer thread; the layout state is built on the UI thread (it reads view models).
    /// Buffer snapshots are taken afterwards by the saver on its own thread.
    /// </summary>
    private AutoSaveCapture? CaptureStateForAutoSave(AutoSaveKind kind)
    {
        if (AppServices.IsShuttingDown)
            return null;
        try
        {
            return Dispatcher.UIThread.Invoke(() =>
            {
                if (_autoSaver == null || AppServices.IsShuttingDown)
                    return null;
                var panes = new List<(string SurfaceId, string PaneId, Core.Terminal.TerminalSession Session)>();
                foreach (var workspace in Workspaces)
                    foreach (var surface in workspace.Surfaces)
                        panes.AddRange(surface.PreparePaneStatesForAutoSave(_autoSaveBuffers));
                if (WindowBoundsProvider?.Invoke() is { } bounds)
                    _lastKnownWindow = bounds;
                var w = _lastKnownWindow;
                var capture = new AutoSaveCapture(SessionPersistenceService.BuildState(
                    Workspaces.Select(ws => ws.Workspace).ToList(),
                    SelectedWorkspace != null ? Workspaces.IndexOf(SelectedWorkspace) : null,
                    w?.X ?? 0, w?.Y ?? 0, w?.Width ?? 0, w?.Height ?? 0, w?.IsMaximized ?? false,
                    SidebarWidth, SidebarVisible, CompactSidebar));
                capture.AddPanes(panes);
                return capture;
            }, DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            AppServices.Log($"[AutoSave] capture failed: {ex.GetType().Name}");
            return null;
        }
    }
}
