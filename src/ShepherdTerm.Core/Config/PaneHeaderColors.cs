using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Core.Config;

/// <summary>
/// Settings → Appearance → Pane header (<see cref="ShepherdSettings.PaneHeaderBackground"/> /
/// <see cref="ShepherdSettings.PaneHeaderForeground"/>), shared by the WPF and Avalonia apps: the
/// strip at the top of each pane and the sticky command header. Null = the theme-derived look.
/// Only the background and the title color change; status accents, "!" and pulse are the apps'
/// own and stay as they are (color-blind cues).
/// </summary>
public sealed record PaneHeaderColors(TerminalColor? Background, TerminalColor? Foreground)
{
    public static PaneHeaderColors Default { get; } = new(null, null);

    public bool IsDefault => Background == null && Foreground == null;

    /// <summary>Empty or invalid values = the default (hand-edited values without "#" still work).</summary>
    public static PaneHeaderColors FromSettings(ShepherdSettings s) =>
        new(ParseOrNull(s.PaneHeaderBackground), ParseOrNull(s.PaneHeaderForeground));

    /// <summary>The title color on <paramref name="background"/>: the user's choice, else automatic contrast.</summary>
    public TerminalColor TitleOn(TerminalColor background) => Foreground ?? ContrastOn(background);

    /// <summary>Near-black (#111827) on light backgrounds, white on dark ones (same rule as the status glyphs).</summary>
    public static TerminalColor ContrastOn(TerminalColor background)
    {
        var luminance = (0.299 * background.R + 0.587 * background.G + 0.114 * background.B) / 255.0;
        return luminance > 0.6 ? new TerminalColor(0x11, 0x18, 0x27) : new TerminalColor(0xFF, 0xFF, 0xFF);
    }

    private static TerminalColor? ParseOrNull(string? hex) =>
        TerminalThemes.TryParseHexColor(hex, out var c) ? new TerminalColor(c.R, c.G, c.B) : null;
}
