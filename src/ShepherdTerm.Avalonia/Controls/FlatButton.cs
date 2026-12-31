using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>
/// A flat button template that only uses the button's own Background/BorderBrush/Foreground: the
/// Fluent template repaints hover, pressed and disabled states with theme brushes (a disabled icon
/// button became a grey box). Used by the code-only panels (quick keys, dashboard, notifications).
/// </summary>
public static class FlatButton
{
    public static readonly FuncControlTemplate<Button> Template = new((button, _) => new ContentPresenter
    {
        Name = "PART_ContentPresenter",
        [!ContentPresenter.ContentProperty] = button[!ContentControl.ContentProperty],
        [!ContentPresenter.BackgroundProperty] = button[!TemplatedControl.BackgroundProperty],
        [!ContentPresenter.BorderBrushProperty] = button[!TemplatedControl.BorderBrushProperty],
        [!ContentPresenter.BorderThicknessProperty] = button[!TemplatedControl.BorderThicknessProperty],
        [!ContentPresenter.CornerRadiusProperty] = button[!TemplatedControl.CornerRadiusProperty],
        [!ContentPresenter.PaddingProperty] = button[!TemplatedControl.PaddingProperty],
        [!ContentPresenter.ForegroundProperty] = button[!TemplatedControl.ForegroundProperty],
        [!ContentPresenter.HorizontalContentAlignmentProperty] = button[!ContentControl.HorizontalContentAlignmentProperty],
        [!ContentPresenter.VerticalContentAlignmentProperty] = button[!ContentControl.VerticalContentAlignmentProperty],
    });

    /// <summary>
    /// A transparent text/icon button with a hover background and a dimmed disabled state.
    /// </summary>
    public static Button Create(string content, IBrush foreground, IBrush hover, double fontSize, Thickness padding)
    {
        var button = new Button
        {
            Content = content,
            Template = Template,
            FontSize = fontSize,
            Padding = padding,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Foreground = foreground,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        button.PointerEntered += (_, _) => button.Background = button.IsEnabled ? hover : Brushes.Transparent;
        button.PointerExited += (_, _) => button.Background = Brushes.Transparent;
        button.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsEnabledProperty)
                button.Opacity = button.IsEnabled ? 1.0 : 0.4;
        };
        return button;
    }
}
