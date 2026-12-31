using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>
/// Renders a tab's <see cref="SplitNode"/> tree as nested grids with splitters; each leaf is a
/// pane (header with focus mark, title, agent status badge, close button + the terminal).
/// Port of the WPF SplitPaneContainer. Terminal views are cached per tab, so switching tabs
/// reattaches the existing views instead of creating new ones; dragging a splitter writes the
/// ratio back to the model (saved with the layout).
/// </summary>
public sealed class SplitPaneHost : ContentControl
{
    private SurfaceViewModel? _surface;
    private readonly Dictionary<SurfaceViewModel, Dictionary<string, PaneView>> _cache = [];
    private readonly Dictionary<string, PaneActivityChrome> _chrome = [];

    /// <summary>Find (Ctrl+Shift+F) from a pane's context menu.</summary>
    public event Action? SearchRequested;

    /// <summary>A pane's local input (the window routes it to the activity/dashboard hubs).</summary>
    public event Action<string>? LocalInput;

    public SurfaceViewModel? Surface
    {
        get => _surface;
        set
        {
            if (ReferenceEquals(_surface, value)) return;
            if (_surface != null)
            {
                _surface.PropertyChanged -= OnSurfacePropertyChanged;
                _surface.PaneActivityChanged -= OnPaneActivityChanged;
            }
            _surface = value;
            if (_surface != null)
            {
                _surface.PropertyChanged += OnSurfacePropertyChanged;
                _surface.PaneActivityChanged += OnPaneActivityChanged;
            }
            Rebuild();
        }
    }

    public SplitPaneHost()
    {
        ActivityVisualSettings.Changed += RefreshActivityChrome;
        PaneHeaderSettings.Changed += RefreshHeaderStyles;
        AgentQuickKeysHub.PaneChanged += OnQuickKeysChanged;
    }

    /// <summary>Re-applies the pane header colors to every cached pane (settings changed, no rebuild).</summary>
    public void RefreshHeaderStyles()
    {
        foreach (var pane in _cache.Values.SelectMany(d => d.Values))
            pane.ApplyHeaderColors();
    }

    /// <summary>The header background and title brushes of a pane of the current tab (tests).</summary>
    internal (IBrush? Background, IBrush? Title)? HeaderBrushesFor(string paneId) =>
        _surface != null && _cache.TryGetValue(_surface, out var panes) && panes.TryGetValue(paneId, out var pane) ? pane.HeaderBrushes : null;

    /// <summary>A pane's agent or the quick-key settings changed (empty id = all panes). UI thread.</summary>
    private void OnQuickKeysChanged(string paneId)
    {
        if (_surface == null || !_cache.TryGetValue(_surface, out var panes))
            return;
        if (paneId.Length == 0)
        {
            foreach (var pane in panes.Values)
                pane.UpdateQuickKeys();
        }
        else if (panes.TryGetValue(paneId, out var pane))
        {
            pane.UpdateQuickKeys();
        }
    }

    /// <summary>The quick-key bar of a pane of the current tab (tests).</summary>
    internal AgentQuickKeyBar? QuickKeyBarFor(string paneId) =>
        _surface != null && _cache.TryGetValue(_surface, out var panes) && panes.TryGetValue(paneId, out var pane) ? pane.QuickKeys : null;

    /// <summary>The terminal view of a pane of the current tab (null when not shown).</summary>
    public TerminalView? TerminalFor(string paneId) =>
        _surface != null && _cache.TryGetValue(_surface, out var panes) && panes.TryGetValue(paneId, out var pane) ? pane.Terminal : null;

    /// <summary>All terminal views of every cached tab (settings changes).</summary>
    public IEnumerable<TerminalView> AllTerminals => _cache.Values.SelectMany(d => d.Values).Select(p => p.Terminal);

    /// <summary>Drops cached views of tabs that no longer exist.</summary>
    public void Forget(SurfaceViewModel surface) => _cache.Remove(surface);

