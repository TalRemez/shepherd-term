using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>
/// Right-side agent dashboard (port of the WPF panel): header counts and one row per agent pane
/// (status badge, workspace / pane, agent and session, folder and branch, how long, last message).
/// Clicking a row (or Enter/Space on it) jumps to the pane; each row has "Timeline" and "Copy resume
/// command". Status is never color only: the badge has its glyph ("!" / spinner / dot) and the row
/// says the state in words ("Needs you · waiting for 3 min"). Code-only; theme brushes when present.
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
    private readonly List<Control> _rowElements = [];

    public AgentDashboardPanel(AgentDashboardViewModel viewModel)
    {
        ViewModel = viewModel;
        Background = SplitPaneHost.Brush("SidebarBackgroundBrush", Color.FromRgb(0x16, 0x16, 0x1E));
        BorderBrush = SplitPaneHost.Brush("BorderBrush", Color.FromRgb(0x2A, 0x2A, 0x3A));
        BorderThickness = new Thickness(1, 0, 0, 0);
        AutomationProperties.SetName(this, "Agent dashboard");

        var title = new TextBlock { Text = "Agent dashboard", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Fg };
        _header.Foreground = Dim;
        _empty.Foreground = Dim;
        var close = IconButton("✕", "Hide agent dashboard");
        close.Click += (_, _) => CloseRequested?.Invoke();

        var titleGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titles = new StackPanel { Children = { title, _header } };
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
        Child = new DockPanel { LastChildFill = true, Children = { headerBorder, scroll } };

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
    public IReadOnlyList<Control> RowElements => _rowElements;

    public string HeaderText => _header.Text ?? "";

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

    private Control BuildRow(AgentDashboardRow row)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*,Auto") };

        Control status;
        if (row.State == PaneActivity.None)
        {
            status = new TextBlock { Text = "■", Foreground = Dim, FontSize = 10, VerticalAlignment = VerticalAlignment.Top };
            ToolTip.SetTip(status, "No agent running");
            AutomationProperties.SetName(status, "No agent running");
        }
        else
        {
            status = new ActivityBadge { State = row.State, Kind = ActivityBadgeKind.Pane, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        }
        grid.Children.Add(status);

        var text = new StackPanel { Margin = new Thickness(2, 0, 6, 0) };
        text.Children.Add(Line(row.Location, Fg, 12, FontWeight.SemiBold));
        text.Children.Add(Line($"{row.StatusLabel} · {row.DurationText} · {row.AgentText}", Fg, 11));
        if (row.TeamsQuestionPending)
            text.Children.Add(Line("⇗ Teams question pending", SplitPaneHost.Brush("AccentBrush", Color.FromRgb(0x5B, 0x8D, 0xEF)), 11));
        if (row.Details != null)
            text.Children.Add(Line(row.Details, Dim, 10));
        if (row.LastMessage != null)
            text.Children.Add(Line("✉ " + row.LastMessage, Dim, 10, tooltip: row.LastMessage));
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        var timeline = IconButton("≣", "Open timeline");
        timeline.Click += (_, e) =>
        {
            e.Handled = true;
            ViewModel.OpenTimeline(row);
        };
        actions.Children.Add(timeline);
        var command = ViewModel.ResumeCommandFor(row);
        var resume = IconButton("⧉", command != null ? $"Copy resume command: {command}" : "No agent session known");
        resume.IsEnabled = command != null;
        ToolTip.SetShowOnDisabled(resume, true);
        AutomationProperties.SetName(resume, "Copy resume command");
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
            Cursor = new Cursor(StandardCursorType.Hand),
            Focusable = true,
        };
        ToolTip.SetTip(border, "Go to this pane");
        AutomationProperties.SetName(border, $"{row.StatusLabel}: {row.Location}, {row.DurationText}");
        var hover = SplitPaneHost.Brush("SidebarItemHoverBrush", Color.FromRgb(0x22, 0x22, 0x30));
        border.PointerEntered += (_, _) => border.Background = hover;
        border.PointerExited += (_, _) => border.Background = Brushes.Transparent;
        border.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || e.Handled)
                return;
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

    private static TextBlock Line(string text, IBrush foreground, double size, FontWeight? weight = null, string? tooltip = null)
    {
        var block = new TextBlock
        {
            Text = text,
            Foreground = foreground,
            FontSize = size,
            FontWeight = weight ?? FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (tooltip != null)
            ToolTip.SetTip(block, tooltip);
        return block;
    }

    private static Button IconButton(string glyph, string tooltip)
    {
        var button = new Button
        {
            Content = glyph,
            FontSize = 12,
            Padding = new Thickness(5, 2, 5, 2),
            Margin = new Thickness(2, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Dim,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(button, tooltip);
        AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private static IBrush Fg => SplitPaneHost.Brush("ForegroundBrush", Color.FromRgb(0xE4, 0xE4, 0xEF));
    private static IBrush Dim => SplitPaneHost.Brush("ForegroundDimBrush", Color.FromRgb(0x9A, 0x9A, 0xB0));
}
