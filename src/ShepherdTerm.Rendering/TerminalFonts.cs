using SkiaSharp;

namespace ShepherdTerm.Rendering;

/// <summary>
/// Font selection for the atlas renderer, the Skia counterpart of the WPF TerminalFontResolver:
/// configured family (comma-separated list allowed; Windows Terminal's "NF"/"NFM"/"NFP"
/// abbreviations expanded) → platform monospace fallback → installed Nerd Font (Mono preferred,
/// used for Private Use Area icons) → per-character system fallback (emoji, CJK, symbols).
/// Thread-safe; typefaces are shared and cached.
/// </summary>
public sealed class TerminalFonts
{
    internal static readonly string[] WindowsMonospace = ["Cascadia Mono", "Cascadia Code", "Consolas", "Lucida Console", "Courier New"];
    internal static readonly string[] MacMonospace = ["SF Mono", "Menlo", "Monaco", "Courier New"];
    internal static readonly string[] LinuxMonospace = ["DejaVu Sans Mono", "Liberation Mono", "Noto Sans Mono", "Ubuntu Mono", "monospace"];

    private static readonly Dictionary<string, TerminalFonts> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static HashSet<string>? _installed;
    private static string? _nerdFont;

    private readonly SKTypeface[] _faces = new SKTypeface[4];
    private readonly Dictionary<int, SKTypeface> _fallback = [];
    private SKTypeface? _nerd;
    private bool _nerdResolved;

    public string Requested { get; }
    /// <summary>The family actually used for regular text.</summary>
    public string PrimaryFamily { get; }

    private TerminalFonts(string requested)
    {
        Requested = requested;
        var mgr = SKFontManager.Default;
        var fallbacks = OperatingSystem.IsWindows() ? WindowsMonospace : OperatingSystem.IsMacOS() ? MacMonospace : LinuxMonospace;
        // Fast path: ask for the families directly; enumerating every installed family (slow at
        // startup) is only needed for Windows Terminal's "NF" abbreviations and the Nerd Font search.
        var family = FirstMatching(requested.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            ?? PickPrimary(requested, Installed, fallbacks);
        PrimaryFamily = family;
        _faces[0] = mgr.MatchFamily(family, SKFontStyle.Normal) ?? SKTypeface.Default;
        _faces[(int)GlyphStyle.Bold] = mgr.MatchFamily(family, SKFontStyle.Bold) ?? _faces[0];
        _faces[(int)GlyphStyle.Italic] = mgr.MatchFamily(family, SKFontStyle.Italic) ?? _faces[0];
        _faces[(int)(GlyphStyle.Bold | GlyphStyle.Italic)] = mgr.MatchFamily(family, SKFontStyle.BoldItalic) ?? _faces[(int)GlyphStyle.Bold];
    }

    /// <summary>First name the font manager resolves to that very family (not a substitute).</summary>
    private static string? FirstMatching(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            using var tf = SKFontManager.Default.MatchFamily(name);
            if (tf != null && string.Equals(tf.FamilyName, name, StringComparison.OrdinalIgnoreCase))
                return tf.FamilyName;
        }
        return null;
    }

    /// <summary>The installed Nerd Font (Mono preferred), resolved on the first Private Use Area miss.</summary>
    private SKTypeface? Nerd
    {
        get
        {
            if (!_nerdResolved)
            {
                _ = Installed;
                _nerd = _nerdFont != null ? SKFontManager.Default.MatchFamily(_nerdFont, SKFontStyle.Normal) : null;
                _nerdResolved = true;
            }
            return _nerd;
        }
    }

    public static TerminalFonts Get(string? requested)
    {
        requested = requested?.Trim() ?? string.Empty;
        lock (Cache)
        {
            if (!Cache.TryGetValue(requested, out var fonts))
            {
                fonts = new TerminalFonts(requested);
                Cache[requested] = fonts;
            }
            return fonts;
        }
    }

    public SKTypeface Primary(GlyphStyle style) => _faces[(int)style & 3];

    /// <summary>
    /// Typeface that has a glyph for <paramref name="codePoint"/> in the given style: the primary
    /// family, else the Nerd Font for Private Use Area icons, else the system fallback.
    /// </summary>
    public SKTypeface ForCodePoint(int codePoint, GlyphStyle style)
    {
        var primary = Primary(style);
        if (codePoint < 0x80 || primary.ContainsGlyph(codePoint))
            return primary;

        lock (_fallback)
        {
            int key = codePoint | ((int)style << 24);
            if (_fallback.TryGetValue(key, out var cached))
                return cached;

            SKTypeface? face = null;
            if (IsPrivateUse(codePoint) && Nerd is { } nerd && nerd.ContainsGlyph(codePoint))
                face = nerd;
            face ??= MatchCharacter(codePoint, style);
            face ??= primary;
            _fallback[key] = face;
            return face;
        }
    }

