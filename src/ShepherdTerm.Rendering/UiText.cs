using System.Text;
using SkiaSharp;

namespace ShepherdTerm.Rendering;

/// <summary>
/// UI text for frame overlays (block toolbar, exit codes, captions, toasts): the platform UI font
/// with per-character fallback (✓ ✗ ⋯ ▸ aren't in every UI font). One instance per thread: the UI
/// thread measures (toolbar layout, hit-testing), the render thread draws, with the same fonts so
/// both agree. Widths are memoised per (text, size, bold): steady-state frames don't allocate.
/// </summary>
public sealed class UiText : IDisposable
{
    private static readonly SKTypeface Regular = Match(SKFontStyle.Normal);
    private static readonly SKTypeface SemiBold = Match(new SKFontStyle(SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright));
    private static readonly Dictionary<int, SKTypeface> Fallbacks = [];

    private readonly SKFont _font = new() { Edging = SKFontEdging.Antialias, Subpixel = true };
    private readonly Dictionary<(string, float, bool), float> _widths = [];
    private readonly Dictionary<(float, bool), float> _lineHeights = [];
    private readonly StringBuilder _run = new();

    private static SKTypeface Match(SKFontStyle style)
    {
        string[] families = OperatingSystem.IsWindows() ? ["Segoe UI"]
            : OperatingSystem.IsMacOS() ? [".AppleSystemUIFont", "Helvetica Neue", "Helvetica"]
            : ["Noto Sans", "DejaVu Sans", "Liberation Sans", "sans-serif"];
        foreach (var family in families)
        {
            var tf = SKFontManager.Default.MatchFamily(family, style);
            if (tf != null)
                return tf;
        }
        return SKTypeface.FromFamilyName(null, style) ?? SKTypeface.Default;
    }

    private static SKTypeface FaceFor(SKTypeface primary, int codePoint)
    {
        if (codePoint < 0x80 || primary.ContainsGlyph(codePoint))
            return primary;
        lock (Fallbacks)
        {
            if (!Fallbacks.TryGetValue(codePoint, out var face))
            {
                face = SKFontManager.Default.MatchCharacter(primary.FamilyName, primary.FontStyle, null, codePoint) ?? primary;
                Fallbacks[codePoint] = face;
            }
            return face;
        }
    }

    /// <summary>Line height for a font size (same units as the size).</summary>
    public float LineHeight(float size, bool bold = false)
    {
        // Memoised: switching SKFont's typeface allocates a managed wrapper.
        if (_lineHeights.TryGetValue((size, bold), out var h))
            return h;
        _font.Typeface = bold ? SemiBold : Regular;
        _font.Size = size;
        h = _font.Spacing;
        _lineHeights[(size, bold)] = h;
        return h;
    }

    /// <summary>Advance width of <paramref name="text"/> (memoised).</summary>
    public float Measure(string text, float size, bool bold = false)
    {
        // The slow path lives in its own method: its closure would otherwise be allocated on every call.
        return _widths.TryGetValue((text, size, bold), out var w) ? w : MeasureUncached(text, size, bold);
    }

    private float MeasureUncached(string text, float size, bool bold)
    {
        float w = 0;
        Walk(text, size, bold, (face, run) =>
        {
            _font.Typeface = face;
            _font.Size = size;
            w += _font.MeasureText(run);
        });
        if (_widths.Count > 4096)
            _widths.Clear();
        _widths[(text, size, bold)] = w;
        return w;
    }

    /// <summary>Draws one line with its top-left at (x, y); clipped by the caller.</summary>
    public void Draw(SKCanvas canvas, string text, float x, float y, float size, bool bold, SKPaint paint)
    {
        var primary = bold ? SemiBold : Regular;
        _font.Typeface = primary;
        _font.Size = size;
        float baseline = y - _font.Metrics.Ascent;
        float pen = x;
        Walk(text, size, bold, (face, run) =>
        {
            _font.Typeface = face;
            _font.Size = size;
            canvas.DrawText(run, pen, baseline, SKTextAlign.Left, _font, paint);
            pen += _font.MeasureText(run);
        });
    }

    /// <summary>Splits text into runs that share a typeface (primary or a per-character fallback).</summary>
    private void Walk(string text, float size, bool bold, Action<SKTypeface, string> run)
    {
        _ = size;
        var primary = bold ? SemiBold : Regular;
        SKTypeface? current = null;
        _run.Clear();
        for (int i = 0; i < text.Length; i++)
        {
            int cp = text[i];
            int len = 1;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cp = char.ConvertToUtf32(text[i], text[i + 1]);
                len = 2;
            }
            var face = FaceFor(primary, cp);
            if (current != null && !ReferenceEquals(face, current))
            {
                run(current, _run.ToString());
                _run.Clear();
            }
            current = face;
            _run.Append(text, i, len);
            i += len - 1;
        }
        if (current != null && _run.Length > 0)
            run(current, _run.ToString());
    }

    public void Dispose() => _font.Dispose();
}
