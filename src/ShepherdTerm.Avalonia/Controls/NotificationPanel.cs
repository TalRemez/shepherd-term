using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>
/// The notification panel (port of the WPF NotificationPanel; primary+I): newest first, each entry
/// with its title, where it came from, body and time. Clicking an entry jumps to its pane and marks
/// it read; "Mark all read", "Clear" and the close button sit in the header. Unread entries carry a
/// "●" mark, bold title and "Unread" in their automation name (never color only). The list is
/// rebuilt only while the panel is visible, once per batch of changes. Code-only.
/// </summary>
public sealed class NotificationPanel : Border
{
    /// <summary>At most this many entries are drawn (the service keeps 500).</summary>
    public const int MaxRows = 200;

    private readonly NotificationService _service;
    private readonly Func<TerminalNotification, string?> _location;
    private readonly StackPanel _rows = new();
    private readonly TextBlock _summary = new() { FontSize = 11, Margin = new Thickness(0, 2, 0, 0) };
    private readonly TextBlock _empty = new()
    {
        Text = "No notifications yet",
        FontSize = 13,
        HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 40, 0, 0),
        Opacity = 0.6,
    };
    private readonly List<Control> _rowElements = [];
    private bool _dirty = true;
    private bool _rebuildQueued;

    /// <param name="location">"workspace / pane" for an entry (null = unknown).</param>
    public NotificationPanel(NotificationService service, Func<TerminalNotification, string?>? location = null)
    {
        _service = service;
        _location = location ?? (_ => null);
        Width = 360;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Stretch;
        Background = OpaqueOverlay();
        BorderBrush = SplitPaneHost.Brush("BorderBrush", Color.FromRgb(0x2A, 0x2A, 0x3A));
        BorderThickness = new Thickness(1, 0, 0, 0);
        CornerRadius = new CornerRadius(12, 0, 0, 12);
        BoxShadow = BoxShadows.Parse("0 0 20 0 #66000000");
        AutomationProperties.SetName(this, "Notifications");
        _summary.Foreground = Dim;
        _empty.Foreground = Dim;

        var title = new TextBlock { Text = "Notifications", FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Fg, VerticalAlignment = VerticalAlignment.Center };
        MarkAllButton = HeaderButton("Mark all read", "Mark all notifications read");
        MarkAllButton.Click += (_, _) => _service.MarkAllAsRead();
        ClearButton = HeaderButton("Clear", "Remove all notifications");
        ClearButton.Click += (_, _) => _service.Clear();
        CloseButton = HeaderButton("✕", "Close notifications");
        CloseButton.Click += (_, _) => CloseRequested?.Invoke();

        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
        var titles = new StackPanel { Children = { title, _summary } };
        headerGrid.Children.Add(titles);
        Grid.SetColumn(MarkAllButton, 1);
        Grid.SetColumn(ClearButton, 2);
        Grid.SetColumn(CloseButton, 3);
        headerGrid.Children.Add(MarkAllButton);
        headerGrid.Children.Add(ClearButton);
        headerGrid.Children.Add(CloseButton);
        var header = new Border
        {
            Child = headerGrid,
            Padding = new Thickness(16, 10, 8, 10),
            Background = SplitPaneHost.Brush("SurfaceBrush", Color.FromRgb(0x20, 0x20, 0x2E)),
            CornerRadius = new CornerRadius(12, 0, 0, 0),
        };
        DockPanel.SetDock(header, Dock.Top);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _rows,
        };
        Child = new DockPanel { LastChildFill = true, Children = { header, scroll } };

        _service.Notifications.CollectionChanged += (_, _) => MarkDirty();
        _service.UnreadCountChanged += MarkDirty;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsVisible && _dirty)
                Rebuild();
        };
        Rebuild();
    }

    public Button MarkAllButton { get; }
    public Button ClearButton { get; }
    public Button CloseButton { get; }

    /// <summary>The close button was clicked.</summary>
    public event Action? CloseRequested;

    /// <summary>An entry was clicked: go to its pane (it was marked read already).</summary>
    public event Action<TerminalNotification>? NavigateRequested;

    /// <summary>One element per shown entry, newest first (Tag = <see cref="TerminalNotification"/>). For tests.</summary>
    public IReadOnlyList<Control> RowElements => _rowElements;

    public string SummaryText => _summary.Text ?? "";

    private void MarkDirty()
    {
        _dirty = true;
        if (!IsVisible || _rebuildQueued)
            return;
        // One rebuild per batch (e.g. "Mark all read" + the collection change), after it.
        _rebuildQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _rebuildQueued = false;
            if (IsVisible && _dirty)
                Rebuild();
        }, DispatcherPriority.Background);
    }

    /// <summary>Rebuilds the list now (UI thread).</summary>
    public void Rebuild()
    {
        _dirty = false;
        _rows.Children.Clear();
        _rowElements.Clear();
        var items = _service.Notifications.Take(MaxRows).ToList();
        var unread = _service.UnreadCount;
        _summary.Text = items.Count == 0 ? "" : unread == 0 ? "All read" : unread == 1 ? "1 unread" : $"{unread} unread";
        MarkAllButton.IsEnabled = unread > 0;
        ClearButton.IsEnabled = items.Count > 0;
        if (items.Count == 0)
        {
            _rows.Children.Add(_empty);
            return;
        }
        foreach (var notification in items)
        {
            var row = BuildRow(notification);
            _rowElements.Add(row);
            _rows.Children.Add(row);
        }
    }

    /// <summary>What clicking an entry does: mark it read and ask to go to its pane.</summary>
    public void Activate(TerminalNotification notification)
    {
        _service.MarkAsRead(notification.Id);
        NavigateRequested?.Invoke(notification);
    }

    private Control BuildRow(TerminalNotification n)
    {
        var kind = KindGlyph(n);
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (!n.IsRead)
            titleLine.Children.Add(new TextBlock { Text = "●", FontSize = 9, Foreground = SplitPaneHost.Brush("NotificationBrush", Color.FromRgb(0x5B, 0x8D, 0xEF)), VerticalAlignment = VerticalAlignment.Center });
        titleLine.Children.Add(new TextBlock { Text = kind, FontSize = 11, Foreground = Dim, VerticalAlignment = VerticalAlignment.Center });
        titleLine.Children.Add(new TextBlock
        {
            Text = n.Title,
            FontSize = 12,
            FontWeight = n.IsRead ? FontWeight.Normal : FontWeight.SemiBold,
            Foreground = Fg,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var text = new StackPanel { Spacing = 3 };
        text.Children.Add(titleLine);
        var location = _location(n);
        if (!string.IsNullOrEmpty(location))
            text.Children.Add(new TextBlock { Text = location, FontSize = 10, Foreground = Dim, TextTrimming = TextTrimming.CharacterEllipsis });
        if (!string.IsNullOrWhiteSpace(n.Body))
        {
            text.Children.Add(new TextBlock
            {
                Text = n.Body,
                FontSize = 11,
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        text.Children.Add(new TextBlock
        {
            Text = n.Timestamp.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            FontSize = 10,
            Foreground = Dim,
            Opacity = 0.7,
        });

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(text);
        if (!n.IsRead)
        {
            var markRead = FlatButton.Create("✓", Dim, Hover, 11, new Thickness(5, 1, 5, 1));
            markRead.VerticalAlignment = VerticalAlignment.Top;
            ToolTip.SetTip(markRead, "Mark as read");
            AutomationProperties.SetName(markRead, "Mark as read");
            markRead.Click += (_, e) =>
            {
                e.Handled = true;
                _service.MarkAsRead(n.Id);
            };
            Grid.SetColumn(markRead, 1);
            grid.Children.Add(markRead);
        }

        var border = new Border
        {
            Child = grid,
            Tag = n,
            Padding = new Thickness(16, 8, 8, 8),
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Focusable = true,
        };
        ToolTip.SetTip(border, string.IsNullOrEmpty(n.PaneId) ? "Go to this workspace" : "Go to this pane");
        AutomationProperties.SetName(border, $"{(n.IsRead ? "" : "Unread: ")}{KindLabel(n)}: {n.Title}{(string.IsNullOrEmpty(location) ? "" : ", " + location)}");
        var hover = SplitPaneHost.Brush("SidebarItemHoverBrush", Color.FromRgb(0x22, 0x22, 0x30));
        border.PointerEntered += (_, _) => border.Background = hover;
        border.PointerExited += (_, _) => border.Background = Brushes.Transparent;
        border.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || e.Handled)
                return;
            e.Handled = true;
            Activate(n);
        };
        border.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space)
            {
                e.Handled = true;
                Activate(n);
            }
        };
        return border;
    }

    /// <summary>Question "?", update "ℹ", anything else "✉" (same marks as the agent timeline).</summary>
    internal static string KindGlyph(TerminalNotification n) =>
        n.Ask || n.Options != null || n.Menu != null ? "?" : n.IsUpdate ? "ℹ" : "✉";

    private static string KindLabel(TerminalNotification n) =>
        n.Ask || n.Options != null || n.Menu != null ? "Question" : n.IsUpdate ? "Update" : "Notification";

    private static Button HeaderButton(string text, string tooltip)
    {
        var button = FlatButton.Create(text, Dim, Hover, 11, new Thickness(8, 3, 8, 3));
        button.Margin = new Thickness(4, 0, 0, 0);
        button.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(button, tooltip);
        AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private static IBrush Hover => SplitPaneHost.Brush("SidebarItemHoverBrush", Color.FromRgb(0x22, 0x22, 0x30));

    /// <summary>The theme's overlay color, made opaque: terminal text must not show through the list.</summary>
    private static IBrush OpaqueOverlay() =>
        SplitPaneHost.Brush("OverlayBackgroundBrush", Color.FromRgb(0x14, 0x14, 0x14)) is ISolidColorBrush solid
            ? new SolidColorBrush(Color.FromRgb(solid.Color.R, solid.Color.G, solid.Color.B))
            : new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x14));

    private static IBrush Fg => SplitPaneHost.Brush("ForegroundBrush", Color.FromRgb(0xE4, 0xE4, 0xEF));
    private static IBrush Dim => SplitPaneHost.Brush("ForegroundDimBrush", Color.FromRgb(0x9A, 0x9A, 0xB0));
}
