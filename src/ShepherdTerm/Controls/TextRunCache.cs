using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Media;

namespace ShepherdTerm.Controls;

/// <summary>
/// Caches the shaped glyph runs of ASCII text runs per (text, typeface style). Laying out a
/// <see cref="FormattedText"/> (the TextFormatter pass) was most of every frame, and most runs
/// repeat from frame to frame (words, prompts, unchanged rows), so each distinct run is shaped
/// once: it is drawn into a <see cref="DrawingGroup"/> at the origin and the resulting
/// <see cref="GlyphRun"/>s are kept. Drawing replays exactly what <c>DrawText</c> records at
/// the cell position: the same glyph runs with the baseline moved, each inside the same dynamic
/// Y guideline <c>TextLine.Draw</c> pushes (baseline snapping), so the pixels are identical.
/// That guideline can only be pushed through WPF's internal <c>DrawingContext.PushGuidelineY1</c>
/// (bound once via reflection). If it isn't there, or a run's drawing has any other shape, the
/// run is marked uncacheable and the caller draws it with <see cref="FormattedText"/> as before.
/// UI-thread only.
/// </summary>
internal sealed class TextRunCache(int capacityPerStyle = 4096)
{
    private readonly record struct Piece(GlyphRun Run, double? GuidelineY);

    private sealed class Entry(Piece[]? pieces)
    {
        public Piece[]? Pieces { get; } = pieces;
    }

    private static readonly Action<DrawingContext, double>? PushGuidelineY1 = BindPushGuidelineY1();
    private static readonly PropertyInfo? GuidelineIsDynamic =
        typeof(GuidelineSet).GetProperty("IsDynamic", BindingFlags.Instance | BindingFlags.NonPublic);

    // Index = (bold ? 1 : 0) | (italic ? 2 : 0).
    private readonly Dictionary<string, Entry>[] _byStyle =
        [new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal)];
    private double _fontSize = double.NaN;
    private double _pixelsPerDip = double.NaN;

    /// <summary>False when WPF's internals don't match what the cache relies on (every run then falls back).</summary>
    public static bool IsSupported => PushGuidelineY1 != null && GuidelineIsDynamic != null;

    /// <summary>Off = every run is drawn with FormattedText (tests compare both paths pixel for pixel).</summary>
    public bool Enabled { get; set; } = true;

    public int Hits { get; private set; }
    public int Misses { get; private set; }
    public int Uncacheable { get; private set; }

    public int Count
    {
        get
        {
            int n = 0;
            foreach (var d in _byStyle) n += d.Count;
            return n;
        }
    }

    public void Clear()
    {
        foreach (var d in _byStyle)
            d.Clear();
    }

    /// <summary>
    /// Draws <paramref name="text"/> at <paramref name="origin"/> (the point that would be passed
    /// to <c>DrawText</c>). Returns false when the run can't be replayed from cached glyph runs;
    /// the caller then draws it with <see cref="FormattedText"/>.
    /// </summary>
    public bool TryDraw(DrawingContext dc, ReadOnlySpan<char> text, Typeface typeface, bool bold, bool italic,
        double fontSize, double pixelsPerDip, Brush brush, Point origin)
    {
        if (!Enabled || !IsSupported)
            return false;

        if (fontSize != _fontSize || pixelsPerDip != _pixelsPerDip)
        {
            Clear();
            _fontSize = fontSize;
            _pixelsPerDip = pixelsPerDip;
        }

        var map = _byStyle[(bold ? 1 : 0) | (italic ? 2 : 0)];
        var lookup = map.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(text, out var entry))
        {
            Hits++;
        }
        else
        {
            Misses++;
            if (map.Count >= capacityPerStyle)
                map.Clear();
            var s = text.ToString();
            entry = new Entry(Shape(s, typeface, fontSize, pixelsPerDip));
            if (entry.Pieces == null)
                Uncacheable++;
            map[s] = entry;
        }

        if (entry.Pieces is not { } pieces)
            return false;

        foreach (var piece in pieces)
        {
            if (piece.GuidelineY is { } gy)
                PushGuidelineY1!(dc, gy + origin.Y);
            dc.DrawGlyphRun(brush, Moved(piece.Run, origin));
            if (piece.GuidelineY.HasValue)
                dc.Pop();
        }
        return true;
    }

    private static Piece[]? Shape(string text, Typeface typeface, double fontSize, double pixelsPerDip)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, fontSize, Brushes.Black, pixelsPerDip);
        var group = new DrawingGroup();
        using (var gdc = group.Open())
            gdc.DrawText(formatted, new Point(0, 0));

        var pieces = new List<Piece>();
        return Collect(group, null, pieces) && pieces.Count > 0 ? [.. pieces] : null;
    }

    /// <summary>
    /// Accepts exactly what TextLine.Draw produces: glyph runs, optionally inside a group whose
    /// only effect is a dynamic Y guideline (<c>PushGuidelineY1</c>: Y = [coordinate, 0]).
    /// </summary>
    private static bool Collect(DrawingGroup group, double? guidelineY, List<Piece> pieces)
    {
        foreach (var child in group.Children)
        {
            switch (child)
            {
                case GlyphRunDrawing { GlyphRun: { } run }:
                    pieces.Add(new Piece(run, guidelineY));
                    break;
                case DrawingGroup g when HasNoEffects(g):
                    if (g.GuidelineSet is { } set)
                    {
                        if (guidelineY.HasValue || !TryGetGuidelineY1(set, out var y))
                            return false;
                        if (!Collect(g, y, pieces))
                            return false;
                    }
                    else if (!Collect(g, guidelineY, pieces))
                    {
                        return false;
                    }
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool HasNoEffects(DrawingGroup g) =>
        (g.Transform == null || g.Transform.Value.IsIdentity) && g.ClipGeometry == null && g.OpacityMask == null
        && g.Opacity == 1.0;

    private static bool TryGetGuidelineY1(GuidelineSet set, out double y)
    {
        y = 0;
        if (GuidelineIsDynamic?.GetValue(set) is not true)
            return false;
        if (set.GuidelinesX is { Count: > 0 })
            return false;
        if (set.GuidelinesY is not { Count: 2 } ys || ys[1] != 0)
            return false;
        y = ys[0];
        return true;
    }

    private static Action<DrawingContext, double>? BindPushGuidelineY1()
    {
        try
        {
            var method = typeof(DrawingContext).GetMethod("PushGuidelineY1", BindingFlags.Instance | BindingFlags.NonPublic,
                null, [typeof(double)], null);
            return method == null ? null : method.CreateDelegate<Action<DrawingContext, double>>();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static GlyphRun Moved(GlyphRun run, Point origin) => new(
        run.GlyphTypeface,
        run.BidiLevel,
        run.IsSideways,
        run.FontRenderingEmSize,
        run.PixelsPerDip,
        run.GlyphIndices,
        new Point(run.BaselineOrigin.X + origin.X, run.BaselineOrigin.Y + origin.Y),
        run.AdvanceWidths,
        run.GlyphOffsets,
        run.Characters,
        run.DeviceFontName,
        run.ClusterMap,
        run.CaretStops,
        run.Language);
}
