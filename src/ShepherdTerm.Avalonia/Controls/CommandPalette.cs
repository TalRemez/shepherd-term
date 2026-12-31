using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ShepherdTerm.Avalonia.ViewModels;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>
/// Where palette entries come from: features register a source (a function evaluated each time the
/// palette opens or <c>sterm palette list/run</c> asks), so entries reflect the current state.
/// The first entry with a given label wins (labels are what <c>sterm palette run</c> matches).
/// </summary>
public sealed class PaletteRegistry
{
    private readonly List<Func<IEnumerable<PaletteEntry>>> _sources = [];

    public void Add(Func<IEnumerable<PaletteEntry>> source) => _sources.Add(source);

    public IReadOnlyList<PaletteEntry> Build()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<PaletteEntry>();
        foreach (var source in _sources)
        {
            IEnumerable<PaletteEntry> entries;
            try
            {
                entries = source().ToList();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                // One feature failing to list its entries must not take the palette down.
                AppServices.Log($"[Palette] source failed: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            foreach (var entry in entries)
            {
                if (!string.IsNullOrWhiteSpace(entry.Label) && seen.Add(entry.Label))
                    items.Add(entry);
            }
        }
        return items;
    }
}

/// <summary>
/// The command palette overlay (port of the WPF CommandPalette): a search box over a list of
/// entries, fuzzy filtered as you type (<see cref="Filter"/>), Up/Down/PageUp/PageDown to move,
/// Enter or a click to run, Esc to close. Code-only; lives in the main window's <c>OverlayHost</c>.
/// </summary>
public sealed class CommandPalette : Border
{
    public const int MaxResults = 50;

    private readonly TextBox _search;
    private readonly ListBox _results;
    private readonly TextBlock _empty;
    private IReadOnlyList<PaletteEntry> _all = [];
    private List<PaletteEntry> _filtered = [];

    /// <summary>Raised after the palette hid (run or cancelled), so the window can refocus the terminal.</summary>
    public event Action? Closed;

    public CommandPalette()
    {
        IsVisible = false;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, 40, 0, 0);
        Width = 580;
        MaxHeight = 460;
        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(0, 0, 0, 6);
        // Opaque: terminal text showing through the list made entries hard to read.
        Background = Brush("SurfaceBrush", Color.FromRgb(0x14, 0x14, 0x20));
        BorderBrush = Brush("BorderBrush", Color.FromRgb(0x2A, 0x2A, 0x3C));
        BoxShadow = BoxShadows.Parse("0 8 24 0 #99000000");

        _search = new TextBox
        {
            PlaceholderText = "Type a command…",
            Margin = new Thickness(10, 10, 10, 6),
            FontSize = 14,
            MinHeight = 32,
            Background = Brush("InputBackgroundBrush", Color.FromRgb(0x1A, 0x1A, 0x1A)),
        };
        global::Avalonia.Automation.AutomationProperties.SetName(_search, "Command palette search");
        _search.TextChanged += (_, _) => ApplyFilter(_search.Text);
        _search.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);

        _results = Views.SettingsKit.Compact(new ListBox
        {
            Background = Brushes.Transparent,
            Margin = new Thickness(6, 0),
            MaxHeight = 380,
        }, vertical: 5);
        _results.ItemTemplate = new global::Avalonia.Controls.Templates.FuncDataTemplate<PaletteEntry>((entry, _) => entry is null ? new Panel() : Row(entry), supportsRecycling: false);
        _results.AddHandler(PointerReleasedEvent, OnResultsPointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

        _empty = new TextBlock
        {
            Text = "No matching commands",
            Margin = new Thickness(16, 6, 16, 10),
            Foreground = Brush("ForegroundDimBrush", Color.FromRgb(0x8B, 0x8B, 0xA0)),
            IsVisible = false,
        };

        var root = new DockPanel();
        DockPanel.SetDock(_search, Dock.Top);
        root.Children.Add(_search);
        DockPanel.SetDock(_empty, Dock.Top);
        root.Children.Add(_empty);
        root.Children.Add(_results);
        Child = root;
        AddHandler(LostFocusEvent, (_, _) => OnFocusLeft(), RoutingStrategies.Bubble, handledEventsToo: true);
    }

    public bool IsOpen => IsVisible;
    public IReadOnlyList<PaletteEntry> FilteredItems => _filtered;
    public PaletteEntry? SelectedEntry => _results.SelectedItem as PaletteEntry;
    public TextBox SearchBox => _search;

    public void Show(IReadOnlyList<PaletteEntry> items)
    {
        _all = items;
        IsVisible = true;
        _search.Text = "";
        ApplyFilter("");
        Dispatcher.UIThread.Post(() => _search.Focus(), DispatcherPriority.Input);
    }

    public void Hide()
    {
        if (!IsVisible)
            return;
        IsVisible = false;
        Closed?.Invoke();
    }

