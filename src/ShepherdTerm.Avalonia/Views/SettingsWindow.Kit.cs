using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// Small building blocks shared by the code-only dialogs (Settings, layout presets, history, logs…):
/// theme brushes with fallbacks (so the dialogs also render in headless tests), the WPF Settings
/// "card" and "label | control" row look, and modal message / confirm boxes (Avalonia has no MessageBox).
/// </summary>
internal static class SettingsKit
{
    public const double LabelWidth = 160;

    public static IBrush Brush(string key, Color fallback) =>
        global::Avalonia.Application.Current?.TryGetResource(key, global::Avalonia.Application.Current.ActualThemeVariant, out var value) == true && value is IBrush brush
            ? brush
            : new SolidColorBrush(fallback);

    public static IBrush Foreground => Brush("ForegroundBrush", Color.FromRgb(0xE2, 0xE2, 0xE9));
    public static IBrush ForegroundDim => Brush("ForegroundDimBrush", Color.FromRgb(0x8B, 0x8B, 0xA0));
    public static IBrush Background => Brush("BackgroundBrush", Color.FromRgb(0x0F, 0x0F, 0x0F));
    public static IBrush CardBackground => new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A));
    public static IBrush Border => Brush("BorderBrush", Color.FromRgb(0x2A, 0x2A, 0x3C));
    public static IBrush Accent => Brush("AccentBrush", Color.FromRgb(0x81, 0x8C, 0xF8));

    /// <summary>Warnings and errors: orange (never red-vs-green; the user is red/green colour-blind), always with text.</summary>
    public static IBrush Warning => new SolidColorBrush(Color.FromRgb(0xFB, 0x92, 0x3C));

    public static TextBlock Title(string text, double size = 18) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = FontWeight.SemiBold,
        Foreground = Foreground,
        Margin = new Thickness(0, 0, 0, size >= 18 ? 16 : 4),
    };

    public static TextBlock Hint(string text, double size = 12) => new()
    {
        Text = text,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap,
        Foreground = ForegroundDim,
        Margin = new Thickness(0, 0, 0, 10),
    };

    public static TextBlock Label(string text) => new()
    {
        Text = text,
        FontSize = 13,
        Foreground = ForegroundDim,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 12, 0),
    };

    /// <summary>"Label | control" in the WPF Settings layout (160 px label column).</summary>
    public static Grid Row(string label, Control content, double bottom = 10)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions($"{LabelWidth},*"), Margin = new Thickness(0, 0, 0, bottom) };
        var text = Label(label);
        grid.Children.Add(text);
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
        if (content is not TextBlock && label.Length > 0)
            global::Avalonia.Automation.AutomationProperties.SetName(content, label);
        return grid;
    }

    /// <summary>A WPF-Settings style card (dark rounded panel) with a title, a description and rows.</summary>
    public static Border Card(string title, string? description, params Control[] children)
    {
        var panel = new StackPanel();
        panel.Children.Add(Title(title, 14));
        if (!string.IsNullOrEmpty(description))
            panel.Children.Add(Hint(description));
        foreach (var child in children)
            panel.Children.Add(child);
        return new Border
        {
            Background = CardBackground,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = panel,
        };
    }

    public static CheckBox Check(string content) => new() { Content = content, Foreground = Foreground };

    public static TextBox Text(string? text = null, double? width = null)
    {
        var box = new TextBox { Text = text ?? "", MinHeight = 28, Padding = new Thickness(6, 4) };
        if (width is { } w)
        {
            box.Width = w;
            box.HorizontalAlignment = HorizontalAlignment.Left;
        }
        return box;
    }

    public static Button Button(string text, bool accent = false)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(12, 5),
            Margin = new Thickness(0, 0, 8, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (accent)
        {
            button.Background = Accent;
            button.Foreground = Brushes.White;
        }
        return button;
    }

    public static StackPanel Horizontal(params Control[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        foreach (var child in children)
            panel.Children.Add(child);
        return panel;
    }

    /// <summary>Dense list rows (Fluent's default ListBoxItem padding is meant for touch).</summary>
    public static T Compact<T>(T list, double vertical = 4, double horizontal = 10) where T : ListBox
    {
        list.Background ??= Brush("SurfaceBrush", Color.FromRgb(0x14, 0x14, 0x20));
        list.Styles.Add(new global::Avalonia.Styling.Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new global::Avalonia.Styling.Setter(TemplatedControl.PaddingProperty, new Thickness(horizontal, vertical)),
                new global::Avalonia.Styling.Setter(Layoutable.MinHeightProperty, 0.0),
            },
        });
        return list;
    }

    /// <summary>A code-only dialog window with the app's dark look.</summary>
    public static void StyleDialog(Window window, string title, double width, double? height = null)
    {
        window.Title = title;
        window.Width = width;
        if (height is { } h)
            window.Height = h;
        else
            window.SizeToContent = SizeToContent.Height;
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        window.ShowInTaskbar = false;
        window.Background = Background;
        window.Foreground = Foreground;
    }

    /// <summary>"#RRGGBB" / "RRGGBB" / "#AARRGGBB" → "#AARRGGBB" (upper case), null when invalid (same rules as WPF Settings).</summary>
    public static string? NormalizeHexColor(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var value = text.Trim();
        if (!value.StartsWith('#'))
            value = "#" + value;
        if (value.Length == 7)
            value = "#FF" + value[1..];
        if (value.Length != 9)
            return null;
        return TerminalThemes.TryParseHexColor(value, out _) ? value.ToUpperInvariant() : null;
    }

    public static Color? ParseColor(string? text) =>
        NormalizeHexColor(text) is { } hex && TerminalThemes.TryParseHexColor(hex, out var c)
            ? Color.FromRgb(c.R, c.G, c.B)
            : null;

    /// <summary>Black or white, whichever reads better on <paramref name="background"/>.</summary>
    public static IBrush ReadableOn(Color background)
    {
        double luminance = (0.2126 * background.R + 0.7152 * background.G + 0.0722 * background.B) / 255;
        return luminance > 0.55 ? Brushes.Black : Brushes.White;
    }

    // ── Modal message boxes ──────────────────────────────────────

    public static Task ShowMessageAsync(Window? owner, string title, string message) =>
        ShowBoxAsync(owner, title, message, ["OK"]);

    public static async Task<bool> ConfirmAsync(Window? owner, string title, string message, string yes = "Yes", string no = "No") =>
        await ShowBoxAsync(owner, title, message, [yes, no]) == yes;

    private static async Task<string?> ShowBoxAsync(Window? owner, string title, string message, string[] buttons)
    {
        var box = new Window();
        StyleDialog(box, title, 420);
        box.CanResize = false;
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        for (int i = 0; i < buttons.Length; i++)
        {
            var label = buttons[i];
            var b = Button(label, accent: i == 0);
            b.MinWidth = 80;
            b.IsDefault = i == 0;
            b.IsCancel = i == buttons.Length - 1;
            b.Click += (_, _) => box.Close(label);
            row.Children.Add(b);
        }
        box.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Foreground = Foreground },
                row,
            },
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                box.Close(buttons[^1]);
        };
        if (owner == null || !owner.IsVisible)
        {
            box.Show();
            return null;
        }
        return await box.ShowDialog<string?>(owner);
    }
}
