using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Avalonia.Terminal;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>
/// In-pane search bar (primary+Shift+F, or the terminal context menu "Search"): query box, match
/// count, case/regex toggles, previous/next, close. Code-only so it renders without the app's
/// theme in tests (theme brushes are used when present). Shown in the window's OverlayHost over
/// the top-right of the terminal area; the search itself runs in <c>MainWindow.Search.cs</c>.
/// Enter / F3 go to the previous (older) match, Shift+Enter / Shift+F3 to the next one, Esc closes.
/// </summary>
public sealed class SearchBar : Border
{
    private readonly TextBox _query;
    private readonly TextBlock _count;
    private readonly ToggleButton _case;
    private readonly ToggleButton _regex;

    public event Action? QueryChanged;
    /// <summary>Older match (up).</summary>
    public event Action? PreviousRequested;
    /// <summary>Newer match (down).</summary>
    public event Action? NextRequested;
    public event Action? CloseRequested;

    public SearchBar()
    {
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, 8, 16, 0);
        Padding = new Thickness(6, 4);
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        Background = SplitPaneHost.Brush("OverlayBackgroundBrush", Color.FromArgb(0xF2, 0x14, 0x14, 0x20));
        BorderBrush = SplitPaneHost.Brush("BorderBrush", Color.FromRgb(0x33, 0x33, 0x44));
        IsVisible = false;

        var fg = SplitPaneHost.Brush("ForegroundBrush", Color.FromRgb(0xE5, 0xE5, 0xE5));
        var dim = SplitPaneHost.Brush("ForegroundDimBrush", Color.FromRgb(0x9C, 0xA3, 0xAF));

        _query = new TextBox
        {
            Width = 220,
            FontSize = 12,
            PlaceholderText = "Find in pane",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(_query, "Search in pane");
        _query.TextChanged += (_, _) => QueryChanged?.Invoke();
        _query.AddHandler(KeyDownEvent, OnQueryKeyDown, global::Avalonia.Interactivity.RoutingStrategies.Tunnel);

        _count = new TextBlock { FontSize = 11, Foreground = dim, MinWidth = 64, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };
        AutomationProperties.SetName(_count, "Match count");

        _case = Toggle("Aa", "Match case");
        _regex = Toggle(".*", "Regular expression");
        _case.IsCheckedChanged += (_, _) => QueryChanged?.Invoke();
        _regex.IsCheckedChanged += (_, _) => QueryChanged?.Invoke();

        var up = Small("↑", $"Previous match (Enter)", fg);
        up.Click += (_, _) => PreviousRequested?.Invoke();
        var down = Small("↓", "Next match (Shift+Enter)", fg);
        down.Click += (_, _) => NextRequested?.Invoke();
        var close = Small("✕", "Close (Esc)", dim);
        close.Click += (_, _) => CloseRequested?.Invoke();

        Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children = { _query, _count, _case, _regex, up, down, close },
        };
        ToolTip.SetTip(this, $"Search the focused pane ({Shortcuts.Label("F", shift: true)})");
    }

    private static ToggleButton Toggle(string text, string tip)
    {
        var t = new ToggleButton { Content = text, FontSize = 11, Padding = new Thickness(6, 2), MinWidth = 0, Focusable = false };
        ToolTip.SetTip(t, tip);
        AutomationProperties.SetName(t, tip);
        return t;
    }

    private static Button Small(string text, string tip, IBrush fg)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 12,
            Padding = new Thickness(6, 2),
            MinWidth = 0,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = fg,
            Focusable = false,
        };
        ToolTip.SetTip(b, tip);
        AutomationProperties.SetName(b, tip);
        return b;
    }

    public TextBox QueryBox => _query;
    public string Query
    {
        get => _query.Text ?? "";
        set => _query.Text = value;
    }
    public bool CaseSensitive
    {
        get => _case.IsChecked == true;
        set => _case.IsChecked = value;
    }
    public bool UseRegex
    {
        get => _regex.IsChecked == true;
        set => _regex.IsChecked = value;
    }
    public string CountText => _count.Text ?? "";

    /// <summary>"3/17", "No results", an error, or "".</summary>
    public void SetStatus(string text) => _count.Text = text;

    public void FocusQuery()
    {
        _query.Focus();
        _query.SelectAll();
    }

    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        switch (e.Key)
        {
            case Key.Escape:
                CloseRequested?.Invoke();
                e.Handled = true;
                break;
            case Key.Enter or Key.F3:
                if (shift) NextRequested?.Invoke(); else PreviousRequested?.Invoke();
                e.Handled = true;
                break;
        }
    }
}
