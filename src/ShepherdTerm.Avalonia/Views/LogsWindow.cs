using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// Command logs (port of the WPF LogsWindow): pick a date, filter by workspace / tab / pane / text,
/// copy a command, insert it into the focused pane (typed, no Enter) or run it there; open the logs
/// and terminal-capture folders or the session vault. Names come from the open workspaces, then
/// session.json, else short ids. Click a column header to sort by it (again = reverse; ▲/▼ marks
/// the column); the default is newest first.
/// </summary>
public sealed class LogsWindow : Window
{
    private const string ColumnLayout = "70,150,120,72,*,190,44,72";
    internal static readonly string[] ColumnNames = ["Time", "Workspace", "Tab", "Pane", "Command", "Working Dir", "Exit", "Duration"];
    internal const int TimeColumn = 0;
    private const int ExitColumn = 6;
    private const int DurationColumn = 7;

    private readonly CommandLogService _log;
    private readonly MainViewModel? _owner;
    private readonly Func<string, bool, string?>? _sendToFocusedPane;
    private readonly Action? _openVault;
    private readonly Dictionary<string, string> _workspaceNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _surfaceNames = new(StringComparer.Ordinal);
    private readonly List<CommandLogEntry> _entriesForDate = [];
    private readonly TextBlock _summary = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), FontSize = 12 };
    private readonly TextBlock _status = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private bool _suppressFilterEvents;
    private readonly List<Button> _headerButtons = [];

    /// <summary>The column the rows are sorted by (<see cref="ColumnNames"/> index) and the direction.</summary>
    internal int SortColumn { get; private set; } = TimeColumn;
    internal bool SortDescending { get; private set; } = true;

    internal ComboBox DateCombo { get; } = new() { Width = 140 };
    internal ComboBox WorkspaceFilter { get; } = new() { Width = 200 };
    internal ComboBox SurfaceFilter { get; } = new() { Width = 180 };
    internal ComboBox PaneFilter { get; } = new() { Width = 130 };
    internal TextBox SearchBox { get; } = SettingsKit.Text(width: 200);
    internal ListBox EntriesList { get; } = SettingsKit.Compact(new ListBox(), vertical: 3);
    internal IReadOnlyList<Row> Rows => (EntriesList.ItemsSource as IReadOnlyList<Row>) ?? [];

    internal sealed record FilterOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    internal sealed record Row(CommandLogEntry Entry, string Workspace, string Surface, string Pane)
    {
        public string Time => Entry.StartedAt.ToLocalTime().ToString("HH:mm:ss");
        public string Command => Entry.Command ?? "";
        public string Directory => string.IsNullOrWhiteSpace(Entry.WorkingDirectory) ? "-" : Entry.WorkingDirectory!;
        public string Exit => Entry.ExitCode?.ToString() ?? "-";
    }

    public LogsWindow() : this(AppServices.CommandLog, null, null, null) { }

    /// <param name="sendToFocusedPane">(command, run) → error text or null; null hides Insert/Run.</param>
    public LogsWindow(CommandLogService log, MainViewModel? owner, Func<string, bool, string?>? sendToFocusedPane, Action? openVault)
    {
        _log = log;
        _owner = owner;
        _sendToFocusedPane = sendToFocusedPane;
        _openVault = openVault;
        SettingsKit.StyleDialog(this, "Command Logs", 1120, 660);

        var refresh = SettingsKit.Button("Refresh");
        refresh.Click += (_, _) => { LoadDates(); LoadEntriesForSelectedDate(); };
        var openLogs = SettingsKit.Button("Open Logs Folder");
        openLogs.Click += async (_, _) => await OpenFolderAsync(_log.GetLogsDirectoryPath());
        var openCaptures = SettingsKit.Button("Open Terminal Captures");
        openCaptures.Click += async (_, _) => await OpenFolderAsync(_log.GetTerminalTranscriptsDirectoryPath());
        var vault = SettingsKit.Button("Session Vault");
        vault.IsVisible = _openVault != null;
        vault.Click += (_, _) => _openVault?.Invoke();
        _summary.Foreground = SettingsKit.ForegroundDim;
        var row1 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8), Children = { SettingsKit.Label("Date"), DateCombo, Spacer(), refresh, openLogs, openCaptures, vault, _summary } };

        DateCombo.SelectionChanged += (_, _) => LoadEntriesForSelectedDate();
        WorkspaceFilter.SelectionChanged += (_, _) => ApplyFilters();
        SurfaceFilter.SelectionChanged += (_, _) => ApplyFilters();
        PaneFilter.SelectionChanged += (_, _) => ApplyFilters();
        SearchBox.PlaceholderText = "Command or folder";
        SearchBox.TextChanged += (_, _) => ApplyFilters();
        var clear = SettingsKit.Button("Clear Filters");
        clear.Click += (_, _) => ClearFilters();
        var row2 = new WrapPanel
        {
            Margin = new Thickness(0, 0, 0, 10),
            Children =
            {
                SettingsKit.Label("Workspace"), WorkspaceFilter, Spacer(),
                SettingsKit.Label("Tab"), SurfaceFilter, Spacer(),
                SettingsKit.Label("Pane"), PaneFilter, Spacer(),
                SettingsKit.Label("Search"), SearchBox, Spacer(), clear,
            },
        };
        foreach (var (combo, name) in new[] { (WorkspaceFilter, "Workspace filter"), (SurfaceFilter, "Tab filter"), (PaneFilter, "Pane filter"), (DateCombo, "Date") })
            global::Avalonia.Automation.AutomationProperties.SetName(combo, name);

        var header = HeaderGrid();
        header.Margin = new Thickness(10, 0, 10, 4);
        EntriesList.ItemTemplate = new global::Avalonia.Controls.Templates.FuncDataTemplate<Row>((row, _) => row is null ? new Panel() :
            RowGrid([row.Time, row.Workspace, row.Surface, row.Pane, row.Command, row.Directory, row.Exit, row.Entry.DurationDisplay], header: false), supportsRecycling: false);
        EntriesList.DoubleTapped += (_, _) => Send(run: true);
        EntriesList.AddHandler(KeyDownEvent, OnListKeyDown, RoutingStrategies.Tunnel);

        var copy = SettingsKit.Button("Copy Command");
        copy.Click += async (_, _) => await CopyAsync();
        var insert = SettingsKit.Button("Insert in Focused Pane");
        insert.Click += (_, _) => Send(run: false);
        var run = SettingsKit.Button("Run in Focused Pane", accent: true);
        run.Click += (_, _) => Send(run: true);
        insert.IsVisible = run.IsVisible = _sendToFocusedPane != null;
        var close = SettingsKit.Button("Close");
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        close.Click += (_, _) => Close();
        var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { copy, insert, run, close } };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons);
        bottom.Children.Add(_status);
        _status.Foreground = SettingsKit.Warning;

        var root = new DockPanel { Margin = new Thickness(16) };
        foreach (var top in new Control[] { row1, row2, header })
        {
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);
        }
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        root.Children.Add(EntriesList);
        Content = root;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
        };
        _log.LogChanged += OnLogChanged;
        Closed += (_, _) => _log.LogChanged -= OnLogChanged;
        LoadDates();
        LoadEntriesForSelectedDate();
    }

    private static Control Spacer() => new Border { Width = 12 };

    /// <summary>Column headers as flat buttons: a click sorts by that column (again = reverse).</summary>
    private Grid HeaderGrid()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(ColumnLayout) };
        for (int i = 0; i < ColumnNames.Length; i++)
        {
            int column = i;
            var button = new Button
            {
                Template = Controls.FlatButton.Template,
                Background = Brushes.Transparent,
                Foreground = SettingsKit.ForegroundDim,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(button, $"Sort by {ColumnNames[i]}");
            button.Click += (_, _) => SortBy(column);
            Grid.SetColumn(button, i);
            grid.Children.Add(button);
            _headerButtons.Add(button);
        }
        UpdateHeaderLabels();
        return grid;
    }

    /// <summary>Header text with the sort mark (a glyph, not a color): ▲ ascending, ▼ descending.</summary>
    internal string HeaderLabel(int column) =>
        column == SortColumn ? $"{ColumnNames[column]} {(SortDescending ? "▼" : "▲")}" : ColumnNames[column];

    private void UpdateHeaderLabels()
    {
        for (int i = 0; i < _headerButtons.Count; i++)
        {
            _headerButtons[i].Content = HeaderLabel(i);
            global::Avalonia.Automation.AutomationProperties.SetName(_headerButtons[i], i == SortColumn
                ? $"{ColumnNames[i]}, sorted {(SortDescending ? "descending" : "ascending")}"
                : $"Sort by {ColumnNames[i]}");
        }
    }

    /// <summary>Sorts by <paramref name="column"/>: the same column again reverses; a new one starts ascending (Time: newest first).</summary>
    internal void SortBy(int column)
    {
        if (column < 0 || column >= ColumnNames.Length)
            return;
        if (column == SortColumn)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumn = column;
            SortDescending = column == TimeColumn;
        }
        UpdateHeaderLabels();
        ApplyFilters();
    }

    /// <summary>Rows sorted by a column; ties keep newest first. Exit and Duration sort numerically, unknown values (running) last.</summary>
    internal static IEnumerable<Row> Sort(IEnumerable<Row> rows, int column, bool descending)
    {
        var newestFirst = rows.OrderByDescending(r => r.Entry.StartedAt).ToList();
        if (column == TimeColumn)
            return descending ? newestFirst : Enumerable.Reverse(newestFirst);
        if (column is ExitColumn or DurationColumn)
        {
            Func<Row, double?> key = column == ExitColumn ? r => r.Entry.ExitCode : r => r.Entry.Duration?.TotalMilliseconds;
            var known = newestFirst.Where(r => key(r) != null);
            var sorted = descending ? known.OrderByDescending(r => key(r)) : known.OrderBy(r => key(r));
            return sorted.Concat(newestFirst.Where(r => key(r) == null));
        }
        Func<Row, string> text = column switch
        {
            1 => r => r.Workspace,
            2 => r => r.Surface,
            3 => r => r.Pane,
            4 => r => r.Command,
            _ => r => r.Directory,
        };
        return descending
            ? newestFirst.OrderByDescending(text, StringComparer.OrdinalIgnoreCase)
            : newestFirst.OrderBy(text, StringComparer.OrdinalIgnoreCase);
    }

    private static Grid RowGrid(string[] cells, bool header)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(ColumnLayout) };
        for (int i = 0; i < cells.Length; i++)
        {
            var text = new TextBlock
            {
                Text = cells[i],
                FontSize = header ? 11 : 12,
                FontWeight = header ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = header ? SettingsKit.ForegroundDim : SettingsKit.Foreground,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 8, 0),
            };
            if (!header && i == 4)
                text.FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");
            if (!header)
                ToolTip.SetTip(text, cells[i]);
            Grid.SetColumn(text, i);
            grid.Children.Add(text);
        }
        return grid;
    }

    private void OnLogChanged() => Dispatcher.UIThread.Post(() =>
    {
        LoadDates();
        LoadEntriesForSelectedDate();
    });

    private static string ShortId(string id) => string.IsNullOrWhiteSpace(id) ? "-" : id.Length <= 8 ? id : id[..8];

    private string WorkspaceName(string id) => _workspaceNames.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? n : ShortId(id);
    private string SurfaceName(string id) => _surfaceNames.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? n : ShortId(id);

    private static string EntityLabel(string name, string id)
    {
        var shortId = ShortId(id);
        return name == shortId ? shortId : $"{name} · {shortId}";
    }

    private void RefreshNameMaps()
    {
        _workspaceNames.Clear();
        _surfaceNames.Clear();
        foreach (var ws in _owner?.Workspaces ?? [])
        {
            _workspaceNames[ws.Workspace.Id] = ws.Name;
            foreach (var surface in ws.Surfaces)
                _surfaceNames[surface.Surface.Id] = surface.Name;
        }
        if (SessionPersistenceService.Load() is not { } persisted)
            return;
        foreach (var ws in persisted.Workspaces)
        {
            _workspaceNames.TryAdd(ws.Id, ws.Name);
            foreach (var surface in ws.Surfaces)
                _surfaceNames.TryAdd(surface.Id, surface.Name);
        }
    }

    internal void LoadDates()
    {
        var previous = DateCombo.SelectedItem as string;
        var dates = _log.GetAvailableDates().ToList();
        if (dates.Count == 0)
            dates.Add(DateOnly.FromDateTime(DateTime.Now));
        var labels = dates.Select(d => d.ToString("yyyy-MM-dd")).ToList();
        DateCombo.ItemsSource = labels;
        DateCombo.SelectedItem = previous != null && labels.Contains(previous) ? previous : labels[0];
    }

    internal void LoadEntriesForSelectedDate()
    {
        if (DateCombo.SelectedItem is not string selected || !DateOnly.TryParse(selected, out var date))
            return;
        RefreshNameMaps();
        _entriesForDate.Clear();
        _entriesForDate.AddRange(_log.GetForDate(date));
        PopulateFilterOptions();
        ApplyFilters();
    }

    private void PopulateFilterOptions()
    {
        static string Previous(ComboBox c) => (c.SelectedItem as FilterOption)?.Id ?? "";
        var previousWorkspace = Previous(WorkspaceFilter);
        var previousSurface = Previous(SurfaceFilter);
        var previousPane = Previous(PaneFilter);
        List<FilterOption> Options(string all, Func<CommandLogEntry, string> id, Func<string, string> label) =>
            [new FilterOption("", all), .. _entriesForDate.Select(id).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal)
                .Select(x => new FilterOption(x, label(x))).OrderBy(o => o.Label, StringComparer.OrdinalIgnoreCase)];

        _suppressFilterEvents = true;
        SetOptions(WorkspaceFilter, Options("All workspaces", e => e.WorkspaceId, id => EntityLabel(WorkspaceName(id), id)), previousWorkspace);
        SetOptions(SurfaceFilter, Options("All tabs", e => e.SurfaceId, id => EntityLabel(SurfaceName(id), id)), previousSurface);
        SetOptions(PaneFilter, Options("All panes", e => e.PaneId, ShortId), previousPane);
        _suppressFilterEvents = false;
    }

    private static void SetOptions(ComboBox combo, List<FilterOption> options, string previous)
    {
        combo.ItemsSource = options;
        combo.SelectedItem = options.FirstOrDefault(o => o.Id == previous) ?? options[0];
    }

    internal void ApplyFilters()
    {
        if (_suppressFilterEvents)
            return;
        IEnumerable<CommandLogEntry> query = _entriesForDate;
        if (WorkspaceFilter.SelectedItem is FilterOption { Id.Length: > 0 } ws)
            query = query.Where(e => e.WorkspaceId == ws.Id);
        if (SurfaceFilter.SelectedItem is FilterOption { Id.Length: > 0 } surface)
            query = query.Where(e => e.SurfaceId == surface.Id);
        if (PaneFilter.SelectedItem is FilterOption { Id.Length: > 0 } pane)
            query = query.Where(e => e.PaneId == pane.Id);
        var search = SearchBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(e => e.Command?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
                || e.WorkingDirectory?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);

        var rows = Sort(query.Select(e => new Row(e, WorkspaceName(e.WorkspaceId), SurfaceName(e.SurfaceId), ShortId(e.PaneId))),
            SortColumn, SortDescending).ToList();
        EntriesList.ItemsSource = rows;
        _summary.Text = rows.Count == _entriesForDate.Count
            ? (rows.Count == 1 ? "1 entry" : $"{rows.Count} entries")
            : $"{rows.Count} / {_entriesForDate.Count} entries";
        if (rows.Count > 0)
            EntriesList.SelectedIndex = 0;
    }

    private void ClearFilters()
    {
        _suppressFilterEvents = true;
        foreach (var combo in new[] { WorkspaceFilter, SurfaceFilter, PaneFilter })
            combo.SelectedIndex = 0;
        SearchBox.Text = "";
        _suppressFilterEvents = false;
        ApplyFilters();
    }

    private Row? Selected => EntriesList.SelectedItem as Row;

    private void Send(bool run)
    {
        if (_sendToFocusedPane == null || Selected?.Command is not { Length: > 0 } command)
            return;
        if (_sendToFocusedPane(command, run) is { } error)
        {
            _status.Text = "⚠ " + error;
            return;
        }
        _status.Text = "";
        if (run)
            Close();
    }

    private async Task CopyAsync()
    {
        if (Selected?.Command is { Length: > 0 } command && Clipboard is { } clipboard)
            await global::Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, command);
    }

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        Send(run: (e.KeyModifiers & KeyModifiers.Shift) == 0);
        e.Handled = true;
    }

    private async Task OpenFolderAsync(string path)
    {
        Directory.CreateDirectory(path);
        if (Launcher is { } launcher && await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path)))
            return;
        _status.Text = $"Folder: {path}";
    }
}
