using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using ShepherdTerm.Core.Services.Search;

namespace ShepherdTerm.Controls;

/// <summary>
/// "Search all panes" overlay (Ctrl+Alt+F): a query box with case/regex toggles over a
/// <see cref="PaneSearchController"/>, results grouped by workspace and pane with line context.
/// Clicking a result navigates to it. Code-only (like <see cref="ActivityBadge"/>) so it works
/// without the app's theme resources in UI tests; theme brushes are used when present.
/// </summary>
public sealed class SearchAllPanel : UserControl
{
    /// <summary>Result rows drawn at most (the controller already caps matches per pane).</summary>
    public const int MaxRenderedHits = 2000;

    private readonly TextBox _query;
    private readonly CheckBox _caseToggle;
    private readonly CheckBox _regexToggle;
    private readonly TextBlock _status;
    private readonly StackPanel _results;
    private readonly ScrollViewer _scroller;
    private readonly Dictionary<string, (StackPanel Panel, TextBlock Header, SearchWorkspaceGroup Group)> _workspaceSections = [];
    private readonly List<Button> _hitButtons = [];
    private PaneSearchController? _controller;

    public event Action? CloseRequested;

    public SearchAllPanel()
    {
        Width = 640;
        MaxHeight = 560;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, 24, 0, 0);
        Focusable = false;

        var fg = Brush("ForegroundBrush", Color.FromRgb(0xE5, 0xE5, 0xE5));
        var dim = Brush("ForegroundDimBrush", Color.FromRgb(0x9C, 0xA3, 0xAF));

