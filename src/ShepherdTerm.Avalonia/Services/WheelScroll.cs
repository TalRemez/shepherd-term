using System.Runtime.InteropServices;

namespace ShepherdTerm.Avalonia.Services;

/// <summary>
/// Mouse wheel / trackpad scroll speed (Settings → Terminal → Scroll speed, port of the WPF rule).
/// <c>ScrollLinesPerNotch</c> &gt; 0 wins; 0 follows the Windows "lines per notch" setting
/// (SPI_GETWHEELSCROLLLINES) on Windows and is <see cref="DefaultLinesPerNotch"/> elsewhere:
/// macOS and Linux have no such system value.
/// </summary>
public static class WheelScroll
{
    public const int DefaultLinesPerNotch = 3;
    /// <summary>Windows' "one screen at a time" as lines (same as WPF).</summary>
    public const int PageLines = 10;

    private const uint SpiGetWheelScrollLines = 0x0068;
    private const uint WheelPageScroll = uint.MaxValue;

    /// <summary>Whether a system setting exists to follow (Windows only).</summary>
    public static bool SystemSettingAvailable => OperatingSystem.IsWindows();

    /// <summary>The Windows "lines per notch" setting; null off Windows or when it can't be read.</summary>
    public static int? SystemLinesPerNotch()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            if (!SystemParametersInfo(SpiGetWheelScrollLines, 0, out uint lines, 0))
                return null;
            return lines == WheelPageScroll ? PageLines : (int)Math.Min(lines, 100);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Lines per notch for the current settings (read live: Windows can change it at any time).</summary>
    public static int LinesPerNotch(int appSetting) => LinesPerNotch(appSetting, SystemLinesPerNotch());

    public static int LinesPerNotch(int appSetting, int? systemSetting) =>
        appSetting > 0 ? appSetting : systemSetting is > 0 and var system ? system : DefaultLinesPerNotch;

    /// <summary>
    /// Lines to scroll for a wheel delta (Avalonia: 1.0 per notch, positive = up; trackpads send
    /// small fractions), negative = up into history. Fractions are carried in
    /// <paramref name="remainder"/>, so many tiny precise deltas scroll as far as one notch of the
    /// same total; a direction change drops the leftover.
    /// </summary>
    public static int Lines(double deltaY, int linesPerNotch, ref double remainder)
    {
        double step = -deltaY * Math.Max(1, linesPerNotch);
        if (remainder != 0 && Math.Sign(remainder) != Math.Sign(step))
            remainder = 0;
        remainder += step;
        // The epsilon keeps sums like 10 × 0.1 × 3 from landing just under a whole line.
        int lines = (int)Math.Truncate(remainder + Math.Sign(remainder) * 1e-9);
        remainder -= lines;
        return lines;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, out uint value, uint winIni);
}
