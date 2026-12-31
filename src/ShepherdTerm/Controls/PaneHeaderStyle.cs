using System.Windows.Controls;
using System.Windows.Media;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Controls;

/// <summary>
/// User colors for the strip at the top of each pane (title, status badge, close button) and the
/// sticky command header. Null = today's theme-derived look.
/// </summary>
public sealed record PaneHeaderOptions
{
    public Color? Background { get; init; }
    /// <summary>Title color; null = black or white, whichever reads better on <see cref="Background"/>.</summary>
    public Color? Foreground { get; init; }

    public bool IsDefault => Background == null && Foreground == null;

    /// <summary>Parsing and the contrast rule live in Core (<see cref="PaneHeaderColors"/>, shared with the Avalonia app).</summary>
    public static PaneHeaderOptions FromSettings(ShepherdSettings s)
    {
        var colors = PaneHeaderColors.FromSettings(s);
        return new() { Background = ToColor(colors.Background), Foreground = ToColor(colors.Foreground) };
    }

    /// <summary>The title color on <paramref name="background"/>: the user's choice, else automatic contrast.</summary>
    public Color TitleOn(Color background) =>
        Foreground ?? ToColor(PaneHeaderColors.ContrastOn(new Core.Terminal.TerminalColor(background.R, background.G, background.B)))!.Value;

    private static Color? ToColor(Core.Terminal.TerminalColor? c) => c is { } v ? Color.FromRgb(v.R, v.G, v.B) : null;
}

/// <summary>The current <see cref="PaneHeaderOptions"/> (UI thread). Pane containers re-apply on <see cref="Changed"/>.</summary>
public static class PaneHeaderSettings
{
    public static PaneHeaderOptions Current { get; private set; } = new();

    public static event Action? Changed;

    public static void Set(PaneHeaderOptions options)
    {
        if (Current == options)
            return;
        Current = options;
        Changed?.Invoke();
    }
}

/// <summary>
/// Colors one pane header. Only the background and the title/close-button foregrounds change: the
/// 2 px status accent under the header (<see cref="PaneActivityChrome"/>, the header's bottom
/// border) and the status badge are untouched, so the "!" and the pulse show on any color.
/// </summary>
public sealed class PaneHeaderStyle
{
    private readonly Border _header;
    private readonly TextBlock _title;
    private readonly Control? _close;
    private readonly Brush _defaultBackground;
    private readonly Brush _defaultTitle;
    private readonly Brush? _defaultClose;

    public PaneHeaderStyle(Border header, TextBlock title, Control? close)
    {
        _header = header;
        _title = title;
        _close = close;
        _defaultBackground = header.Background;
        _defaultTitle = title.Foreground;
        _defaultClose = close?.Foreground;
    }

    public void Apply(PaneHeaderOptions o)
    {
        if (o.IsDefault)
        {
            _header.Background = _defaultBackground;
            _title.Foreground = _defaultTitle;
            if (_close != null)
                _close.Foreground = _defaultClose;
            return;
        }

        var background = o.Background ?? (_defaultBackground as SolidColorBrush)?.Color ?? Colors.Black;
        _header.Background = o.Background is { } bg ? Frozen(new SolidColorBrush(bg)) : _defaultBackground;
        var title = o.TitleOn(background);
        _title.Foreground = Frozen(new SolidColorBrush(title));
        if (_close != null)
            _close.Foreground = Frozen(new SolidColorBrush(title) { Opacity = 0.75 });
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
