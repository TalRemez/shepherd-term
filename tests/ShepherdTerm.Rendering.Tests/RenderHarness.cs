using System.Text;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;
using SkiaSharp;

namespace ShepherdTerm.Rendering.Tests;

/// <summary>
/// A process-less TerminalSession plus the renderer pipeline (FrameBuilder → TerminalFrame →
/// AtlasRenderer on a CPU raster surface), so tests can feed VT output and inspect both the frame
/// and the pixels. The same code draws on the GPU in the app; only the canvas differs.
/// </summary>
internal sealed class RenderHarness : IDisposable
{
    public static readonly uint Bg = Argb.FromRgb(30, 30, 30);
    public static readonly uint Fg = Argb.FromRgb(220, 220, 220);

    public TerminalSession Session { get; }
    public FrameBuilder Builder { get; }
    public TerminalViewport View { get; } = new();
    public TerminalFrame Frame { get; } = new();
    public AtlasRenderer Renderer { get; } = new();
    public CellMetrics Metrics { get; }
    public int Cols { get; }
    public int Rows { get; }
    public FrameState State;

    public RenderHarness(int cols = 40, int rows = 6, GhosttyTheme? theme = null, double scale = 1.0, double fontSize = 14)
    {
        Cols = cols;
        Rows = rows;
        theme ??= new GhosttyTheme
        {
            Background = new TerminalColor(30, 30, 30),
            Foreground = new TerminalColor(220, 220, 220),
        };
        Builder = new FrameBuilder(theme) { Highlighting = HighlightRuleSet.Empty };
        // Any installed monospace font: the platform fallback list picks one.
        Metrics = CellMetrics.For(new FontMetricsKey("Consolas, Menlo, DejaVu Sans Mono", fontSize, scale));
        Session = new TerminalSession("render-test", cols, rows)
        {
            DaemonWrite = _ => Task.CompletedTask,
            DaemonResize = (_, _) => Task.CompletedTask,
        };
        State = new FrameState { PaneFocused = true, CursorBlinkOn = true, CursorStyleSetting = "bar", CursorBlinkSetting = true };
    }

    public void Feed(string vt) => Session.FeedOutput(Encoding.UTF8.GetBytes(vt));

    public TerminalFrame Build(int scrollOffset = 0)
    {
        Session.Buffer.CopyViewport(View, scrollOffset, Rows, Cols);
        Builder.Build(Frame, View, Cols, Rows, State);
        Frame.Font = Metrics.Key;
        Frame.Width = Cols * Metrics.CellWidth;
        Frame.Height = Rows * Metrics.CellHeight;
        return Frame;
    }

    public int WidthPx => Cols * Metrics.CellWidthPx;
    public int HeightPx => Rows * Metrics.CellHeightPx;

    /// <summary>Builds and draws the current screen; returns BGRA-agnostic ARGB pixels.</summary>
    public Pixels Render()
    {
        Build();
        return RenderFrame();
    }

    /// <summary>
    /// Draws <see cref="Frame"/>. With <paramref name="skiaAtlas"/> the quads go through Skia's
    /// drawAtlas (the GPU path's draw call) instead of the CPU blitter used for raster canvases.
    /// </summary>
    public Pixels RenderFrame(bool skiaAtlas = false)
    {
        var info = new SKImageInfo(WidthPx, HeightPx, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Magenta);
        surface.Canvas.Scale((float)Metrics.Key.Scale);
        Renderer.Render(surface.Canvas, null, Frame, skiaAtlas ? null : surface);
        var data = new byte[info.BytesSize];
        surface.ReadPixels(info, System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(data, 0), info.RowBytes, 0, 0);
        return new Pixels(data, WidthPx, HeightPx);
    }

    /// <summary>Pixel rectangle of cells, inset to avoid neighbour bleed.</summary>
    public (int X0, int Y0, int X1, int Y1) CellRect(int row, int col, int cols = 1, int inset = 1) =>
        (col * Metrics.CellWidthPx + inset, row * Metrics.CellHeightPx + inset,
         (col + cols) * Metrics.CellWidthPx - inset, (row + 1) * Metrics.CellHeightPx - inset);

    public void Dispose()
    {
        Renderer.Dispose();
        Session.Dispose();
    }
}

internal sealed class Pixels(byte[] rgba, int width, int height)
{
    public int Width => width;
    public int Height => height;

    public uint At(int x, int y)
    {
        int i = (y * width + x) * 4;
        return Argb.FromArgb(rgba[i + 3], rgba[i], rgba[i + 1], rgba[i + 2]);
    }

    public IEnumerable<uint> In((int X0, int Y0, int X1, int Y1) r)
    {
        for (int y = r.Y0; y < r.Y1; y++)
            for (int x = r.X0; x < r.X1; x++)
                yield return At(x, y);
    }

    public byte[] Raw => rgba;
}
