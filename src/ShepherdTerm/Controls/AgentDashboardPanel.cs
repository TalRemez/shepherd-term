using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ShepherdTerm.Core.Services;
using ShepherdTerm.ViewModels;

namespace ShepherdTerm.Controls;

/// <summary>
/// Right-side agent dashboard: header counts and one row per agent pane (status badge, workspace /
/// pane, agent and session, folder and branch, how long, last message, pending Teams question).
/// Clicking a row (or Enter on it) jumps to the pane; each row has "Timeline" and "Copy resume
/// command". Code-only so it renders without the app's theme resources (UI tests); theme brushes
/// are used when present.
/// </summary>
public sealed class AgentDashboardPanel : Border
{
    private readonly StackPanel _rows = new();
    private readonly TextBlock _header = new() { FontSize = 11, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _empty = new()
    {
        FontSize = 11,
        Margin = new Thickness(12),
        TextWrapping = TextWrapping.Wrap,
        Text = "No agent panes yet. Panes running Claude Code or Codex show up here.",
    };
    private readonly List<FrameworkElement> _rowElements = [];

    public AgentDashboardPanel(AgentDashboardViewModel viewModel)
    {
        ViewModel = viewModel;
        Background = Theme("SidebarBackgroundBrush", Color.FromRgb(0x16, 0x16, 0x1E));
        BorderBrush = Theme("BorderBrush", Color.FromRgb(0x2A, 0x2A, 0x3A));
        BorderThickness = new Thickness(1, 0, 0, 0);
        AutomationProperties.SetName(this, "Agent dashboard");

        var title = new TextBlock { Text = "Agent dashboard", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Fg };
        _header.Foreground = Dim;
        _empty.Foreground = Dim;
        var close = IconButton("\uE711", "Hide agent dashboard");
        close.Click += (_, _) => CloseRequested?.Invoke();

        var titleGrid = new Grid();
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel();
        titles.Children.Add(title);
        titles.Children.Add(_header);
        titleGrid.Children.Add(titles);
        Grid.SetColumn(close, 1);
        titleGrid.Children.Add(close);

        var headerBorder = new Border
        {
            Child = titleGrid,
            Padding = new Thickness(10, 8, 10, 8),
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        DockPanel.SetDock(headerBorder, Dock.Top);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _rows,
        };
        var dock = new DockPanel { LastChildFill = true };
        dock.Children.Add(headerBorder);
        dock.Children.Add(scroll);
        Child = dock;

        viewModel.Rows.CollectionChanged += OnRowsChanged;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AgentDashboardViewModel.HeaderText))
                UpdateHeader();
        };
        UpdateHeader();
        Rebuild();
    }

    public AgentDashboardViewModel ViewModel { get; }

    /// <summary>The close (X) button was clicked.</summary>
    public event Action? CloseRequested;

    /// <summary>One element per row, in display order (Tag = <see cref="AgentDashboardRow"/>). For tests.</summary>
    public IReadOnlyList<FrameworkElement> RowElements => _rowElements;

    public string HeaderText => _header.Text;

    private void UpdateHeader()
    {
        _header.Text = ViewModel.HeaderText;
        AutomationProperties.SetName(_header, ViewModel.HeaderText);
    }

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Refresh replaces the whole list in one go; rebuild once, after the last Add.
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex != ViewModel.Rows.Count - 1)
            return;
        Rebuild();
    }

    private void Rebuild()
    {
        _rows.Children.Clear();
        _rowElements.Clear();
        if (ViewModel.Rows.Count == 0)
        {
            _rows.Children.Add(_empty);
            return;
        }
        foreach (var row in ViewModel.Rows)
        {
            var element = BuildRow(row);
            _rowElements.Add(element);
            _rows.Children.Add(element);
        }
    }

    private FrameworkElement BuildRow(AgentDashboardRow row)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement status = row.State == PaneActivity.None
            ? new TextBlock { Text = "■", Foreground = Dim, FontSize = 10, VerticalAlignment = VerticalAlignment.Top, ToolTip = "No agent running" }
            : new ActivityBadge { State = row.State, Kind = ActivityBadgeKind.Pane, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        grid.Children.Add(status);

        var text = new StackPanel { Margin = new Thickness(2, 0, 6, 0) };
        text.Children.Add(Line(row.Location, Fg, 12, FontWeights.SemiBold));
        var meta = $"{row.StatusLabel} · {row.DurationText} · {row.AgentText}";
        text.Children.Add(Line(meta, Fg, 11));
        if (row.TeamsQuestionPending)
            text.Children.Add(Line("⇗ Teams question pending", Theme("AccentBrush", Color.FromRgb(0x5B, 0x8D, 0xEF)), 11));
        if (row.Details != null)
            text.Children.Add(Line(row.Details, Dim, 10));
        if (row.LastMessage != null)
            text.Children.Add(Line("✉ " + row.LastMessage, Dim, 10, tooltip: row.LastMessage));
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        var timeline = IconButton("\uE81C", "Open timeline");
        timeline.Click += (_, e) =>
        {
            e.Handled = true;
            ViewModel.OpenTimeline(row);
        };
        actions.Children.Add(timeline);
        var resume = IconButton("\uE8C8", "Copy resume command");
        var command = ViewModel.ResumeCommandFor(row);
        resume.IsEnabled = command != null;
        resume.ToolTip = command != null ? $"Copy resume command: {command}" : "No agent session known";
        ToolTipService.SetShowOnDisabled(resume, true);
        resume.Click += (_, e) =>
        {
            e.Handled = true;
            ViewModel.CopyResumeCommand(row);
        };
        actions.Children.Add(resume);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        var border = new Border
        {
            Child = grid,
            Tag = row,
            Padding = new Thickness(10, 6, 8, 6),
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Focusable = true,
            ToolTip = "Go to this pane",
        };
        AutomationProperties.SetName(border, $"{row.StatusLabel}: {row.Location}, {row.DurationText}");
        var hover = Theme("SidebarItemHoverBrush", Color.FromRgb(0x22, 0x22, 0x30));
        border.MouseEnter += (_, _) => border.Background = hover;
        border.MouseLeave += (_, _) => border.Background = Brushes.Transparent;
        border.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ViewModel.Activate(row);
        };
        border.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space)
            {
                e.Handled = true;
                ViewModel.Activate(row);
            }
        };
        return border;
    }

    private static TextBlock Line(string text, Brush foreground, double size, FontWeight? weight = null, string? tooltip = null) => new()
    {
        Text = text,
        Foreground = foreground,
        FontSize = size,
        FontWeight = weight ?? FontWeights.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis,
        ToolTip = tooltip,
    };

    private Button IconButton(string glyph, string tooltip)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 11 },
            ToolTip = tooltip,
            Padding = new Thickness(5, 3, 5, 3),
            Margin = new Thickness(2, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Dim,
            Cursor = Cursors.Hand,
        };
        if (TryFindResource("IconButton") is Style style)
            button.Style = style;
        AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private Brush Fg => Theme("ForegroundBrush", Color.FromRgb(0xE4, 0xE4, 0xEF));
    private Brush Dim => Theme("ForegroundDimBrush", Color.FromRgb(0x9A, 0x9A, 0xB0));

    private Brush Theme(string key, Color fallback) =>
        TryFindResource(key) as Brush ?? Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);
}