        var title = new TextBlock { Text = "Search all panes", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = fg, VerticalAlignment = VerticalAlignment.Center };
        var close = new Button
        {
            Content = ((char)0xE8BB).ToString(), // Segoe MDL2 "Cancel"
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 11,
            Padding = new Thickness(6, 3, 6, 3),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = dim,
            ToolTip = "Close (Esc)",
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        close.Click += (_, _) => CloseRequested?.Invoke();
        var header = new Grid { Margin = new Thickness(14, 10, 10, 6) };
        header.Children.Add(title);
        header.Children.Add(close);

        _query = new TextBox
        {
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(6, 4, 6, 4),
            FontSize = 13,
            Foreground = fg,
            Background = Brush("InputBackgroundBrush", Color.FromRgb(0x1F, 0x1F, 0x1F)),
            BorderBrush = Brush("BorderBrush", Color.FromRgb(0x33, 0x33, 0x33)),
            CaretBrush = fg,
        };
        AutomationName(_query, "Search all panes query");
        _query.TextChanged += (_, _) => { if (_controller != null) _controller.Query = _query.Text; };
        _query.PreviewKeyDown += OnQueryKeyDown;

        _caseToggle = new CheckBox { Content = "Aa", ToolTip = "Match case", Foreground = fg, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _caseToggle.Click += (_, _) => { if (_controller != null) _controller.CaseSensitive = _caseToggle.IsChecked == true; };
        _regexToggle = new CheckBox { Content = ".*", ToolTip = "Regular expression", Foreground = fg, VerticalAlignment = VerticalAlignment.Center };
        _regexToggle.Click += (_, _) => { if (_controller != null) _controller.UseRegex = _regexToggle.IsChecked == true; };

        var queryRow = new DockPanel { Margin = new Thickness(14, 0, 14, 6), LastChildFill = true };
        DockPanel.SetDock(_regexToggle, Dock.Right);
        DockPanel.SetDock(_caseToggle, Dock.Right);
        queryRow.Children.Add(_regexToggle);
        queryRow.Children.Add(_caseToggle);
        queryRow.Children.Add(_query);

        _status = new TextBlock { Margin = new Thickness(14, 0, 14, 6), FontSize = 11, Foreground = dim };
        AutomationName(_status, "Search status");

        _results = new StackPanel { Margin = new Thickness(8, 0, 8, 8) };
        _scroller = new ScrollViewer
        {
            Content = _results,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 440,
        };

        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(queryRow, Dock.Top);
        DockPanel.SetDock(_status, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(queryRow);
        root.Children.Add(_status);
        root.Children.Add(_scroller);

        Content = new Border
        {
            Background = Brush("OverlayBackgroundBrush", Color.FromArgb(0xF2, 0x14, 0x14, 0x14)),
            BorderBrush = Brush("BorderBrush", Color.FromRgb(0x33, 0x33, 0x33)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = root,
        };
    }

    /// <summary>The query box (focused when the panel opens).</summary>
    public TextBox QueryBox => _query;
    public CheckBox CaseToggle => _caseToggle;
    public CheckBox RegexToggle => _regexToggle;
    public string StatusText => _status.Text;

    /// <summary>Result buttons currently shown, in display order.</summary>
    public IReadOnlyList<Button> HitButtons => _hitButtons;

    /// <summary>Headers currently shown ("Workspace (n)", "Surface › Pane (n)"), in display order.</summary>
    public IEnumerable<string> GroupHeaders =>
        _results.Children.OfType<StackPanel>().SelectMany(ws => ws.Children.OfType<FrameworkElement>())
            .SelectMany(e => e is StackPanel pane ? pane.Children.OfType<TextBlock>() : e is TextBlock t ? [t] : [])
            .Select(t => t.Text);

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
        Keyboard.Focus(_query);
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
    }

    private void OnResultAdded(PaneSearchResult result)
    {
        var target = result.Target;
        var fg = Brush("ForegroundBrush", Color.FromRgb(0xE5, 0xE5, 0xE5));
        var dim = Brush("ForegroundDimBrush", Color.FromRgb(0x9C, 0xA3, 0xAF));

        if (!_workspaceSections.TryGetValue(target.WorkspaceId, out var section))
        {
            var group = _controller?.Groups.FirstOrDefault(g => g.WorkspaceId == target.WorkspaceId)
                        ?? new SearchWorkspaceGroup { WorkspaceId = target.WorkspaceId, WorkspaceName = target.WorkspaceName };
            var wsHeader = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = fg, Margin = new Thickness(4, 8, 4, 2) };
            var wsPanel = new StackPanel();
            wsPanel.Children.Add(wsHeader);
            _results.Children.Add(wsPanel);
            section = (wsPanel, wsHeader, group);
            _workspaceSections[target.WorkspaceId] = section;
        }

        var paneGroup = section.Group.Panes.FirstOrDefault(p => ReferenceEquals(p.Result, result))
                        ?? new SearchPaneGroup { Result = result };
        var panePanel = new StackPanel { Margin = new Thickness(10, 2, 0, 4) };
        panePanel.Children.Add(new TextBlock { Text = paneGroup.Header, FontSize = 12, Foreground = dim, Margin = new Thickness(0, 2, 0, 2) });

        foreach (var hit in result.Hits)
        {
            if (_hitButtons.Count >= MaxRenderedHits)
                break;
            panePanel.Children.Add(MakeHitButton(hit, fg, dim));
        }
        section.Panel.Children.Add(panePanel);
        section.Header.Text = section.Group.Panes.Count > 0
            ? section.Group.Header
            : $"{target.WorkspaceName}  ({result.Hits.Count})";
    }

    private Button MakeHitButton(PaneSearchHit hit, Brush fg, Brush dim)
    {
        var text = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = fg,
        };
        text.Inlines.Add(new Run($"{hit.LineNumber,6}  ") { Foreground = dim });
        text.Inlines.Add(new Run(hit.Before));
        text.Inlines.Add(new Run(hit.Match)
        {
            Background = new SolidColorBrush(Color.FromArgb(0xB4, 0xFB, 0x92, 0x3C)),
            Foreground = Brushes.Black,
            FontWeight = FontWeights.SemiBold,
        });
        text.Inlines.Add(new Run(hit.After));

        var button = new Button
        {
            Content = text,
            Tag = hit,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 1, 4, 1),
            Cursor = Cursors.Hand,
            ToolTip = "Go to this line",
        };
        AutomationName(button, $"Line {hit.LineNumber}: {hit.Before}{hit.Match}{hit.After}");
        button.Click += (_, _) => _controller?.Navigate(hit);
        _hitButtons.Add(button);
        return button;
    }

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                CloseRequested?.Invoke();
                e.Handled = true;
                break;
            case Key.Enter when _hitButtons.Count > 0:
                _controller?.Navigate((PaneSearchHit)_hitButtons[0].Tag);
                e.Handled = true;
                break;
            case Key.Down when _hitButtons.Count > 0:
                _hitButtons[0].Focus();
                e.Handled = true;
                break;
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape)
        {
            CloseRequested?.Invoke();
            e.Handled = true;
        }
    }

    private Brush Brush(string key, Color fallback) =>
        TryFindResource(key) as Brush ?? Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private static void AutomationName(DependencyObject element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);
}
