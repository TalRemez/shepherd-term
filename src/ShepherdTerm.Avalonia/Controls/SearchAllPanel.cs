using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Core.Services.Search;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>
/// "Search all panes" panel (primary+Alt+F; port of the WPF SearchAllPanel): a query box with
/// case/regex toggles over a <see cref="PaneSearchController"/> (debounce, cancellation and the
/// copy-then-search work happen there, off the UI thread), results grouped by workspace and pane
/// with line context. Clicking a result navigates to it. Code-only so it works without the app's
/// theme in UI tests; theme brushes are used when present. Shown in the window's RightPanelHost.
/// </summary>
public sealed class SearchAllPanel : Border
{
    /// <summary>Result rows drawn at most (the controller already caps matches per pane).</summary>
    public const int MaxRenderedHits = 2000;

    private readonly TextBox _query;
    private readonly CheckBox _caseToggle;
    private readonly CheckBox _regexToggle;
    private readonly TextBlock _status;
    private readonly StackPanel _results;
    private readonly Dictionary<string, (StackPanel Panel, TextBlock Header, SearchWorkspaceGroup Group)> _workspaceSections = [];
    private readonly List<Button> _hitButtons = [];
    private readonly List<string> _groupHeaders = [];
    private PaneSearchController? _controller;
    private readonly IBrush _fg, _dim;

    public event Action? CloseRequested;

