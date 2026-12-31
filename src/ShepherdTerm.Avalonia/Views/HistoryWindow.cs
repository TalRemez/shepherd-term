using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// Command history of one pane (port of the WPF HistoryWindow): newest first, duplicates removed,
/// search. Enter = run (the command, then Enter as a separate write), Shift+Enter = insert (typed,
/// no Enter), Copy. The window only calls the actions; the caller sanitizes and writes.
/// </summary>
public sealed class HistoryWindow : Window
{
    private readonly List<string> _all;
    private readonly Action<string> _insert;
    private readonly Action<string> _run;
    private readonly TextBlock _summary = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0), FontSize = 12 };

    internal TextBox SearchBox { get; } = SettingsKit.Text(width: 360);
    internal ListBox EntriesList { get; } = SettingsKit.Compact(new ListBox(), vertical: 3);
    internal IReadOnlyList<string> Entries => (EntriesList.ItemsSource as IReadOnlyList<string>) ?? [];

    public HistoryWindow() : this([], _ => { }, _ => { }) { }

    public HistoryWindow(IEnumerable<string> history, Action<string> insertAction, Action<string> runAction, string title = "Command History")
    {
        _all = Distinct(history);
        _insert = insertAction;
        _run = runAction;
        SettingsKit.StyleDialog(this, title, 900, 560);

        SearchBox.PlaceholderText = "Search";
        global::Avalonia.Automation.AutomationProperties.SetName(SearchBox, "Search history");
        SearchBox.TextChanged += (_, _) => Refresh();
        SearchBox.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        EntriesList.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        EntriesList.DoubleTapped += (_, _) => Run();
        EntriesList.ItemTemplate = new global::Avalonia.Controls.Templates.FuncDataTemplate<string>((command, _) => new TextBlock
        {
            Text = command,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
        }, supportsRecycling: false);
        _summary.Foreground = SettingsKit.ForegroundDim;

        var hint = SettingsKit.Hint("Enter = run, Shift+Enter = insert (no Enter)", 12);
        hint.Margin = new Thickness(16, 0, 0, 0);
        hint.VerticalAlignment = VerticalAlignment.Center;
        var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10), Children = { SearchBox, hint, _summary } };

        var copy = SettingsKit.Button("Copy");
        copy.Click += async (_, _) => await CopyAsync();
        var insert = SettingsKit.Button("Insert");
        insert.Click += (_, _) => Insert();
        var run = SettingsKit.Button("Run", accent: true);
        run.Click += (_, _) => Run();
        var close = SettingsKit.Button("Close");
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        close.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0), Children = { copy, insert, run, close } };

        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(EntriesList);
        Content = root;

        Refresh();
        Opened += (_, _) => SearchBox.Focus();
    }

    /// <summary>Newest first, trimmed, blanks and repeats removed (the WPF order).</summary>
    internal static List<string> Distinct(IEnumerable<string> history) => history
        .Where(c => !string.IsNullOrWhiteSpace(c))
        .Select(c => c.Trim())
        .Reverse()
        .Distinct(StringComparer.Ordinal)
        .ToList();

    private string? Selected => EntriesList.SelectedItem as string;

    internal void Refresh()
    {
        var query = SearchBox.Text?.Trim() ?? "";
        var filtered = query.Length == 0 ? _all : _all.Where(c => c.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        EntriesList.ItemsSource = filtered;
        _summary.Text = filtered.Count == 1 ? "1 command" : $"{filtered.Count} commands";
        if (filtered.Count > 0)
            EntriesList.SelectedIndex = 0;
    }

    internal void Insert()
    {
        if (Selected is { Length: > 0 } command)
        {
            _insert(command);
            Close();
        }
    }

    internal void Run()
    {
        if (Selected is { Length: > 0 } command)
        {
            _run(command);
            Close();
        }
    }

    private async Task CopyAsync()
    {
        if (Selected is { Length: > 0 } command && Clipboard is { } clipboard)
            await global::Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, command);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when (e.KeyModifiers & KeyModifiers.Shift) != 0:
                Insert();
                break;
            case Key.Enter:
                Run();
                break;
            case Key.Down when sender == SearchBox:
                if (Entries.Count > 0)
                    EntriesList.SelectedIndex = Math.Min(Math.Max(EntriesList.SelectedIndex, -1) + 1, Entries.Count - 1);
                break;
            case Key.Up when sender == SearchBox:
                if (Entries.Count > 0)
                    EntriesList.SelectedIndex = Math.Max(EntriesList.SelectedIndex - 1, 0);
                break;
            case Key.Escape:
                Close();
                break;
            default:
                return;
        }
        e.Handled = true;
    }
}
