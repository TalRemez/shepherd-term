using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Avalonia.Terminal;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// The keyboard shortcuts (same table as the WPF Settings → Keyboard page), labelled for the platform
/// (<see cref="Shortcuts.Label"/>: "Ctrl+Shift+D" on Windows/Linux, "⇧⌘D" on macOS). Shown in its
/// own window (palette: "Keyboard Shortcuts") and in Settings → Keyboard.
/// </summary>
public sealed class ShortcutsWindow : Window
{
    public sealed record Entry(string Group, string Keys, string Description);

    /// <summary>Every app shortcut, grouped. Keys are platform labels.</summary>
    public static IReadOnlyList<Entry> All { get; } = Build();

    private static List<Entry> Build()
    {
        static string L(string key, bool shift = false, bool alt = false) => Shortcuts.Label(key, shift, alt);
        var arrows = Shortcuts.IsMac ? "⌥⌘ Arrow" : "Ctrl+Alt+Arrow";
        return
        [
            new("Workspaces", L("N"), "New workspace"),
            new("Workspaces", L("1–8"), "Jump to workspace"),
            new("Workspaces", L("9"), "Last workspace"),
            new("Workspaces", L("W", shift: true), "Close workspace"),
            new("Workspaces", L("R", shift: true), "Rename workspace"),
            new("Tabs", L("T"), "New tab"),
            new("Tabs", L("Tab"), "Next tab"),
            new("Tabs", L("Tab", shift: true), "Previous tab"),
            new("Tabs", L("]", shift: true), "Next tab"),
            new("Tabs", L("[", shift: true), "Previous tab"),
            new("Panes", L("D"), "Split right"),
            new("Panes", L("D", shift: true), "Split down"),
            new("Panes", L("W"), "Close pane"),
            new("Panes", arrows, "Focus next / previous pane"),
            new("Panes", L("Z", shift: true), "Zoom pane toggle"),
            new("View", L("B"), "Toggle sidebar"),
            new("View", L("I"), "Notification panel"),
            new("View", L("U", shift: true), "Jump to latest unread"),
            new("View", L("F", shift: true), "Search in terminal"),
            new("View", L("F", alt: true), "Search all panes"),
            new("View", L("G", shift: true), "Agent dashboard"),
            new("App", L("P", shift: true), "Command palette"),
            new("App", L(","), "Settings"),
            new("History & logs", L("H", alt: true), "Command history picker"),
            new("History & logs", L("H", shift: true), "Type the last command (no Enter)"),
            new("History & logs", L("L", shift: true), "Command logs"),
            new("History & logs", L("V", shift: true), "Session vault"),
        ];
    }

    public ShortcutsWindow()
    {
        SettingsKit.StyleDialog(this, "Keyboard Shortcuts", 520, 600);
        var close = SettingsKit.Button("Close", accent: true);
        close.IsDefault = true;
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        close.Click += (_, _) => Close();
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 8, 16, 12), Children = { close } };
        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = BuildTable(), Padding = new Thickness(20, 16) });
        Content = root;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
        };
    }

    /// <summary>The grouped "keys | description" table.</summary>
    public static Control BuildTable()
    {
        var panel = new StackPanel();
        foreach (var group in All.GroupBy(e => e.Group))
        {
            panel.Children.Add(new TextBlock
            {
                Text = group.Key,
                FontWeight = FontWeight.SemiBold,
                FontSize = 12,
                Foreground = SettingsKit.Accent,
                Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 12, 0, 6),
            });
            foreach (var entry in group)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("210,*"), Margin = new Thickness(0, 0, 0, 4) };
                var keys = new Border
                {
                    Background = SettingsKit.CardBackground,
                    BorderBrush = SettingsKit.Border,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock { Text = entry.Keys, FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"), FontSize = 12, Foreground = SettingsKit.Foreground },
                };
                row.Children.Add(keys);
                var description = new TextBlock { Text = entry.Description, Foreground = SettingsKit.Foreground, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                Grid.SetColumn(description, 1);
                row.Children.Add(description);
                panel.Children.Add(row);
            }
        }
        return panel;
    }
}
