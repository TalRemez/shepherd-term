using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.UiTests;

/// <summary>
/// A TerminalControl laid out offscreen with a process-less TerminalSession attached.
/// Writes from the control are captured through the session's DaemonWrite hook.
/// Must be created and used on an STA thread (see <see cref="Sta"/>).
/// </summary>
internal sealed class TerminalHarness : IDisposable
{
    public static readonly Color Bg = Color.FromRgb(30, 30, 30);
    public static readonly Color Fg = Color.FromRgb(220, 220, 220);

    public TerminalControl Control { get; }
    public TerminalSession Session { get; }
    public List<string> Writes { get; } = [];
    /// <summary>Text the control copied (block toolbar); the real clipboard is never touched.</summary>
    public List<string> Copied { get; } = [];
    public string AllWrites => string.Concat(Writes);

    public TerminalHarness(double width = 480, double height = 160, GhosttyTheme? theme = null, string font = "Consolas", int fontSize = 16, HighlightRuleSet? highlight = null, BlockOptions? blocks = null)
    {
        Control = new TerminalControl();
        theme ??= new GhosttyTheme
        {
            Background = new TerminalColor(Bg.R, Bg.G, Bg.B),
            Foreground = new TerminalColor(Fg.R, Fg.G, Fg.B),
        };
        theme.FontFamily = font;
        theme.FontSize = fontSize;
        Control.UpdateSettings(theme, font, fontSize);
        // Deterministic: highlight rules only when a test asks for them, never from the user's settings.
        Control.Highlighting = highlight ?? HighlightRuleSet.Empty;
        // Same for command blocks / file links (the gutter shifts the grid): off unless asked for.
        Control.BlockFeatures = blocks ?? BlockOptions.Off;
        Control.ClipboardWriter = Copied.Add;

        Control.Measure(new Size(width, height));
        Control.Arrange(new Rect(0, 0, width, height));

        Session = new TerminalSession("ui-test", 120, 30)
        {
            DaemonWrite = data =>
            {
                Writes.Add(Encoding.UTF8.GetString(data));
                return Task.CompletedTask;
            },
            DaemonResize = (_, _) => Task.CompletedTask,
        };
        Control.AttachSession(Session);
    }

    public void Feed(string vt) => Session.FeedOutput(Encoding.UTF8.GetBytes(vt));

    /// <summary>Renders synchronously and snapshots the control at 96 DPI.</summary>
    public Pixels Snapshot()
    {
        Control.Render();
        int w = (int)Math.Ceiling(Control.ActualWidth);
        int h = (int)Math.Ceiling(Control.ActualHeight);
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(Control);
        var data = new byte[w * h * 4];
        rtb.CopyPixels(data, w * 4, 0);
        return new Pixels(data, w, h);
    }

    /// <summary>Pixel rectangle covering the given cells, inset to avoid neighbour bleed.</summary>
    public Int32Rect CellRect(int row, int col, int cols = 1, double inset = 0)
    {
        double x0 = Control.GridLeft + col * Control.CellWidth + inset;
        double y0 = row * Control.CellHeight + inset;
        double x1 = Control.GridLeft + (col + cols) * Control.CellWidth - inset;
        double y1 = (row + 1) * Control.CellHeight - inset;
        int ix = (int)Math.Ceiling(x0), iy = (int)Math.Ceiling(y0);
        return new Int32Rect(ix, iy, Math.Max(1, (int)Math.Floor(x1) - ix), Math.Max(1, (int)Math.Floor(y1) - iy));
    }

    public void Dispose() => Session.Dispose();
}

internal sealed class Pixels(byte[] data, int width, int height)
{
    public int Width { get; } = width;
    public int Height { get; } = height;

    public Color At(int x, int y)
    {
        int i = (y * Width + x) * 4;
        return Color.FromArgb(data[i + 3], data[i + 2], data[i + 1], data[i]);
    }

    public IEnumerable<Color> In(Int32Rect r)
    {
        for (int y = r.Y; y < Math.Min(Height, r.Y + r.Height); y++)
            for (int x = r.X; x < Math.Min(Width, r.X + r.Width); x++)
                yield return At(x, y);
    }

    public static int Distance(Color a, Color b) =>
        Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    /// <summary>Number of pixels in the rect that differ noticeably from <paramref name="background"/>.</summary>
    public int CountDifferent(Int32Rect r, Color background, int tolerance = 30) =>
        In(r).Count(c => Distance(c, background) > tolerance);

    /// <summary>Number of pixels in the rect close to <paramref name="target"/>.</summary>
    public int CountNear(Int32Rect r, Color target, int tolerance = 40) =>
        In(r).Count(c => Distance(c, target) <= tolerance);
}
