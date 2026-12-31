using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Core.Config;

/// <summary>
/// Reads Ghostty configuration files for themes, fonts, and colors.
/// Ghostty config format: key = value, one per line, # for comments.
/// Paths: %USERPROFILE%\.config\ghostty\config (primary),
/// %APPDATA%\ghostty\config (fallback); macOS/Linux: $XDG_CONFIG_HOME/ghostty/config
/// (default ~/.config/ghostty/config), on macOS then ~/Library/Application Support/com.mitchellh.ghostty/config.
/// </summary>
public class GhosttyConfigReader
{
    private static readonly string[] ConfigPaths = ConfigPathsFor(ShepherdInstance.Current);

    /// <summary>
    /// The user's Ghostty config files; a Shepherd Term instance with its own data folder (<c>STERM_HOME</c>)
    /// reads only <c>&lt;home&gt;\ghostty\config</c>, so it doesn't pick up the user's fonts and theme.
    /// </summary>
    public static string[] ConfigPathsFor(ShepherdInstance instance) => ConfigPathsFor(instance, Environment.GetEnvironmentVariable);

    /// <summary><see cref="ConfigPathsFor(ShepherdInstance)"/> with an injected environment (HOME / XDG_CONFIG_HOME on macOS/Linux).</summary>
    public static string[] ConfigPathsFor(ShepherdInstance instance, Func<string, string?> environment)
    {
        if (!instance.IsDefaultHome)
            return [instance.PathFor("ghostty", "config")];
        if (instance.Os == Platform.OsKind.Windows)
        {
            return
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "ghostty", "config"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ghostty", "config"),
            ];
        }

