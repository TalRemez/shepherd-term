using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>
/// Snippet picker overlay (port of the WPF SnippetPicker): search, ↑/↓ + Enter or a click to insert,
/// ★ favourite, edit, delete, and a small editor for new snippets (Ctrl/Cmd+N in the search box).
/// <see cref="SnippetSelected"/> hands the snippet to the window, which types it into the focused pane.
/// </summary>
public sealed class SnippetPicker : Border
{
    private readonly SnippetService _service;
    private readonly TextBox _search;
    private readonly ListBox _list;
    private readonly TextBlock _empty;
    private readonly Border _editor;
    private readonly TextBlock _editorTitle;
    private readonly TextBox _name;
    private readonly TextBox _category;
    private readonly TextBox _content;
    private readonly Button _save;
    private string? _editingId;

    public event Action<Snippet>? SnippetSelected;
    public event Action? Closed;
    /// <summary>Asks the window to confirm a delete (no dialog when unset: deletes).</summary>
    public Func<Snippet, Task<bool>>? ConfirmDelete { get; set; }

    public SnippetPicker(SnippetService service)
    {
        _service = service;
        IsVisible = false;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, 8, 16, 0);
        Width = 420;
        MaxHeight = 560;
        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1);
        Background = Brush("SurfaceBrush", Color.FromRgb(0x14, 0x14, 0x20));
        BorderBrush = Brush("BorderBrush", Color.FromRgb(0x2A, 0x2A, 0x3C));
        BoxShadow = BoxShadows.Parse("0 8 24 0 #99000000");

        var title = new TextBlock { Text = "Snippets", FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var add = IconButton("＋", "New snippet");
        add.Click += (_, _) => ShowEditor(null);
        var close = IconButton("✕", "Close");
        close.Click += (_, _) => Close();
        var header = new DockPanel { Margin = new Thickness(12, 10, 8, 0) };
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(add, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(add);
        header.Children.Add(title);

        _search = new TextBox { PlaceholderText = "Search snippets…", Margin = new Thickness(12, 8), MinHeight = 30 };
        global::Avalonia.Automation.AutomationProperties.SetName(_search, "Search snippets");
        _search.TextChanged += (_, _) => RefreshList();
        _search.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);

        _editorTitle = new TextBlock { Text = "New snippet", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        _name = new TextBox { PlaceholderText = "Name (optional)" };
        _category = new TextBox { Text = "Custom", PlaceholderText = "Category" };
        _content = new TextBox { PlaceholderText = "Command", AcceptsReturn = true, MinHeight = 60, FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace") };
        global::Avalonia.Automation.AutomationProperties.SetName(_name, "Snippet name");
        global::Avalonia.Automation.AutomationProperties.SetName(_category, "Snippet category");
        global::Avalonia.Automation.AutomationProperties.SetName(_content, "Snippet command");
        var cancel = new Button { Content = "Cancel", Margin = new Thickness(0, 0, 6, 0) };
        cancel.Click += (_, _) => { HideEditor(); FocusSearch(); };
        _save = new Button { Content = "Save Snippet" };
        _save.Click += (_, _) => SaveEditor();
        _editor = new Border
        {
            IsVisible = false,
            Margin = new Thickness(12, 0, 12, 8),
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(6),
            Background = Brush("SurfaceHighBrush", Color.FromRgb(0x1C, 0x1C, 0x30)),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    _editorTitle, _name, _category, _content,
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, _save } },
                },
            },
        };

        _list = Views.SettingsKit.Compact(new ListBox { Background = Brushes.Transparent, Margin = new Thickness(8, 0, 8, 8) }, vertical: 3, horizontal: 6);
        _list.ItemTemplate = new global::Avalonia.Controls.Templates.FuncDataTemplate<Snippet>((snippet, _) => snippet is null ? new Panel() : Row(snippet), supportsRecycling: false);
        _list.DoubleTapped += (_, _) => InsertSelected();
        _empty = new TextBlock { Text = "No snippets found", Margin = new Thickness(16, 4, 16, 12), Foreground = Brush("ForegroundDimBrush", Color.FromRgb(0x8B, 0x8B, 0xA0)), IsVisible = false };

        var root = new DockPanel();
        foreach (var top in new Control[] { header, _search, _editor, _empty })
        {
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);
        }
        root.Children.Add(_list);
        Child = root;

        _service.SnippetsChanged += () => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible)
                RefreshList();
        });
    }

    public bool IsOpen => IsVisible;
    public TextBox SearchBox => _search;
    public IReadOnlyList<Snippet> Items => (_list.ItemsSource as IReadOnlyList<Snippet>) ?? [];
    public Snippet? Selected => _list.SelectedItem as Snippet;

    public void Show()
    {
        IsVisible = true;
        RefreshList();
        FocusSearch();
    }

    public void Close()
    {
        if (!IsVisible)
            return;
        HideEditor();
        IsVisible = false;
        Closed?.Invoke();
    }

    public void FocusSearch() => Dispatcher.UIThread.Post(() =>
    {
        _search.Focus();
        _search.SelectAll();
    }, DispatcherPriority.Input);

    public void RefreshList()
    {
        var query = _search.Text;
        IReadOnlyList<Snippet> snippets = string.IsNullOrWhiteSpace(query) ? _service.All.ToList() : _service.Search(query);
        _list.ItemsSource = snippets;
        _list.SelectedIndex = snippets.Count > 0 ? 0 : -1;
        _empty.IsVisible = snippets.Count == 0;
        _list.IsVisible = snippets.Count > 0;
    }

    public void InsertSelected()
    {
        if (Selected is { } snippet)
            SnippetSelected?.Invoke(snippet);
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (Terminal.Shortcuts.HasPrimary(e.KeyModifiers) && e.Key == Key.N)
        {
            ShowEditor(null);
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.Escape:
                if (_editor.IsVisible) HideEditor(); else Close();
                break;
            case Key.Enter:
                InsertSelected();
                break;
            case Key.Down:
                Move(1);
                break;
            case Key.Up:
                Move(-1);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Move(int delta)
    {
        var count = Items.Count;
        if (count == 0)
            return;
        _list.SelectedIndex = Math.Clamp(Math.Max(_list.SelectedIndex, 0) + delta, 0, count - 1);
        _list.ScrollIntoView(_list.SelectedIndex);
    }

    /// <summary>Opens the editor for a new snippet (null) or to edit <paramref name="snippet"/>.</summary>
    public void ShowEditor(Snippet? snippet)
    {
        _editingId = snippet?.Id;
        _editorTitle.Text = snippet == null ? "New snippet" : "Edit snippet";
        _save.Content = snippet == null ? "Save Snippet" : "Update Snippet";
        _name.Text = snippet?.Name ?? "";
        _category.Text = snippet?.Category ?? "Custom";
        _content.Text = snippet?.Content ?? _search.Text?.Trim() ?? "";
        _editor.IsVisible = true;
        Dispatcher.UIThread.Post(() => _name.Focus(), DispatcherPriority.Input);
    }

    private void HideEditor()
    {
        _editingId = null;
        _editor.IsVisible = false;
    }

    /// <summary>Saves the editor (new or update); false when the command is empty.</summary>
    internal bool SaveEditor(string? name = null, string? category = null, string? content = null)
    {
        if (name != null) _name.Text = name;
        if (category != null) _category.Text = category;
        if (content != null) _content.Text = content;
        var text = _content.Text?.Trim() ?? "";
        if (text.Length == 0)
        {
            _content.PlaceholderText = "Command (required)";
            _content.Focus();
            return false;
        }
        var snippetName = string.IsNullOrWhiteSpace(_name.Text) ? (text.Length > 40 ? text[..40] + "…" : text) : _name.Text.Trim();
        var snippetCategory = string.IsNullOrWhiteSpace(_category.Text) ? "Custom" : _category.Text.Trim();
        if (_editingId != null && _service.All.FirstOrDefault(s => s.Id == _editingId) is { } existing)
        {
            var updated = Clone(existing);
            updated.Name = snippetName;
            updated.Category = snippetCategory;
            updated.Content = text;
            _service.Update(updated);
        }
        else
        {
            _service.Add(new Snippet { Name = snippetName, Content = text, Category = snippetCategory, Tags = [], Description = "User snippet" });
        }
        HideEditor();
        _search.Text = "";
        RefreshList();
        FocusSearch();
        return true;
    }

    private void ToggleFavorite(Snippet snippet)
    {
        var updated = Clone(snippet);
        updated.IsFavorite = !snippet.IsFavorite;
        _service.Update(updated);
        RefreshList();
    }

    private async Task DeleteAsync(Snippet snippet)
    {
        if (ConfirmDelete != null && !await ConfirmDelete(snippet))
            return;
        _service.Delete(snippet.Id);
        if (_editingId == snippet.Id)
            HideEditor();
        RefreshList();
    }

    private Control Row(Snippet snippet)
    {
        var text = new StackPanel { Spacing = 1 };
        text.Children.Add(new TextBlock { Text = snippet.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock
        {
            Text = snippet.Content.ReplaceLineEndings(" ⏎ "),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
            Foreground = Brush("ForegroundDimBrush", Color.FromRgb(0x8B, 0x8B, 0xA0)),
        });
        var category = new TextBlock { Text = snippet.Category, FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0), Foreground = Brush("ForegroundDimBrush", Color.FromRgb(0x8B, 0x8B, 0xA0)) };
        // The favourite state is the glyph itself (★ / ☆), not only its colour.
        var star = IconButton(snippet.IsFavorite ? "★" : "☆", snippet.IsFavorite ? "Remove from favorites" : "Add to favorites");
        star.Click += (_, e) => { e.Handled = true; ToggleFavorite(snippet); };
        var edit = IconButton("✎", "Edit snippet");
        edit.Click += (_, e) => { e.Handled = true; ShowEditor(snippet); };
        var delete = IconButton("🗑", "Delete snippet");
        delete.Click += async (_, e) => { e.Handled = true; await DeleteAsync(snippet); };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { category, star, edit, delete } };
        var row = new DockPanel { Margin = new Thickness(2) };
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);
        row.Children.Add(text);
        row.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left && !e.Handled)
                SnippetSelected?.Invoke(snippet);
        };
        global::Avalonia.Automation.AutomationProperties.SetName(row, snippet.Name);
        return row;
    }

    private static Button IconButton(string glyph, string tip)
    {
        var b = new Button { Content = glyph, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 2), MinWidth = 24, Focusable = false };
        ToolTip.SetTip(b, tip);
        global::Avalonia.Automation.AutomationProperties.SetName(b, tip);
        return b;
    }

    private static Snippet Clone(Snippet s) => new()
    {
        Id = s.Id,
        Name = s.Name,
        Content = s.Content,
        Category = s.Category,
        Tags = s.Tags.ToList(),
        Description = s.Description,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt,
        UseCount = s.UseCount,
        IsFavorite = s.IsFavorite,
    };

    private static IBrush Brush(string key, Color fallback) =>
        global::Avalonia.Application.Current?.TryGetResource(key, global::Avalonia.Application.Current.ActualThemeVariant, out var value) == true && value is IBrush brush
            ? brush
            : new SolidColorBrush(fallback);
}