    /// <summary>
    /// Fuzzy match, best first: label prefix → label substring (earlier is better) → initials of the
    /// label's words ("sr" = Split Right) → letters of the query in order inside the label (fewer
    /// gaps is better) → category substring. Entries without a match are dropped; ties keep their order.
    /// </summary>
    public static List<PaletteEntry> Filter(IEnumerable<PaletteEntry> items, string? query, int max = MaxResults)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0)
            return items.Take(max).ToList();
        return items
            .Select((entry, index) => (entry, index, score: Score(entry, q)))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score)
            .ThenBy(x => x.index)
            .Take(max)
            .Select(x => x.entry)
            .ToList();
    }

    internal static int Score(PaletteEntry entry, string query)
    {
        var label = entry.Label;
        if (label.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 1000;
        int at = label.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (at >= 0)
            return 900 - Math.Min(at, 100);
        var initials = string.Concat(label.Split([' ', '-', ':', '/', '(', ')', '…', '.'], StringSplitOptions.RemoveEmptyEntries).Select(w => w[0]));
        if (initials.StartsWith(query.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
            return 700;
        if (SubsequenceGaps(label, query) is int gaps)
            return 500 - Math.Min(gaps, 300);
        if (entry.Category?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
            return 100;
        return 0;
    }

    /// <summary>Number of skipped characters when the query's letters appear in order in <paramref name="text"/>; null if they don't.</summary>
    private static int? SubsequenceGaps(string text, string query)
    {
        int ti = 0, first = -1, last = -1, matched = 0;
        foreach (var qc in query)
        {
            if (char.IsWhiteSpace(qc))
                continue;
            while (ti < text.Length && char.ToUpperInvariant(text[ti]) != char.ToUpperInvariant(qc))
                ti++;
            if (ti >= text.Length)
                return null;
            if (first < 0)
                first = ti;
            last = ti++;
            matched++;
        }
        return matched == 0 ? null : last - first + 1 - matched;
    }

    private void ApplyFilter(string? query)
    {
        _filtered = Filter(_all, query);
        _results.ItemsSource = _filtered;
        _results.IsVisible = _filtered.Count > 0;
        _empty.IsVisible = _filtered.Count == 0;
        _results.SelectedIndex = _filtered.Count > 0 ? 0 : -1;
    }

    /// <summary>Moves the selection by <paramref name="delta"/> rows (clamped).</summary>
    public void MoveSelection(int delta)
    {
        if (_filtered.Count == 0)
            return;
        var index = Math.Clamp(Math.Max(_results.SelectedIndex, 0) + delta, 0, _filtered.Count - 1);
        _results.SelectedIndex = index;
        _results.ScrollIntoView(index);
    }

    /// <summary>Hides the palette, then runs the entry on the next dispatcher turn (a dialog it opens must not start inside the key handler).</summary>
    public void ExecuteSelected()
    {
        if (SelectedEntry is { } entry)
            Execute(entry);
    }

    private void Execute(PaletteEntry entry)
    {
        Hide();
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                entry.Execute();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                AppServices.Log($"[Palette] '{entry.Label}' failed: {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Hide();
                break;
            case Key.Enter:
                ExecuteSelected();
                break;
            case Key.Down:
                MoveSelection(1);
                break;
            case Key.Up:
                MoveSelection(-1);
                break;
            case Key.PageDown:
                MoveSelection(8);
                break;
            case Key.PageUp:
                MoveSelection(-8);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void OnResultsPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left)
            return;
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item?.DataContext is PaletteEntry entry)
        {
            e.Handled = true;
            Execute(entry);
        }
    }

    private void OnFocusLeft()
    {
        // Clicking elsewhere (a terminal, the sidebar) closes the palette, like the WPF one.
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && !IsKeyboardFocusWithin)
                Hide();
        }, DispatcherPriority.Background);
    }

    private static Control Row(PaletteEntry entry)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(4, 2) };
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        label.Children.Add(new TextBlock { Text = entry.Label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        if (!string.IsNullOrEmpty(entry.Category))
            label.Children.Add(new TextBlock
            {
                Text = entry.Category,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush("ForegroundDimBrush", Color.FromRgb(0x8B, 0x8B, 0xA0)),
            });
        grid.Children.Add(label);
        if (!string.IsNullOrEmpty(entry.Shortcut))
        {
            var shortcut = new TextBlock
            {
                Text = entry.Shortcut,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush("ForegroundDimBrush", Color.FromRgb(0x8B, 0x8B, 0xA0)),
                Margin = new Thickness(12, 0, 0, 0),
            };
            Grid.SetColumn(shortcut, 1);
            grid.Children.Add(shortcut);
        }
        global::Avalonia.Automation.AutomationProperties.SetName(grid, entry.Label);
        return grid;
    }

    private static IBrush Brush(string key, Color fallback) =>
        global::Avalonia.Application.Current?.TryGetResource(key, global::Avalonia.Application.Current.ActualThemeVariant, out var value) == true && value is IBrush brush
            ? brush
            : new SolidColorBrush(fallback);
}
