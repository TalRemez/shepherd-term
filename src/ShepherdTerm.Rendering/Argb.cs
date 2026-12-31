namespace ShepherdTerm.Rendering;

/// <summary>
/// Colors as packed 0xAARRGGBB (the layout SKColor uses), so frames are plain integer arrays and
/// the render thread hands them to Skia without conversion.
/// </summary>
public static class Argb
{
    public static uint FromRgb(byte r, byte g, byte b) => 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
    public static uint FromArgb(byte a, byte r, byte g, byte b) => ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
    public static byte A(uint c) => (byte)(c >> 24);
    public static byte R(uint c) => (byte)(c >> 16);
    public static byte G(uint c) => (byte)(c >> 8);
    public static byte B(uint c) => (byte)c;
    public static uint WithAlpha(uint c, byte a) => (c & 0x00FFFFFFu) | ((uint)a << 24);
}

/// <summary>
/// WCAG contrast math (same formulas and lookup table as the WPF renderer's ColorContrast), so
/// both renderers pick the same readable colors.
/// </summary>
public static class ArgbContrast
{
    private static readonly double[] LinearChannel = BuildLinearTable();

    private static double[] BuildLinearTable()
    {
        var table = new double[256];
        for (int v = 0; v < 256; v++)
        {
            double s = v / 255.0;
            table[v] = s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return table;
    }

    public static double RelativeLuminance(uint c) =>
        0.2126 * LinearChannel[Argb.R(c)] + 0.7152 * LinearChannel[Argb.G(c)] + 0.0722 * LinearChannel[Argb.B(c)];

    public static double ContrastRatio(uint a, uint b)
    {
        double la = RelativeLuminance(a), lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>Near-black or near-white, whichever reads on <paramref name="bg"/>.</summary>
    public static uint ContrastingColor(uint bg) =>
        RelativeLuminance(bg) > 0.4 ? Argb.FromRgb(0x1E, 0x1E, 0x1E) : Argb.FromRgb(0xE6, 0xE6, 0xE6);

    public static uint Readable(uint fg, uint bg, double minRatio) =>
        ContrastRatio(fg, bg) >= minRatio ? fg : ContrastingColor(bg);
}

/// <summary>Memoises <see cref="ArgbContrast.Readable"/> per (fg, bg) pair: contrast math never runs per cell.</summary>
public sealed class ReadableArgbCache(double minRatio, int capacity = 4096)
{
    private readonly Dictionary<ulong, uint> _map = [];

    public int Count => _map.Count;

    public uint Get(uint fg, uint bg)
    {
        ulong key = ((ulong)fg << 32) | bg;
        if (_map.TryGetValue(key, out var cached))
            return cached;
        if (_map.Count >= capacity)
            _map.Clear();
        var result = ArgbContrast.Readable(fg, bg, minRatio);
        _map[key] = result;
        return result;
    }

    public void Clear() => _map.Clear();
}
