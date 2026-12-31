using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// Session vault (port of the WPF SessionVaultWindow): the saved terminal transcripts (captured on
/// close / clear), searchable, with a read-only viewer, Copy All and Open File.
/// </summary>
public sealed class SessionVaultWindow : Window
{
    private readonly CommandLogService _log;
    private readonly MainViewModel? _owner;
    private readonly Dictionary<string, string> _workspaceNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _surfaceNames = new(StringComparer.Ordinal);
    private readonly List<TerminalTranscriptEntry> _entries = [];
    private readonly TextBlock _summary = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), FontSize = 12 };
    private readonly TextBlock _metaTitle = new() { Text = "Select a capture", FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _metaInfo = new() { FontSize = 12, Margin = new Thickness(0, 4, 0, 8), TextWrapping = TextWrapping.Wrap };

    internal TextBox SearchBox { get; } = SettingsKit.Text(width: 320);
    internal ListBox EntriesList { get; } = SettingsKit.Compact(new ListBox(), vertical: 3);
    internal TextBox TranscriptText { get; } = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.NoWrap,
        FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
        FontSize = 12,
    };
    internal IReadOnlyList<Row> Rows => (EntriesList.ItemsSource as IReadOnlyList<Row>) ?? [];

    internal sealed record Row(TerminalTranscriptEntry Entry, string Time, string Workspace, string Surface);

    public SessionVaultWindow() : this(AppServices.CommandLog, null) { }

    public SessionVaultWindow(CommandLogService log, MainViewModel? owner)
    {
        _log = log;
        _owner = owner;
        SettingsKit.StyleDialog(this, "Session Vault", 1200, 700);

        SearchBox.PlaceholderText = "Search";
        global::Avalonia.Automation.AutomationProperties.SetName(SearchBox, "Search captures");
        SearchBox.TextChanged += (_, _) => ApplyFilter();
        var refresh = SettingsKit.Button("Refresh");
        refresh.Click += (_, _) => RefreshEntries();
        var openFolder = SettingsKit.Button("Open Folder");
        openFolder.Click += async (_, _) => await LaunchAsync(new DirectoryInfo(_log.GetTerminalTranscriptsDirectoryPath()));
        _summary.Foreground = SettingsKit.ForegroundDim;
        var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10), Children = { SearchBox, new Border { Width = 8 }, refresh, openFolder, _summary } };

        EntriesList.ItemTemplate = new global::Avalonia.Controls.Templates.FuncDataTemplate<Row>((row, _) =>
        {
            if (row is null)
                return new Panel();
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("130,*,*") };
            string[] cells = [row.Time, row.Workspace, row.Surface];
            for (int i = 0; i < cells.Length; i++)
            {
                var text = new TextBlock { Text = cells[i], FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 6, 0) };
                Grid.SetColumn(text, i);
                grid.Children.Add(text);
            }
            return grid;
        }, supportsRecycling: false);
        EntriesList.SelectionChanged += (_, _) => ShowSelected();

        _metaInfo.Foreground = SettingsKit.ForegroundDim;
        _metaTitle.Foreground = SettingsKit.Foreground;
        var viewer = new DockPanel();
        var meta = new StackPanel { Children = { _metaTitle, _metaInfo } };
        DockPanel.SetDock(meta, Dock.Top);
        viewer.Children.Add(meta);
        viewer.Children.Add(TranscriptText);

        var split = new Grid { ColumnDefinitions = new ColumnDefinitions("420,8,*") };
        split.Children.Add(EntriesList);
        Grid.SetColumn(viewer, 2);
        split.Children.Add(viewer);

        var copy = SettingsKit.Button("Copy All");
        copy.Click += async (_, _) =>
        {
            if (!string.IsNullOrEmpty(TranscriptText.Text) && Clipboard is { } clipboard)
                await global::Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, TranscriptText.Text);
        };
        var openFile = SettingsKit.Button("Open File");
        openFile.Click += async (_, _) =>
        {
            if (EntriesList.SelectedItem is Row row)
                await LaunchAsync(new FileInfo(row.Entry.FilePath));
        };
        var close = SettingsKit.Button("Close", accent: true);
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        close.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0), Children = { copy, openFile, close } };

        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(split);
        Content = root;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
        };
        RefreshEntries();
    }

    private static string ShortId(string id) => string.IsNullOrWhiteSpace(id) ? "-" : id.Length <= 8 ? id : id[..8];
    private string WorkspaceName(string id) => _workspaceNames.TryGetValue(id, out var n) ? n : ShortId(id);
    private string SurfaceName(string id) => _surfaceNames.TryGetValue(id, out var n) ? n : ShortId(id);

    internal void RefreshEntries()
    {
        _workspaceNames.Clear();
        _surfaceNames.Clear();
        foreach (var ws in _owner?.Workspaces ?? [])
        {
            _workspaceNames[ws.Workspace.Id] = ws.Name;
            foreach (var surface in ws.Surfaces)
                _surfaceNames[surface.Surface.Id] = surface.Name;
        }
        if (SessionPersistenceService.Load() is { } persisted)
        {
            foreach (var ws in persisted.Workspaces)
            {
                _workspaceNames.TryAdd(ws.Id, ws.Name);
                foreach (var surface in ws.Surfaces)
                    _surfaceNames.TryAdd(surface.Id, surface.Name);
            }
        }
        _entries.Clear();
        _entries.AddRange(_log.GetTerminalTranscripts());
        ApplyFilter();
    }

    internal void ApplyFilter()
    {
        var q = SearchBox.Text?.Trim();
        IEnumerable<TerminalTranscriptEntry> filtered = _entries;
        if (!string.IsNullOrWhiteSpace(q))
        {
            filtered = filtered.Where(e =>
                e.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Reason.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.PaneId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.WorkingDirectory?.Contains(q, StringComparison.OrdinalIgnoreCase) == true ||
                WorkspaceName(e.WorkspaceId).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                SurfaceName(e.SurfaceId).Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        var rows = filtered.OrderByDescending(e => e.CapturedAt)
            .Select(e => new Row(e, e.CapturedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), WorkspaceName(e.WorkspaceId), SurfaceName(e.SurfaceId)))
            .ToList();
        EntriesList.ItemsSource = rows;
        _summary.Text = rows.Count == 1 ? "1 capture" : $"{rows.Count} captures";
        if (rows.Count > 0)
            EntriesList.SelectedIndex = 0;
        else
            ShowSelected();
    }

    private void ShowSelected()
    {
        if (EntriesList.SelectedItem is not Row row)
        {
            _metaTitle.Text = "Select a capture";
            _metaInfo.Text = "";
            TranscriptText.Text = "";
            return;
        }
        var e = row.Entry;
        _metaTitle.Text = $"{row.Workspace} / {row.Surface} / Pane {ShortId(e.PaneId)}";
        _metaInfo.Text = $"{row.Time} · reason: {e.Reason} · cwd: {(string.IsNullOrWhiteSpace(e.WorkingDirectory) ? "-" : e.WorkingDirectory)}";
        TranscriptText.Text = _log.LoadTerminalTranscriptContent(e.FilePath);
        TranscriptText.CaretIndex = 0;
    }

    private async Task LaunchAsync(FileSystemInfo item)
    {
        bool ok = Launcher is { } launcher && item switch
        {
            DirectoryInfo d => Directory.Exists(d.FullName) && await launcher.LaunchDirectoryInfoAsync(d),
            FileInfo f => f.Exists && await launcher.LaunchFileInfoAsync(f),
            _ => false,
        };
        if (!ok)
            _metaInfo.Text = $"Path: {item.FullName}";
    }
}
