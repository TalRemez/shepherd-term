using System.Windows.Media;

namespace ShepherdTerm.Controls;

/// <summary>
/// WCAG contrast math used by the terminal renderer. Channel linearisation goes through a
/// 256-entry table built with the same formula, so results are bit-identical to computing
/// <c>Math.Pow</c> per call (which used to cost most of a frame when it ran per cell).
/// </summary>
internal static class ColorContrast
{
    private static readonly double[] LinearChannel = BuildLinearTable();

    private static double[] BuildLinearTable()
    {
        var table = new double[256];
        for (int v = 0; v < 256; v++)
            table[v] = LinearizeChannel((byte)v);
        return table;
    }

    /// <summary>sRGB channel to linear light (the uncached formula the table is built from).</summary>
    internal static double LinearizeChannel(byte v)
    {
        double s = v / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    public static double RelativeLuminance(Color c) =>
        0.2126 * LinearChannel[c.R] + 0.7152 * LinearChannel[c.G] + 0.0722 * LinearChannel[c.B];

    public static double ContrastRatio(Color a, Color b)
    {
        double la = RelativeLuminance(a), lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>Near-black or near-white, whichever reads on <paramref name="bg"/>.</summary>
    public static Color ContrastingColor(Color bg) =>
        RelativeLuminance(bg) > 0.4 ? Color.FromRgb(0x1E, 0x1E, 0x1E) : Color.FromRgb(0xE6, 0xE6, 0xE6);

    /// <summary><paramref name="fg"/> when it has at least <paramref name="minRatio"/> contrast on <paramref name="bg"/>, else <see cref="ContrastingColor"/>.</summary>
    public static Color Readable(Color fg, Color bg, double minRatio) =>
        ContrastRatio(fg, bg) >= minRatio ? fg : ContrastingColor(bg);
}

/// <summary>
/// Memoises <see cref="ColorContrast.Readable"/> per (foreground, background) pair for one
/// minimum ratio. A frame only ever sees a handful of distinct pairs, so the contrast check runs
/// once per pair instead of once per cell. Owner clears it on theme change; it also resets
/// itself when it grows past <c>capacity</c> (truecolor-heavy output).
/// </summary>
internal sealed class ReadableColorCache(double minRatio, int capacity = 4096)
{
    private readonly Dictionary<ulong, Color> _map = [];

    public double MinRatio => minRatio;
    public int Count => _map.Count;

    public Color Get(Color fg, Color bg)
    {
        ulong key = ((ulong)Pack(fg) << 32) | Pack(bg);
        if (_map.TryGetValue(key, out var cached))
            return cached;

        if (_map.Count >= capacity)
            _map.Clear();
        var result = ColorContrast.Readable(fg, bg, minRatio);
        _map[key] = result;
        return result;
    }

    public void Clear() => _map.Clear();

    private static uint Pack(Color c) => ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
}
