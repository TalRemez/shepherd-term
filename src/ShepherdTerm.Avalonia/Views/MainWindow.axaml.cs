using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Models;
using SavedWindowState = ShepherdTerm.Core.Models.WindowState;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// The main window (port of the WPF MainWindow shell): workspace sidebar, tabs, toolbar, the split
/// panes and the status bar. Features live in partial files (<c>MainWindow.*.cs</c>) and plug into
/// the named hosts: <c>TopBannerHost</c>, <c>OverlayHost</c>, <c>RightPanelHost</c>, <c>SidebarFooter</c>.
/// </summary>
public partial class MainWindow : Window
{
    private WorkspaceViewModel? _watchedWorkspace;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    public MainViewModel ViewModel { get; }

    public MainWindow() : this(CreateViewModel()) { }

    private static MainViewModel CreateViewModel()
    {
        StartupLog.Mark("view model: start");
        var vm = new MainViewModel();
        StartupLog.Mark("view model: done (session restored)");
        return vm;
    }

    public MainWindow(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        StartupLog.Mark("window: XAML loaded");
        ApplySavedPlacement(viewModel.SavedWindow);

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.WindowBoundsProvider = CurrentBounds;
        WatchWorkspace(viewModel.SelectedWorkspace);
        // The dashboard recorder sees local input before the status hub reacts to it.
        SplitHost.LocalInput += paneId => { AgentDashboardHub.OnLocalInput(paneId); PaneActivityHub.OnLocalInput(paneId); };
        SplitHost.Surface = viewModel.SelectedWorkspace?.SelectedSurface;
        PaneActivityHub.AttachWindow(this);

        WorkspaceFilterBox.TextChanged += (_, _) => ApplyWorkspaceFilter();
        WorkspaceList.ContextRequested += OnWorkspaceContextRequested;
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        ToolTip.SetTip(SplitRightButton, $"Split Right ({Shortcuts.Label("D")})");
        ToolTip.SetTip(SplitDownButton, $"Split Down ({Shortcuts.Label("D", shift: true)})");
        ToolTip.SetTip(Layout2ColButton, "Two columns");
        ToolTip.SetTip(LayoutGridButton, "Grid (2 x 2)");
        ToolTip.SetTip(EqualizeButton, "Equalize panes");
        ToolTip.SetTip(ZoomButton, $"Zoom Pane ({Shortcuts.Label("Z", shift: true)})");
        ToolTip.SetTip(NewWorkspaceButton, $"New Workspace ({Shortcuts.Label("N")})");
        ToolTip.SetTip(NewTabButton, $"New Tab ({Shortcuts.Label("T")})");
        ShortcutHint.Text = $"{Shortcuts.Label("P", shift: true)}: Commands";

        _statusTimer.Tick += (_, _) => UpdateStatusBar();
        _statusTimer.Start();
        Opened += (_, _) =>
        {
            ViewModel.StartPipeServer();
            StartupLog.Mark("window opened");
            FeaturesOnOpened();
            DispatcherTimer.RunOnce(StartupLog.Flush, TimeSpan.FromSeconds(15));
            DispatcherTimer.RunOnce(() => StartupLog.MarkMemory("after 20 s"), TimeSpan.FromSeconds(20));
        };
        Closing += OnClosing;
        MarkFirstShellOutput();
        InitializeFeatures();
        StartupLog.Mark("window: constructed");
    }

    /// <summary>Startup log: when the focused pane's shell first printed something.</summary>
    private void MarkFirstShellOutput()
    {
        if (CurrentSurface is not { FocusedPaneId: { } paneId } surface || surface.GetSession(paneId) is not { } session)
            return;
        int seen = 0;
        session.RawOutputReceived += _ =>
        {
            if (Interlocked.Exchange(ref seen, 1) == 0)
                StartupLog.Mark("first shell output");
        };
    }

