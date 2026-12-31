using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>Appearance → Pane header: background / title colors of the strip at the top of each pane (port of the WPF row).</summary>
public sealed partial class SettingsWindow
{
    internal readonly TextBox PaneHeaderBackgroundBox = SettingsKit.Text(width: 110);
    internal readonly TextBox PaneHeaderForegroundBox = SettingsKit.Text(width: 110);
    internal readonly Border PaneHeaderPreview = new() { Width = 120, Height = 22, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(6, 0) };
    internal readonly TextBlock PaneHeaderPreviewText = new() { Text = "Pane title", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };

    private Control BuildPaneHeaderRow()
    {
        PaneHeaderPreview.BorderBrush = SettingsKit.Border;
        PaneHeaderPreview.Child = PaneHeaderPreviewText;
        ToolTip.SetTip(PaneHeaderPreview, "Preview of the pane header");
        ToolTip.SetTip(PaneHeaderBackgroundBox, "Background color (#RRGGBB). Empty = theme default.");
        ToolTip.SetTip(PaneHeaderForegroundBox, "Title color (#RRGGBB). Empty = black or white, whichever reads better.");
        global::Avalonia.Automation.AutomationProperties.SetName(PaneHeaderBackgroundBox, "Pane header background color");
        global::Avalonia.Automation.AutomationProperties.SetName(PaneHeaderForegroundBox, "Pane header text color");
        PaneHeaderBackgroundBox.Margin = new Thickness(0, 0, 8, 0);
        PaneHeaderForegroundBox.Margin = new Thickness(0, 0, 8, 0);
        PaneHeaderBackgroundBox.TextChanged += (_, _) => RefreshPaneHeaderPreview();
        PaneHeaderForegroundBox.TextChanged += (_, _) => RefreshPaneHeaderPreview();

        var pickBackground = SettingsKit.Button("Pick");
        pickBackground.Click += async (_, _) => await PickPaneHeaderColorAsync(PaneHeaderBackgroundBox);
        var reset = SettingsKit.Button("Reset");
        ToolTip.SetTip(reset, "Back to the theme's header color and automatic text color");
        reset.Click += (_, _) => ResetPaneHeaderColors();
        var pickForeground = SettingsKit.Button("Pick");
        pickForeground.Click += async (_, _) => await PickPaneHeaderColorAsync(PaneHeaderForegroundBox);

        var textLabel = new TextBlock { Text = "Text", FontSize = 12, Foreground = SettingsKit.ForegroundDim, VerticalAlignment = VerticalAlignment.Center, Width = 128 };
        var second = SettingsKit.Horizontal(textLabel, PaneHeaderForegroundBox, pickForeground);
        second.Margin = new Thickness(0, 6, 0, 0);
        var panel = new StackPanel
        {
            Children =
            {
                SettingsKit.Horizontal(PaneHeaderPreview, PaneHeaderBackgroundBox, pickBackground, reset),
                second,
                SettingsKit.Hint("Also colors the sticky command header. Empty = theme default; the agent status line, \"!\" and pulse stay visible on any color.", 11),
            },
        };
        return SettingsKit.Row("Pane header", panel);
    }

    private void LoadPaneHeaderSettings(ShepherdSettings s)
    {
        PaneHeaderBackgroundBox.Text = SettingsKit.NormalizeHexColor(s.PaneHeaderBackground) ?? "";
        PaneHeaderForegroundBox.Text = SettingsKit.NormalizeHexColor(s.PaneHeaderForeground) ?? "";
        RefreshPaneHeaderPreview();
    }

    private void SavePaneHeaderSettings(ShepherdSettings s)
    {
        // Empty or invalid = the default (theme background, automatic text color).
        s.PaneHeaderBackground = SettingsKit.NormalizeHexColor(PaneHeaderBackgroundBox.Text) ?? "";
        s.PaneHeaderForeground = SettingsKit.NormalizeHexColor(PaneHeaderForegroundBox.Text) ?? "";
    }

    private PaneHeaderColors PaneHeaderDraft() => PaneHeaderColors.FromSettings(new ShepherdSettings
    {
        PaneHeaderBackground = PaneHeaderBackgroundBox.Text ?? "",
        PaneHeaderForeground = PaneHeaderForegroundBox.Text ?? "",
    });

    private void RefreshPaneHeaderPreview()
    {
        var draft = PaneHeaderDraft();
        var themeBackground = SettingsKit.Brush("SidebarItemHoverBrush", Color.FromRgb(0x1A, 0x1A, 0x2E));
        var background = draft.Background is { } bg ? PaneHeaderSettings.ToColor(bg) : (themeBackground as ISolidColorBrush)?.Color ?? Colors.Black;
        PaneHeaderPreview.Background = draft.Background != null ? new SolidColorBrush(background) : themeBackground;
        PaneHeaderPreviewText.Foreground = draft.IsDefault
            ? SettingsKit.Foreground
            : new SolidColorBrush(PaneHeaderSettings.ToColor(draft.TitleOn(new Core.Terminal.TerminalColor(background.R, background.G, background.B))));
    }

    private async Task PickPaneHeaderColorAsync(TextBox box)
    {
        var initial = box.Text is { Length: > 0 } text ? text
            : (PaneHeaderPreview.Background as ISolidColorBrush)?.Color is { } c ? $"#FF{c.R:X2}{c.G:X2}{c.B:X2}" : "";
        var picked = await PickColorAsync(initial);
        if (!string.Equals(picked, initial, StringComparison.OrdinalIgnoreCase) && SettingsKit.NormalizeHexColor(picked) is { } hex)
            box.Text = hex;
    }

    internal void ResetPaneHeaderColors()
    {
        PaneHeaderBackgroundBox.Text = "";
        PaneHeaderForegroundBox.Text = "";
    }
}
