using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using SavedWindowState = ShepherdTerm.Core.Models.WindowState;

namespace ShepherdTerm.ViewModels;

/// <summary>
/// Continuous session saving: session.json is written ~1 s after every layout change (workspace /
/// surface / pane create, close, split, rename, focus) and every <see cref="ShepherdSettings.AutoSaveIntervalSeconds"/>
/// (default 30 s), so a forced stop or reboot never loses the layout. Saving on close is unchanged.
/// Layout changes save the layout only (buffer snapshots are reused); the periodic save also
/// refreshes the buffer snapshots of panes that had output, on the timer thread (never the UI thread).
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
            ex => App.DaemonLog($"[AutoSave] failed: {ex.GetType().Name}: {ex.Message}"));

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

    // Every trigger below is a layout change: buffers are refreshed by the periodic save only.
    private void RequestAutoSave() => _autoSaver?.RequestLayoutSave();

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
    /// Buffer snapshots are not taken here: the saver takes them afterwards on its own thread.
    /// </summary>
    private AutoSaveCapture? CaptureStateForAutoSave(AutoSaveKind kind)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted || App.IsShuttingDown)
            return null;

        return dispatcher.Invoke(() =>
        {
            if (_autoSaver == null || App.IsShuttingDown)
                return null;

            var panes = new List<(string SurfaceId, string PaneId, ShepherdTerm.Core.Terminal.TerminalSession Session)>();
            foreach (var workspace in Workspaces)
                foreach (var surface in workspace.Surfaces)
                    panes.AddRange(surface.PreparePaneStatesForAutoSave(_autoSaveBuffers));

            var (x, y, width, height, maximized) = CurrentWindowBounds();
            var capture = new AutoSaveCapture(SessionPersistenceService.BuildState(
                Workspaces.Select(w => w.Workspace).ToList(),
                SelectedWorkspace != null ? Workspaces.IndexOf(SelectedWorkspace) : null,
                x, y, width, height, maximized, SidebarWidth, SidebarVisible, CompactSidebar));
            capture.AddPanes(panes);
            return capture;
        }, DispatcherPriority.Background);
    }

    private (double X, double Y, double Width, double Height, bool Maximized) CurrentWindowBounds()
    {
        if (Application.Current?.MainWindow is Window { IsLoaded: true } window && window.DataContext == this)
        {
            _lastKnownWindow = new SavedWindowState
            {
                X = window.Left,
                Y = window.Top,
                Width = window.Width,
                Height = window.Height,
                IsMaximized = window.WindowState == System.Windows.WindowState.Maximized,
            };
        }

        var w = _lastKnownWindow;
        return w == null ? (0, 0, 0, 0, false) : (w.X, w.Y, w.Width, w.Height, w.IsMaximized);
    }
}