    // Feature partials hook in here (each partial implements its part; empty by default).
    partial void InitializeFeatures();
    partial void FeaturesOnOpened();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedWorkspace))
        {
            WatchWorkspace(ViewModel.SelectedWorkspace);
            SplitHost.Surface = ViewModel.SelectedWorkspace?.SelectedSurface;
        }
        else if (e.PropertyName == nameof(MainViewModel.SidebarWidth) || e.PropertyName == nameof(MainViewModel.SidebarVisible))
        {
            RootGrid.ColumnDefinitions[0].Width = ViewModel.SidebarVisible ? new GridLength(ViewModel.SidebarWidth) : new GridLength(0);
        }
    }

    private void WatchWorkspace(WorkspaceViewModel? workspace)
    {
        if (_watchedWorkspace != null)
        {
            _watchedWorkspace.PropertyChanged -= OnWorkspacePropertyChanged;
            _watchedWorkspace.Surfaces.CollectionChanged -= OnSurfacesChanged;
        }
        _watchedWorkspace = workspace;
        if (workspace != null)
        {
            workspace.PropertyChanged += OnWorkspacePropertyChanged;
            workspace.Surfaces.CollectionChanged += OnSurfacesChanged;
        }
    }

    private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.SelectedSurface))
            SplitHost.Surface = _watchedWorkspace?.SelectedSurface;
    }

    private void OnSurfacesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var removed in e.OldItems?.OfType<SurfaceViewModel>() ?? [])
            SplitHost.Forget(removed);
    }

    private SurfaceViewModel? CurrentSurface => ViewModel.SelectedWorkspace?.SelectedSurface;

    private void UpdateStatusBar()
    {
        var panes = CurrentSurface?.PaneIds.Count ?? 0;
        PaneCountText.Text = panes == 1 ? "1 pane" : $"{panes} panes";
        var daemon = AppServices.Daemon;
        DaemonStatusText.Text = daemon.IsConnected ? "● Daemon" : "○ Local";
        ToolTip.SetTip(DaemonStatusText, daemon.IsConnected
            ? "Shells run in sterm-daemon and survive app restarts"
            : daemon.StatusMessage ?? "Daemon not connected: shells end with the app");
    }

    private void ApplyWorkspaceFilter()
    {
        var filter = WorkspaceFilterBox.Text?.Trim() ?? "";
        foreach (var item in WorkspaceList.GetRealizedContainers().OfType<ListBoxItem>())
            item.IsVisible = filter.Length == 0 || (item.DataContext is WorkspaceViewModel ws && ws.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
    }

    // ── Toolbar / tabs ──────────────────────────────────────────

    private void OnSplitRight(object? sender, RoutedEventArgs e) => CurrentSurface?.SplitRight();
    private void OnSplitDown(object? sender, RoutedEventArgs e) => CurrentSurface?.SplitDown();
    private void OnEqualize(object? sender, RoutedEventArgs e) => CurrentSurface?.EqualizePanes();
    private void OnZoom(object? sender, RoutedEventArgs e) => CurrentSurface?.ToggleZoom();
    private void OnLayout2Col(object? sender, RoutedEventArgs e) => ApplyLayout(SplitNode.CreateColumns(2));
    private void OnLayoutGrid(object? sender, RoutedEventArgs e) => ApplyLayout(SplitNode.CreateGrid());

    /// <summary>Replaces the tab's layout, keeping existing panes in order and starting new ones.</summary>
    private void ApplyLayout(SplitNode layout)
    {
        var surface = CurrentSurface;
        if (surface == null) return;
        var existing = surface.PaneIds.ToList();
        var leaves = layout.GetLeaves().ToList();
        for (int i = 0; i < leaves.Count && i < existing.Count; i++)
            leaves[i].PaneId = existing[i];
        var cwd = surface.FocusedPaneId is { } f ? surface.GetSession(f)?.WorkingDirectory : null;
        surface.ReplaceLayout(layout, _ => (cwd, null));
    }

    private void OnCloseTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: SurfaceViewModel surface })
            ViewModel.SelectedWorkspace?.CloseSurface(surface);
        e.Handled = true;
    }

    private void OnWorkspaceContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as Control)?.DataContext is not WorkspaceViewModel ws)
            return;
        var rename = new MenuItem { Header = "Rename Workspace" };
        rename.Click += async (_, _) =>
        {
            if (await TextPrompt.ShowAsync(this, "Rename Workspace", "Workspace name:", ws.Name) is { Length: > 0 } name)
                ws.Name = name;
        };
        var close = new MenuItem { Header = "Close Workspace", IsEnabled = ViewModel.Workspaces.Count > 1 };
        close.Click += (_, _) => ViewModel.CloseWorkspace(ws);
        var menu = new ContextMenu { ItemsSource = WorkspaceMenuItems(ws, rename, close) };
        menu.Open(e.Source as Control ?? WorkspaceList);
        e.Handled = true;
    }

    /// <summary>The workspace context menu; feature partials add entries (layout presets, timeline).</summary>
    private List<object> WorkspaceMenuItems(WorkspaceViewModel ws, params MenuItem[] core)
    {
        var items = new List<object>(core);
        ExtendWorkspaceMenu(ws, items);
        return items;
    }

    partial void ExtendWorkspaceMenu(WorkspaceViewModel workspace, List<object> items);

    // ── Keyboard shortcuts ──────────────────────────────────────

    /// <summary>
    /// App shortcuts (same table as the WPF window; Cmd instead of Ctrl on macOS). Runs before the
    /// terminal sees the key; anything not listed falls through to the focused terminal.
    /// </summary>
    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        // macOS: the menu bar already ran this Cmd chord (its key equivalent).
        if (MenuJustRan(e))
        {
            e.Handled = true;
            return;
        }
        // Windows/Linux: Ctrl+letter in a focused terminal is shell input (Ctrl+D, Ctrl+W…), as in WPF.
        if (e.Source is TerminalView && Shortcuts.TerminalKeepsKey(e.Key, e.KeyModifiers, Shortcuts.IsMac))
            return;
        var (primary, shift, alt) = Shortcuts.Split(e.KeyModifiers);
        if (TryFeatureShortcut(e.Key, primary, shift, alt))
        {
            e.Handled = true;
            return;
        }
        // macOS: Ctrl+Tab / Ctrl+Shift+Tab switch tabs too (as in Terminal.app); the primary key is Cmd there.
        if (Shortcuts.IsMac && e.Key == Key.Tab && e.KeyModifiers.HasFlag(KeyModifiers.Control) && !alt)
        {
            if (shift) ViewModel.SelectedWorkspace?.PreviousSurface(); else ViewModel.SelectedWorkspace?.NextSurface();
            e.Handled = true;
            return;
        }
        if (!primary)
            return;
        var ws = ViewModel.SelectedWorkspace;
        var surface = CurrentSurface;
        bool handled = true;
        if (e.Key == Key.Tab)
        {
            if (shift) ws?.PreviousSurface(); else ws?.NextSurface();
        }
        else if (alt)
        {
            switch (e.Key)
            {
                case Key.Right or Key.Down: surface?.FocusNextPane(); break;
                case Key.Left or Key.Up: surface?.FocusPreviousPane(); break;
                default: handled = false; break;
            }
        }
        else if (shift)
        {
            switch (e.Key)
            {
                case Key.W: ViewModel.CloseWorkspace(ws); break;
                case Key.R: _ = RenameWorkspaceAsync(); break;
                case Key.D: surface?.SplitDown(); break;
                case Key.U: ViewModel.JumpToLatestUnread(); break;
                case Key.OemCloseBrackets: ws?.NextSurface(); break;
                case Key.OemOpenBrackets: ws?.PreviousSurface(); break;
                case Key.Z: surface?.ToggleZoom(); break;
                default: handled = false; break;
            }
        }
        else
        {
            switch (e.Key)
            {
                case Key.N: ViewModel.CreateNewWorkspace(); break;
                case Key.B: ViewModel.ToggleSidebar(); break;
                case Key.I: ViewModel.ToggleNotificationPanel(); break;
                case Key.T: ws?.CreateNewSurface(); break;
                case Key.W: surface?.ClosePane(); break;
                case Key.D: surface?.SplitRight(); break;
                case >= Key.D1 and <= Key.D8: ViewModel.SelectWorkspace(e.Key - Key.D1); break;
                case Key.D9: ViewModel.SelectWorkspace(ViewModel.Workspaces.Count - 1); break;
                default: handled = false; break;
            }
        }
        e.Handled = handled;
    }

    /// <summary>Feature partials claim their shortcuts here (palette, search, settings, dashboard…).</summary>
    private bool TryFeatureShortcut(Key key, bool primary, bool shift, bool alt)
    {
        bool handled = false;
        FeatureShortcut(key, primary, shift, alt, ref handled);
        return handled;
    }

    partial void FeatureShortcut(Key key, bool primary, bool shift, bool alt, ref bool handled);

    private async Task RenameWorkspaceAsync()
    {
        if (ViewModel.SelectedWorkspace is { } ws
            && await TextPrompt.ShowAsync(this, "Rename Workspace", "Workspace name:", ws.Name) is { Length: > 0 } name)
            ws.Name = name;
    }

    // ── Placement and close ─────────────────────────────────────

    private void ApplySavedPlacement(SavedWindowState? saved)
    {
        if (saved == null || saved.Width < 200 || saved.Height < 150)
            return;
        Width = saved.Width;
        Height = saved.Height;
        Position = new PixelPoint((int)saved.X, (int)saved.Y);
        WindowStartupLocation = WindowStartupLocation.Manual;
        if (saved.IsMaximized)
            WindowState = global::Avalonia.Controls.WindowState.Maximized;
        RootGrid.ColumnDefinitions[0].Width = ViewModel.SidebarVisible ? new GridLength(ViewModel.SidebarWidth) : new GridLength(0);
    }

    private SavedWindowState CurrentBounds() => new()
    {
        X = Position.X,
        Y = Position.Y,
        Width = Bounds.Width,
        Height = Bounds.Height,
        IsMaximized = WindowState == global::Avalonia.Controls.WindowState.Maximized,
    };

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        StartupLog.Flush();
        var b = CurrentBounds();
        ViewModel.SaveSession(b.X, b.Y, b.Width, b.Height, b.IsMaximized);
        AppServices.IsShuttingDown = true;
        ViewModel.StopPipeServer();
        _statusTimer.Stop();
        // Daemon panes keep running (the next start reattaches them); local shells end with the app.
        foreach (var ws in ViewModel.Workspaces)
            ws.Dispose();
        AppServices.Daemon.Dispose();
    }
}
