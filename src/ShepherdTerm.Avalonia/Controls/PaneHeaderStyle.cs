using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>
/// The current pane header colors (Settings → Appearance → Pane header; UI thread). Set from the
/// settings by the main window; <see cref="SplitPaneHost"/> re-applies to open panes on <see cref="Changed"/>.
/// </summary>
public static class PaneHeaderSettings
{
    public static PaneHeaderColors Current { get; private set; } = PaneHeaderColors.Default;

    public static event Action? Changed;

    public static void Set(PaneHeaderColors colors)
    {
        if (Current == colors)
            return;
        Current = colors;
        Changed?.Invoke();
    }

    public static Color ToColor(TerminalColor c) => Color.FromRgb(c.R, c.G, c.B);
}

/// <summary>
/// Colors one pane header (port of the WPF PaneHeaderStyle). Only the background and the
/// title/close-button foregrounds change: the 2 px status accent under the header
/// (<see cref="PaneActivityChrome"/>, the header's bottom border) and the status badge are
/// untouched, so the "!" and the pulse show on any color.
/// </summary>
public sealed class PaneHeaderStyle
{
    private readonly Border _header;
    private readonly TextBlock _title;
    private readonly TemplatedControl? _close;
    private readonly IBrush? _defaultBackground;
    private readonly IBrush? _defaultTitle;
    private readonly IBrush? _defaultClose;

    public PaneHeaderStyle(Border header, TextBlock title, TemplatedControl? close)
    {
        _header = header;
        _title = title;
        _close = close;
        _defaultBackground = header.Background;
        _defaultTitle = title.Foreground;
        _defaultClose = close?.Foreground;
    }

    public void Apply(PaneHeaderColors colors)
    {
        if (colors.IsDefault)
        {
            _header.Background = _defaultBackground;
            _title.Foreground = _defaultTitle;
            if (_close != null)
                _close.Foreground = _defaultClose;
            return;
        }

        var themeBackground = (_defaultBackground as ISolidColorBrush)?.Color ?? Colors.Black;
        var background = colors.Background ?? new TerminalColor(themeBackground.R, themeBackground.G, themeBackground.B);
        _header.Background = colors.Background is { } custom ? new SolidColorBrush(PaneHeaderSettings.ToColor(custom)) : _defaultBackground;
        var title = PaneHeaderSettings.ToColor(colors.TitleOn(background));
        _title.Foreground = new SolidColorBrush(title);
        if (_close != null)
            _close.Foreground = new SolidColorBrush(title, 0.75);
    }
}
