namespace ShepherdTerm.Core.Terminal;

[Flags]
public enum CellFlags : ushort
{
    None = 0,
    Bold = 1,
    Dim = 2,
    Italic = 4,
    Underline = 8,
    Blink = 16,
    Inverse = 32,
    Hidden = 64,
    Strikethrough = 128,
}

/// <summary>
/// A cell color. One of three kinds:
/// <list type="bullet">
/// <item><b>Default</b> (<see cref="IsDefault"/>): the theme's default foreground/background.</item>
/// <item><b>Indexed</b> (<see cref="IsIndexed"/>): palette entry <see cref="Index"/> (0-255), set by
/// SGR 30-37/40-47/90-97/100-107 and 38;5;N / 48;5;N. The renderer resolves it through the active
/// theme's palette (<see cref="Resolve"/>), so changing the theme recolors existing output.
/// <see cref="R"/>/<see cref="G"/>/<see cref="B"/> hold the standard xterm value as a fallback.</item>
/// <item><b>RGB</b>: truecolor (SGR 38;2;R;G;B), used as-is.</item>
/// </list>
/// </summary>
public struct TerminalColor : IEquatable<TerminalColor>
{
    public byte R;
    public byte G;
    public byte B;
    public bool IsDefault;

    // Palette index + 1, so default(TerminalColor) is a plain RGB color rather than "palette 0".
    private short _paletteSlot;

    public TerminalColor(byte r, byte g, byte b)
    {
        R = r;
        G = g;
        B = b;
        IsDefault = false;
        _paletteSlot = 0;
    }

    public static TerminalColor Default => new() { IsDefault = true };

    /// <summary>True when this color refers to a palette entry (see <see cref="Index"/>).</summary>
    public readonly bool IsIndexed => _paletteSlot != 0;

    /// <summary>Palette index 0-255, or -1 when the color is not indexed.</summary>
    public readonly int Index => _paletteSlot - 1;

    /// <summary>
    /// Palette color N (0-255). Out-of-range indices yield <see cref="Default"/>.
    /// </summary>
    public static TerminalColor FromPalette(int index)
    {
        if (index < 0 || index > 255)
            return Default;

        var c = StandardRgb(index);
        c._paletteSlot = (short)(index + 1);
        return c;
    }

    /// <summary>Same as <see cref="FromPalette"/> (kept for existing callers).</summary>
    public static TerminalColor FromIndex(int index) => FromPalette(index);

    /// <summary>
    /// The standard (theme-independent) RGB value of a 256-color index: a VGA-style table for
    /// 0-15, the xterm 6x6x6 cube for 16-231 and the 24-step grey ramp for 232-255.
    /// </summary>
    public static TerminalColor StandardRgb(int index)
    {
        if (index < 0 || index > 255)
            return Default;

        if (index < 16)
        {
            return index switch
            {
                0 => new(0x00, 0x00, 0x00),
                1 => new(0xAA, 0x00, 0x00),
                2 => new(0x00, 0xAA, 0x00),
                3 => new(0xAA, 0x55, 0x00),
                4 => new(0x00, 0x00, 0xAA),
                5 => new(0xAA, 0x00, 0xAA),
                6 => new(0x00, 0xAA, 0xAA),
                7 => new(0xAA, 0xAA, 0xAA),
                8 => new(0x55, 0x55, 0x55),
                9 => new(0xFF, 0x55, 0x55),
                10 => new(0x55, 0xFF, 0x55),
                11 => new(0xFF, 0xFF, 0x55),
                12 => new(0x55, 0x55, 0xFF),
                13 => new(0xFF, 0x55, 0xFF),
                14 => new(0x55, 0xFF, 0xFF),
                _ => new(0xFF, 0xFF, 0xFF),
            };
        }

        if (index < 232)
        {
            // 216-color cube (6x6x6)
            int i = index - 16;
            int r = i / 36;
            int g = (i / 6) % 6;
            int b = i % 6;
            return new((byte)(r > 0 ? r * 40 + 55 : 0), (byte)(g > 0 ? g * 40 + 55 : 0), (byte)(b > 0 ? b * 40 + 55 : 0));
        }

        // 24-step grayscale
        byte v = (byte)((index - 232) * 10 + 8);
        return new(v, v, v);
    }

    /// <summary>
    /// Resolves an indexed color to concrete RGB through <paramref name="palette"/>: entry N is
    /// used when the palette has it (themes usually define 0-15; a 256-entry palette also
    /// overrides the cube/greys), otherwise the standard xterm value. Default and RGB colors
    /// are returned unchanged. The result is never indexed.
    /// </summary>
    public readonly TerminalColor Resolve(IReadOnlyList<TerminalColor>? palette)
    {
        if (!IsIndexed)
            return this;

        int index = Index;
        if (palette != null && index < palette.Count)
        {
            var entry = palette[index];
            if (!entry.IsDefault)
                return new TerminalColor(entry.R, entry.G, entry.B);
        }

        return StandardRgb(index);
    }

    public static TerminalColor FromRgb(byte r, byte g, byte b) => new(r, g, b);

    public readonly bool Equals(TerminalColor other) =>
        IsDefault == other.IsDefault &&
        (IsDefault || (_paletteSlot == other._paletteSlot && R == other.R && G == other.G && B == other.B));

    public override readonly bool Equals(object? obj) => obj is TerminalColor c && Equals(c);
    public override readonly int GetHashCode() => IsDefault ? 1 : HashCode.Combine(R, G, B, _paletteSlot);
    public static bool operator ==(TerminalColor left, TerminalColor right) => left.Equals(right);
    public static bool operator !=(TerminalColor left, TerminalColor right) => !left.Equals(right);

    public override readonly string ToString() =>
        IsDefault ? "Default" : IsIndexed ? $"Palette({Index})" : $"#{R:X2}{G:X2}{B:X2}";
}

public struct TerminalAttribute
{
    public CellFlags Flags;
    public TerminalColor Foreground;
    public TerminalColor Background;

    public static TerminalAttribute Default => new()
    {
        Flags = CellFlags.None,
        Foreground = TerminalColor.Default,
        Background = TerminalColor.Default,
    };
}

public struct TerminalCell
{
    public char Character;
    /// <summary>Low surrogate when Character is a high surrogate (code points above U+FFFF).</summary>
    public char LowSurrogate;
    /// <summary>
    /// Zero-width code units attached to this cell (combining marks, ZWJ, variation selectors),
    /// or null. Rendered and copied after Character/LowSurrogate.
    /// </summary>
    public string? Combining;
    public TerminalAttribute Attribute;
    public bool IsDirty;
    public int Width; // 1 for normal, 2 for wide chars

    public static TerminalCell Empty => new()
    {
        Character = ' ',
        Attribute = TerminalAttribute.Default,
        IsDirty = true,
        Width = 1,
    };
}