    private void OnSurfacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SurfaceViewModel.RootNode) or nameof(SurfaceViewModel.IsZoomed))
            Dispatcher.UIThread.Post(Rebuild);
        else if (e.PropertyName is nameof(SurfaceViewModel.FocusedPaneId))
            Dispatcher.UIThread.Post(UpdateFocus);
    }

    private void OnPaneActivityChanged(string paneId, PaneActivityInfo info)
    {
        if (_chrome.TryGetValue(paneId, out var chrome))
            chrome.Apply(info.State, info.Acknowledged);
    }

    private void RefreshActivityChrome()
    {
        foreach (var chrome in _chrome.Values)
            chrome.Refresh();
    }

    private void UpdateFocus()
    {
        if (_surface == null) return;
        if (_surface.IsZoomed)
        {
            Rebuild();
            return;
        }
        if (!_cache.TryGetValue(_surface, out var panes)) return;
        foreach (var (paneId, pane) in panes)
            pane.SetFocused(paneId == _surface.FocusedPaneId);
        if (_surface.FocusedPaneId is { } focused && panes.TryGetValue(focused, out var target) && !target.Terminal.IsFocused)
            target.Terminal.Focus();
    }

    private void Rebuild()
    {
        foreach (var chrome in _chrome.Values)
            chrome.Detach();
        _chrome.Clear();
        if (_surface == null)
        {
            Content = null;
            return;
        }
        // Detach cached panes from their old parents before reusing them.
        if (_cache.TryGetValue(_surface, out var cached))
            foreach (var pane in cached.Values)
                pane.Detach();

        if (_surface.IsZoomed && _surface.FocusedPaneId != null && _surface.RootNode.FindNode(_surface.FocusedPaneId) is { } zoomed)
            Content = BuildLeaf(zoomed);
        else
            Content = BuildNode(_surface.RootNode);

        // Drop views of panes that were closed.
        if (_cache.TryGetValue(_surface, out var panes))
        {
            var live = _surface.PaneIds.ToHashSet();
            foreach (var gone in panes.Keys.Where(k => !live.Contains(k)).ToList())
                panes.Remove(gone);
        }
        Dispatcher.UIThread.Post(UpdateFocus, DispatcherPriority.Background);
    }

    private Control BuildNode(SplitNode node) => node.IsLeaf ? BuildLeaf(node) : BuildSplit(node);

    private Control BuildLeaf(SplitNode node)
    {
        if (node.PaneId == null || _surface == null)
            return new Border();
        var paneId = node.PaneId;
        var surface = _surface;
        if (!_cache.TryGetValue(surface, out var panes))
            _cache[surface] = panes = [];
        if (!panes.TryGetValue(paneId, out var pane))
        {
            pane = new PaneView(this, surface, paneId);
            panes[paneId] = pane;
        }
        pane.Refresh();
        _chrome[paneId] = pane.Chrome;
        var activity = surface.GetPaneActivity(paneId);
        pane.Chrome.Apply(activity.State, activity.Acknowledged);
        return pane;
    }

    private Control BuildSplit(SplitNode node)
    {
        var grid = new Grid();
        bool vertical = node.Direction == SplitDirection.Vertical; // left | right
        var first = node.First != null ? BuildNode(node.First) : new Border();
        var second = node.Second != null ? BuildNode(node.Second) : new Border();
        var splitter = new GridSplitter
        {
            Background = Brush("DividerBrush", Color.FromRgb(0x2E, 0x2E, 0x42)),
            ResizeDirection = vertical ? GridResizeDirection.Columns : GridResizeDirection.Rows,
        };
        if (vertical)
        {
            grid.ColumnDefinitions = new ColumnDefinitions($"{node.SplitRatio.ToString(System.Globalization.CultureInfo.InvariantCulture)}*,4,{(1 - node.SplitRatio).ToString(System.Globalization.CultureInfo.InvariantCulture)}*");
            Grid.SetColumn(first, 0);
            Grid.SetColumn(splitter, 1);
            Grid.SetColumn(second, 2);
            splitter.Width = 4;
        }
        else
        {
            grid.RowDefinitions = new RowDefinitions($"{node.SplitRatio.ToString(System.Globalization.CultureInfo.InvariantCulture)}*,4,{(1 - node.SplitRatio).ToString(System.Globalization.CultureInfo.InvariantCulture)}*");
            Grid.SetRow(first, 0);
            Grid.SetRow(splitter, 1);
            Grid.SetRow(second, 2);
            splitter.Height = 4;
        }
        // Keep the model's ratio in sync with drags (the layout is saved with it).
        splitter.DragCompleted += (_, _) =>
        {
            double a = vertical ? grid.ColumnDefinitions[0].ActualWidth : grid.RowDefinitions[0].ActualHeight;
            double b = vertical ? grid.ColumnDefinitions[2].ActualWidth : grid.RowDefinitions[2].ActualHeight;
            if (a + b > 0)
            {
                node.SplitRatio = Math.Clamp(a / (a + b), SplitNode.MinSplitRatio, SplitNode.MaxSplitRatio);
                (TopLevel.GetTopLevel(this)?.DataContext as MainViewModel)?.RequestAutoSave();
            }
        };
        grid.Children.Add(first);
        grid.Children.Add(splitter);
        grid.Children.Add(second);
        return grid;
    }

    internal static IBrush Brush(string key, Color fallback) =>
        Application.Current?.TryGetResource(key, null, out var value) == true && value is IBrush b ? b : new SolidColorBrush(fallback);

    internal void RaiseSearchRequested() => SearchRequested?.Invoke();
    internal void RaiseLocalInput(string paneId) => LocalInput?.Invoke(paneId);

    /// <summary>One pane: frame border, header (focus mark, title, status badge, close) and the terminal.</summary>
    private sealed class PaneView : Border
    {
        private readonly SplitPaneHost _host;
        private readonly SurfaceViewModel _surface;
        private readonly string _paneId;
        private readonly Border _header;
        private readonly Border _focusMark;
        private readonly TextBlock _title;
        private readonly IBrush _frameDefault;
        private readonly PaneHeaderStyle _headerStyle;

        public TerminalView Terminal { get; } = new();
        public PaneActivityChrome Chrome { get; }
        /// <summary>Agent quick keys: docked below the terminal, so the grid (and the PTY) shrinks by the bar.</summary>
        public AgentQuickKeyBar QuickKeys { get; } = new();

        public PaneView(SplitPaneHost host, SurfaceViewModel surface, string paneId)
        {
            _host = host;
            _surface = surface;
            _paneId = paneId;
            _frameDefault = Brush("BorderBrush", Color.FromRgb(0x2A, 0x2A, 0x3C));
            BorderThickness = new Thickness(1);
            BorderBrush = _frameDefault;

            _focusMark = new Border { Width = 3, Height = 12, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            _title = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("ForegroundBrush", Colors.White) };
            var badge = new ActivityBadge { Kind = ActivityBadgeKind.Pane, Margin = new Thickness(6, 0, 4, 0) };
            var close = new Button
            {
                Content = "✕",
                FontSize = 10,
                Width = 18,
                Height = 18,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = Brush("ForegroundDimBrush", Colors.Gray),
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(close, "Close pane");
            close.Click += (_, _) => _surface.ClosePane(_paneId);

            var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
            Grid.SetColumn(_focusMark, 0);
            Grid.SetColumn(_title, 1);
            Grid.SetColumn(badge, 2);
            Grid.SetColumn(close, 3);
            headerGrid.Children.Add(_focusMark);
            headerGrid.Children.Add(_title);
            headerGrid.Children.Add(badge);
            headerGrid.Children.Add(close);
            _header = new Border
            {
                Height = 22,
                Padding = new Thickness(8, 2, 8, 2),
                Background = Brush("SidebarItemHoverBrush", Color.FromRgb(0x1A, 0x1A, 0x2E)),
                Child = headerGrid,
            };
            _header.ContextMenu = BuildHeaderMenu();
            DockPanel.SetDock(_header, Dock.Top);
            DockPanel.SetDock(QuickKeys, Dock.Bottom);
            QuickKeys.Target = Terminal;
            var dock = new DockPanel { LastChildFill = true, Children = { _header, QuickKeys, Terminal } };
            dock.SizeChanged += (_, e) => QuickKeys.SetHostSize(e.NewSize);
            Child = dock;
            Chrome = new PaneActivityChrome(_header, this, badge, _frameDefault);
            _headerStyle = new PaneHeaderStyle(_header, _title, close);
            ApplyHeaderColors();

            Terminal.GotFocus += (_, _) => _surface.FocusPane(_paneId);
            Terminal.UserInputWritten += () => _host.RaiseLocalInput(_paneId);
            Terminal.CommandSubmitted += command => _surface.RegisterCommandSubmission(_paneId, command);
            Terminal.CommandInterceptRequested += command => _surface.TryHandlePaneCommand(_paneId, command);
            Terminal.SplitRequested += dir =>
            {
                _surface.FocusPane(_paneId);
                _surface.SplitFocused(dir);
            };
            Terminal.ZoomRequested += () => _surface.ToggleZoom();
            Terminal.ClosePaneRequested += () => _surface.ClosePane(_paneId);
            Terminal.ClearRequested += () => _surface.CapturePaneTranscript(_paneId, "clear-terminal");
            Terminal.SearchRequested += _host.RaiseSearchRequested;
            Terminal.QuickKeysToggleRequested += () => AgentQuickKeysHub.Toggle(_paneId);
            AddHandler(PointerPressedEvent, (_, _) => _surface.FocusPane(_paneId), global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }

        private ContextMenu BuildHeaderMenu()
        {
            var rename = new MenuItem { Header = "Rename Pane" };
            rename.Click += async (_, _) =>
            {
                var current = _surface.GetPaneTitle(_paneId, _surface.GetSession(_paneId)?.Title);
                if (TopLevel.GetTopLevel(this) is Window owner
                    && await Views.TextPrompt.ShowAsync(owner, "Rename Pane", "Set a custom name for this pane.", current) is { Length: > 0 } name)
                    _surface.SetPaneCustomName(_paneId, name);
            };
            var reset = new MenuItem { Header = "Reset Pane Name" };
            reset.Click += (_, _) => _surface.SetPaneCustomName(_paneId, "");
            return new ContextMenu { ItemsSource = new object[] { rename, reset, new Separator(), AgentDashboardHub.CreateTimelineMenuItem(_paneId) } };
        }

        public void Refresh()
        {
            var session = _surface.GetSession(_paneId);
            if (session != null && !ReferenceEquals(Terminal.Session, session))
                Terminal.AttachSession(session);
            _title.Text = _surface.GetPaneTitle(_paneId, session?.Title);
            Terminal.IsSurfaceZoomed = _surface.IsZoomed;
            SetFocused(_paneId == _surface.FocusedPaneId);
            UpdateQuickKeys();
        }

        /// <summary>Header background/title colors (Settings → Appearance → Pane header), also the sticky command header.</summary>
        public void ApplyHeaderColors()
        {
            var colors = PaneHeaderSettings.Current;
            _headerStyle.Apply(colors);
            Terminal.StickyHeaderColors = colors;
        }

        public (IBrush? Background, IBrush? Title) HeaderBrushes => (_header.Background, _title.Foreground);

        public void UpdateQuickKeys()
        {
            QuickKeys.RefreshColors();
            QuickKeys.SetKeys(AgentQuickKeysHub.ButtonsFor(_paneId), AgentQuickKeysHub.AgentLabel(_paneId));
            Terminal.QuickKeysMenuChecked = AgentQuickKeysHub.MenuState(_paneId);
        }

        public void SetFocused(bool focused)
        {
            _focusMark.Background = focused ? Brush("AccentBrush", Color.FromRgb(0x81, 0x8C, 0xF8)) : Brush("DividerBrush", Color.FromRgb(0x2E, 0x2E, 0x42));
            if (Chrome.Badge.State == PaneActivity.None)
                BorderBrush = focused ? new SolidColorBrush(Color.FromArgb(153, 0x81, 0x8C, 0xF8)) : _frameDefault;
        }

        public void Detach()
        {
            if (Parent is Panel panel)
                panel.Children.Remove(this);
            else if (Parent is ContentControl cc && ReferenceEquals(cc.Content, this))
                cc.Content = null;
            else if (Parent is Decorator d && ReferenceEquals(d.Child, this))
                d.Child = null;
        }
    }
}