    private static SKTypeface? MatchCharacter(int codePoint, GlyphStyle style)
    {
        var fs = new SKFontStyle(
            style.HasFlag(GlyphStyle.Bold) ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal,
            SKFontStyleWidth.Normal,
            style.HasFlag(GlyphStyle.Italic) ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
        return SKFontManager.Default.MatchCharacter(null, fs, null, codePoint);
    }

    internal static bool IsPrivateUse(int cp) =>
        cp is >= 0xE000 and <= 0xF8FF or >= 0xF0000 and <= 0xFFFFD or >= 0x100000 and <= 0x10FFFD;

    /// <summary>First installed family from the request (with Nerd Font abbreviations expanded), else the first installed fallback.</summary>
    internal static string PickPrimary(string requested, IReadOnlySet<string> installed, IReadOnlyList<string> fallbacks)
    {
        foreach (var name in requested.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var resolved = ResolveName(name, installed);
            if (resolved != null)
                return resolved;
        }
        foreach (var name in fallbacks)
            if (installed.Contains(name))
                return name;
        return fallbacks.Count > 0 ? fallbacks[^1] : "monospace";
    }

    internal static string? ResolveName(string name, IReadOnlySet<string> installed)
    {
        if (installed.Contains(name))
            return name;
        foreach (var (suffix, replacement) in new[] { (" NFM", " Nerd Font Mono"), (" NFP", " Nerd Font Propo"), (" NF", " Nerd Font") })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var expanded = name[..^suffix.Length] + replacement;
                if (installed.Contains(expanded))
                    return expanded;
            }
        }
        return null;
    }

    /// <summary>Installed family names (Skia's view, includes per-user fonts).</summary>
    internal static IReadOnlySet<string> Installed
    {
        get
        {
            lock (Cache)
            {
                if (_installed == null)
                {
                    var set = new HashSet<string>(SKFontManager.Default.FontFamilies, StringComparer.OrdinalIgnoreCase);
                    _nerdFont = set
                        .Where(n => n.Contains("Nerd Font", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(n => n.Contains("Nerd Font Mono", StringComparison.OrdinalIgnoreCase) ? 0
                            : n.Contains("Nerd Font Propo", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
                        .ThenBy(n => n.Length)
                        .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
                    _installed = set;
                }
                return _installed;
            }
        }
    }
}

/// <summary>
/// Cell geometry in whole device pixels. Cells are snapped to the pixel grid so every glyph is
/// rasterised once and replayed pixel-exact (no fractional seams between cell backgrounds).
/// Width = advance of 'M', height = the font's line spacing (as WPF's FormattedText.Height).
/// </summary>
public sealed class CellMetrics
{
    private static readonly Dictionary<FontMetricsKey, CellMetrics> Cache = [];

    public FontMetricsKey Key { get; }
    public TerminalFonts Fonts { get; }
    /// <summary>Font size in device pixels.</summary>
    public float PixelSize { get; }
    public int CellWidthPx { get; }
    public int CellHeightPx { get; }
    /// <summary>Baseline offset from the cell top, device pixels.</summary>
    public int BaselinePx { get; }
    public double CellWidth => CellWidthPx / Key.Scale;
    public double CellHeight => CellHeightPx / Key.Scale;
    /// <summary>Line thickness for underline/strike, device pixels.</summary>
    public int LinePx => Math.Max(1, (int)Math.Round(Key.Scale));

    private CellMetrics(FontMetricsKey key)
    {
        Key = key;
        Fonts = TerminalFonts.Get(key.Family);
        PixelSize = (float)(key.Size * key.Scale);
        using var font = new SKFont(Fonts.Primary(GlyphStyle.None), PixelSize) { Subpixel = false, Hinting = SKFontHinting.Normal };
        float advance = font.MeasureText("M");
        var m = font.Metrics;
        float lineHeight = -m.Ascent + m.Descent + m.Leading;
        CellWidthPx = Math.Max(1, (int)Math.Round(advance > 0.5f ? advance : PixelSize * 0.6f));
        CellHeightPx = Math.Max(1, (int)Math.Ceiling(lineHeight > 0.5f ? lineHeight : PixelSize * 1.2f));
        BaselinePx = (int)Math.Round(-m.Ascent + Math.Max(0, m.Leading) / 2);
    }

    public static CellMetrics For(FontMetricsKey key)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(key, out var metrics))
            {
                metrics = new CellMetrics(key);
                Cache[key] = metrics;
            }
            return metrics;
        }
    }
}
