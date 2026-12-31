using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Views;

/// <summary>Appearance → Pane header: background / title colors of the strip at the top of each pane.</summary>
public partial class SettingsWindow
{
    private bool _suppressPaneHeaderEvents;

    private void LoadPaneHeaderSettings(ShepherdSettings s)
    {
        _suppressPaneHeaderEvents = true;
        PaneHeaderBackgroundHexBox.Text = NormalizeHexColor(s.PaneHeaderBackground) ?? "";
        PaneHeaderForegroundHexBox.Text = NormalizeHexColor(s.PaneHeaderForeground) ?? "";
        _suppressPaneHeaderEvents = false;
        RefreshPaneHeaderPreview();
    }

    private void SavePaneHeaderSettings(ShepherdSettings s)
    {
        // Empty or invalid = the default (theme background, automatic text color).
        s.PaneHeaderBackground = NormalizeHexColor(PaneHeaderBackgroundHexBox.Text) ?? "";
        s.PaneHeaderForeground = NormalizeHexColor(PaneHeaderForegroundHexBox.Text) ?? "";
    }

    private PaneHeaderOptions PaneHeaderDraft() => PaneHeaderOptions.FromSettings(new ShepherdSettings
    {
        PaneHeaderBackground = PaneHeaderBackgroundHexBox.Text,
        PaneHeaderForeground = PaneHeaderForegroundHexBox.Text,
    });

    private void RefreshPaneHeaderPreview()
    {
        var draft = PaneHeaderDraft();
        var themeBackground = TryFindResource("SidebarItemHoverBrush") as SolidColorBrush;
        var themeTitle = TryFindResource("ForegroundBrush") as Brush ?? Brushes.White;
        var background = draft.Background ?? themeBackground?.Color ?? Colors.Black;
        PaneHeaderPreview.Background = draft.Background is { } bg ? new SolidColorBrush(bg) : (Brush?)themeBackground ?? Brushes.Black;
        PaneHeaderPreviewText.Foreground = draft.IsDefault ? themeTitle : new SolidColorBrush(draft.TitleOn(background));
    }

    private void PaneHeaderHexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_suppressPaneHeaderEvents)
            RefreshPaneHeaderPreview();
    }

    private void PickPaneHeaderBackground_Click(object sender, RoutedEventArgs e) => PickPaneHeaderColor(PaneHeaderBackgroundHexBox);

    private void PickPaneHeaderForeground_Click(object sender, RoutedEventArgs e) => PickPaneHeaderColor(PaneHeaderForegroundHexBox);

    private void PickPaneHeaderColor(TextBox box)
    {
        var initial = box.Text.Length > 0 ? box.Text
            : ((PaneHeaderPreview.Background as SolidColorBrush)?.Color is { } c ? $"#FF{c.R:X2}{c.G:X2}{c.B:X2}" : "");
        var picked = PickColor(initial);
        if (!string.Equals(picked, initial, StringComparison.OrdinalIgnoreCase) && NormalizeHexColor(picked) is { } hex)
            box.Text = hex;
    }

    private void ResetPaneHeaderColors_Click(object sender, RoutedEventArgs e)
    {
        PaneHeaderBackgroundHexBox.Text = "";
        PaneHeaderForegroundHexBox.Text = "";
    }
}