        var os = instance.Os;
        var home = environment("HOME") is { Length: > 0 } h ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var xdg = environment("XDG_CONFIG_HOME");
        var configRoot = !string.IsNullOrEmpty(xdg) && xdg.StartsWith('/') ? xdg : Platform.HostOs.Join(os, home, ".config");
        var paths = new List<string> { Platform.HostOs.Join(os, configRoot, "ghostty", "config") };
        if (os == Platform.OsKind.MacOS)
            paths.Add(Platform.HostOs.Join(os, home, "Library", "Application Support", "com.mitchellh.ghostty", "config"));
        return [.. paths];
    }

    /// <summary>True when the user has a Ghostty config file (it then takes precedence over the Shepherd Term theme).</summary>
    public static bool HasConfigFile() => ConfigPaths.Any(File.Exists);

    /// <summary>
    /// Reads the Ghostty configuration and returns a theme.
    /// Falls back to defaults if no config file is found.
    /// </summary>
    public static GhosttyTheme ReadConfig()
    {
        var theme = new GhosttyTheme();

        foreach (var path in ConfigPaths)
        {
            if (!File.Exists(path)) continue;

            try
            {
                ParseConfigFile(path, theme);
                return theme;
            }
            catch
            {
                // Continue to next path
            }
        }

        return theme;
    }

    private static void ParseConfigFile(string path, GhosttyTheme theme) =>
        ParseLines(File.ReadLines(path), theme);

    /// <summary>
    /// Parses Ghostty config text (key = value lines) into <paramref name="theme"/> (or a new
    /// default theme) and returns it.
    /// </summary>
    public static GhosttyTheme ParseConfigText(string text, GhosttyTheme? theme = null)
    {
        theme ??= new GhosttyTheme();
        ParseLines(text.Split('\n'), theme);
        return theme;
    }

    private static void ParseLines(IEnumerable<string> lines, GhosttyTheme theme)
    {
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;

            int equalsIndex = line.IndexOf('=');
            if (equalsIndex < 0) continue;

            var key = line[..equalsIndex].Trim();
            var value = line[(equalsIndex + 1)..].Trim();

            try
            {
                ApplyConfigValue(key, value, theme);
            }
            catch (Exception)
            {
                // A malformed line must never abort the rest of the file.
            }
        }
    }

    private static void ApplyConfigValue(string key, string value, GhosttyTheme theme)
    {
        switch (key)
        {
            case "background":
                if (TryParseColor(value, out var bg))
                    theme.Background = bg;
                break;

            case "foreground":
                if (TryParseColor(value, out var fg))
                    theme.Foreground = fg;
                break;

            case "selection-background":
                if (TryParseColor(value, out var selBg))
                    theme.SelectionBackground = selBg;
                break;

            case "selection-foreground":
                if (TryParseColor(value, out var selFg))
                    theme.SelectionForeground = selFg;
                break;

            case "cursor-color":
                if (TryParseColor(value, out var cursor))
                    theme.CursorColor = cursor;
                break;

            case "font-family":
                if (!string.IsNullOrWhiteSpace(value))
                    theme.FontFamily = value.Trim('"', '\'');
                break;

            case "font-size":
                if (double.TryParse(value.Trim('"', '\''), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double fontSize) && fontSize > 0)
                    theme.FontSize = fontSize;
                break;

            default:
                // Handle palette colors: palette = N=#RRGGBB or palette = N=name (N = 0-255).
                if (key == "palette")
                {
                    var parts = value.Split('=', 2);
                    if (parts.Length == 2 &&
                        int.TryParse(parts[0].Trim(), out int index) &&
                        index >= 0 && index < 256 &&
                        TryParseColor(parts[1], out var paletteColor))
                    {
                        SetPaletteEntry(theme, index, paletteColor);
                    }
                }
                break;
        }
    }

    /// <summary>
    /// Sets palette entry <paramref name="index"/>, growing the palette (to 256 entries, filled
    /// with the standard xterm colors) when a 256-color entry is configured.
    /// </summary>
    private static void SetPaletteEntry(GhosttyTheme theme, int index, TerminalColor color)
    {
        var palette = theme.Palette ?? GhosttyTheme.CreateDefaultPalette();
        if (index >= palette.Length)
        {
            var grown = new TerminalColor[256];
            for (int i = 0; i < grown.Length; i++)
                grown[i] = i < palette.Length ? palette[i] : TerminalColor.StandardRgb(i);
            palette = grown;
        }

        palette[index] = color;
        theme.Palette = palette;
    }

    /// <summary>
    /// Parses a color string. Supports:
    /// - #RGB, #RRGGBB, RRGGBB (Ghostty accepts hex without '#')
    /// - rgb(r, g, b)
    /// - Named colors (basic set)
    /// </summary>
    private static bool TryParseColor(string value, out TerminalColor color)
    {
        color = TerminalColor.Default;
        value = value.Trim().Trim('"', '\'');

        if (value.Length == 6 && value.All(Uri.IsHexDigit))
            value = "#" + value;

        if (value.StartsWith('#'))
        {
            var hex = value[1..];
            if (!hex.All(Uri.IsHexDigit))
                return false;

            if (hex.Length == 3)
                hex = new string([hex[0], hex[0], hex[1], hex[1], hex[2], hex[2]]);

            if (hex.Length == 6)
            {
                byte r = byte.Parse(hex[..2], System.Globalization.NumberStyles.AllowHexSpecifier);
                byte g = byte.Parse(hex[2..4], System.Globalization.NumberStyles.AllowHexSpecifier);
                byte b = byte.Parse(hex[4..6], System.Globalization.NumberStyles.AllowHexSpecifier);
                color = new TerminalColor(r, g, b);
                return true;
            }

            return false;
        }

        if (value.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase) && value.EndsWith(')'))
        {
            var inner = value[4..^1];
            var parts = inner.Split(',');
            if (parts.Length == 3 &&
                byte.TryParse(parts[0].Trim(), out byte r) &&
                byte.TryParse(parts[1].Trim(), out byte g) &&
                byte.TryParse(parts[2].Trim(), out byte b))
            {
                color = new TerminalColor(r, g, b);
                return true;
            }
        }

        // Named colors
        return value.ToLowerInvariant() switch
        {
            "black" => SetColor(out color, 0x00, 0x00, 0x00),
            "red" => SetColor(out color, 0xCC, 0x00, 0x00),
            "green" => SetColor(out color, 0x00, 0xCC, 0x00),
            "yellow" => SetColor(out color, 0xCC, 0xCC, 0x00),
            "blue" => SetColor(out color, 0x00, 0x00, 0xCC),
            "magenta" => SetColor(out color, 0xCC, 0x00, 0xCC),
            "cyan" => SetColor(out color, 0x00, 0xCC, 0xCC),
            "white" => SetColor(out color, 0xCC, 0xCC, 0xCC),
            _ => false,
        };
    }

    private static bool SetColor(out TerminalColor color, byte r, byte g, byte b)
    {
        color = new TerminalColor(r, g, b);
        return true;
    }
}