    public SearchAllPanel()
    {
        Width = 460;
        BorderThickness = new Thickness(1, 0, 0, 0);
        Background = SplitPaneHost.Brush("SidebarBackgroundBrush", Color.FromRgb(0x14, 0x14, 0x1C));
        BorderBrush = SplitPaneHost.Brush("BorderBrush", Color.FromRgb(0x33, 0x33, 0x33));
        _fg = SplitPaneHost.Brush("ForegroundBrush", Color.FromRgb(0xE5, 0xE5, 0xE5));
        _dim = SplitPaneHost.Brush("ForegroundDimBrush", Color.FromRgb(0x9C, 0xA3, 0xAF));

        var title = new TextBlock { Text = "Search all panes", FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = _fg, VerticalAlignment = VerticalAlignment.Center };
        var close = new Button
        {
            Content = "✕",
            FontSize = 11,
            Padding = new Thickness(6, 2),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = _dim,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        ToolTip.SetTip(close, "Close (Esc)");
        AutomationProperties.SetName(close, "Close search all panes");
        close.Click += (_, _) => CloseRequested?.Invoke();
        var header = new Grid { Margin = new Thickness(12, 10, 8, 6), Children = { title, close } };

        _query = new TextBox { FontSize = 13, PlaceholderText = "Search every pane's scrollback", Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(_query, "Search all panes query");
        _query.TextChanged += (_, _) => { if (_controller != null) _controller.Query = _query.Text ?? ""; };
        _query.AddHandler(KeyDownEvent, OnQueryKeyDown, RoutingStrategies.Tunnel);

        _caseToggle = new CheckBox { Content = "Aa", Foreground = _fg, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        ToolTip.SetTip(_caseToggle, "Match case");
        _caseToggle.IsCheckedChanged += (_, _) => { if (_controller != null) _controller.CaseSensitive = _caseToggle.IsChecked == true; };
        _regexToggle = new CheckBox { Content = ".*", Foreground = _fg, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(_regexToggle, "Regular expression");
        _regexToggle.IsCheckedChanged += (_, _) => { if (_controller != null) _controller.UseRegex = _regexToggle.IsChecked == true; };

        var queryRow = new DockPanel { Margin = new Thickness(12, 0, 12, 6), LastChildFill = true };
        DockPanel.SetDock(_regexToggle, Dock.Right);
        DockPanel.SetDock(_caseToggle, Dock.Right);
        queryRow.Children.Add(_regexToggle);
        queryRow.Children.Add(_caseToggle);
        queryRow.Children.Add(_query);

        _status = new TextBlock { Margin = new Thickness(12, 0, 12, 6), FontSize = 11, Foreground = _dim };
        AutomationProperties.SetName(_status, "Search status");

        _results = new StackPanel { Margin = new Thickness(6, 0, 6, 8) };
        var scroller = new ScrollViewer
        {
            Content = _results,
            VerticalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };

        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(queryRow, Dock.Top);
        DockPanel.SetDock(_status, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(queryRow);
        root.Children.Add(_status);
        root.Children.Add(scroller);
        Child = root;
    }

    public TextBox QueryBox => _query;
    public CheckBox CaseToggle => _caseToggle;
    public CheckBox RegexToggle => _regexToggle;
    public string StatusText => _status.Text ?? "";

    /// <summary>Result buttons currently shown, in display order.</summary>
    public IReadOnlyList<Button> HitButtons => _hitButtons;

    /// <summary>Headers currently shown ("Workspace (n)", "Surface › Pane (n)"), in display order.</summary>
    public IReadOnlyList<string> GroupHeaders => _groupHeaders;

    public PaneSearchController? Controller
    {
        get => _controller;
        set
        {
            if (_controller != null)
            {
                _controller.Groups.CollectionChanged -= OnGroupsChanged;
                _controller.ResultAdded -= OnResultAdded;
                _controller.PropertyChanged -= OnControllerPropertyChanged;
            }
            _controller = value;
            ClearResults();
            if (_controller != null)
            {
                _controller.Groups.CollectionChanged += OnGroupsChanged;
                _controller.ResultAdded += OnResultAdded;
                _controller.PropertyChanged += OnControllerPropertyChanged;
                _status.Text = _controller.Status;
                _caseToggle.IsChecked = _controller.CaseSensitive;
                _regexToggle.IsChecked = _controller.UseRegex;
                foreach (var group in _controller.Groups)
                    foreach (var pane in group.Panes)
                        OnResultAdded(pane.Result);
            }
        }
    }

    public void FocusQuery()
    {
        _query.Focus();
        _query.SelectAll();
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PaneSearchController.Status))
            _status.Text = _controller?.Status ?? "";
    }

    private void OnGroupsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
            ClearResults();
    }

    private void ClearResults()
    {
        _results.Children.Clear();
        _workspaceSections.Clear();
        _hitButtons.Clear();
        _groupHeaders.Clear();
    }

    private void OnResultAdded(PaneSearchResult result)
    {
        var target = result.Target;
        if (!_workspaceSections.TryGetValue(target.WorkspaceId, out var section))
        {
            var group = _controller?.Groups.FirstOrDefault(g => g.WorkspaceId == target.WorkspaceId)
                        ?? new SearchWorkspaceGroup { WorkspaceId = target.WorkspaceId, WorkspaceName = target.WorkspaceName };
            var wsHeader = new TextBlock { FontWeight = FontWeight.SemiBold, FontSize = 13, Foreground = _fg, Margin = new Thickness(4, 8, 4, 2) };
            var wsPanel = new StackPanel { Children = { wsHeader } };
            _results.Children.Add(wsPanel);
            section = (wsPanel, wsHeader, group);
            _workspaceSections[target.WorkspaceId] = section;
        }

        var paneGroup = section.Group.Panes.FirstOrDefault(p => ReferenceEquals(p.Result, result))
                        ?? new SearchPaneGroup { Result = result };
        var panePanel = new StackPanel { Margin = new Thickness(10, 2, 0, 4) };
        panePanel.Children.Add(new TextBlock { Text = paneGroup.Header, FontSize = 12, Foreground = _dim, Margin = new Thickness(0, 2, 0, 2) });

        foreach (var hit in result.Hits)
        {
            if (_hitButtons.Count >= MaxRenderedHits)
                break;
            panePanel.Children.Add(MakeHitButton(hit));
        }
        section.Panel.Children.Add(panePanel);
        section.Header.Text = section.Group.Panes.Count > 0
            ? section.Group.Header
            : $"{target.WorkspaceName}  ({result.Hits.Count})";
        RebuildHeaders();
    }

    private void RebuildHeaders()
    {
        _groupHeaders.Clear();
        foreach (var ws in _results.Children.OfType<StackPanel>())
            foreach (var child in ws.Children)
            {
                if (child is TextBlock t)
                    _groupHeaders.Add(t.Text ?? "");
                else if (child is StackPanel pane && pane.Children.FirstOrDefault() is TextBlock p)
                    _groupHeaders.Add(p.Text ?? "");
            }
    }

    private Button MakeHitButton(PaneSearchHit hit)
    {
        var text = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _fg,
        };
        text.Inlines!.Add(new Run($"{hit.LineNumber,6}  ") { Foreground = _dim });
        text.Inlines.Add(new Run(hit.Before));
        // The match: orange background + bold + dark text (not color alone).
        text.Inlines.Add(new Run(hit.Match)
        {
            Background = new SolidColorBrush(Color.FromArgb(0xB4, 0xFB, 0x92, 0x3C)),
            Foreground = Brushes.Black,
            FontWeight = FontWeight.SemiBold,
        });
        text.Inlines.Add(new Run(hit.After));

        var button = new Button
        {
            Content = text,
            Tag = hit,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 1),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(button, "Go to this line");
        AutomationProperties.SetName(button, $"Line {hit.LineNumber}: {hit.Before}{hit.Match}{hit.After}");
        button.Click += (_, _) => _controller?.Navigate(hit);
        button.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                CloseRequested?.Invoke();
                e.Handled = true;
            }
        };
        _hitButtons.Add(button);
        return button;
    }

    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                CloseRequested?.Invoke();
                e.Handled = true;
                break;
            case Key.Enter when _hitButtons.Count > 0:
                _controller?.Navigate((PaneSearchHit)_hitButtons[0].Tag!);
                e.Handled = true;
                break;
            case Key.Down when _hitButtons.Count > 0:
                _hitButtons[0].Focus();
                e.Handled = true;
                break;
        }
    }

    /// <summary>Label for tooltips/menus.</summary>
    public static string ShortcutLabel => Shortcuts.Label("F", alt: true);
}
