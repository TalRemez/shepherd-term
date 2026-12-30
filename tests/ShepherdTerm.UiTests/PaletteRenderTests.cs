using System.Text;
using System.Windows.Media;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>Indexed cell colors are resolved through the active theme's palette when drawing.</summary>
public class PaletteRenderTests
{
    private const string HideCursor = "\x1b[?25l";

    private static readonly TerminalColor CustomRed = new(0x12, 0x34, 0xF0);
    private static readonly TerminalColor CustomGreen = new(0xE0, 0x80, 0x10);
    private static readonly TerminalColor CustomBrightRed = new(0x10, 0xF0, 0x20);

    private static GhosttyTheme CustomTheme()
    {
        var theme = new GhosttyTheme
        {
            Background = new TerminalColor(TerminalHarness.Bg.R, TerminalHarness.Bg.G, TerminalHarness.Bg.B),
            Foreground = new TerminalColor(TerminalHarness.Fg.R, TerminalHarness.Fg.G, TerminalHarness.Fg.B),
        };
        theme.Palette[1] = CustomRed;
        theme.Palette[2] = CustomGreen;
        theme.Palette[9] = CustomBrightRed;
        return theme;
    }

    private static Color Wpf(TerminalColor c) => Color.FromRgb(c.R, c.G, c.B);

    private static void AssertFilled(TerminalHarness h, Pixels px, int col, int cols, Color expected, string because)
    {
        var rect = h.CellRect(0, col, cols, inset: 1);
        px.CountNear(rect, expected, 10).Should().Be(rect.Width * rect.Height, because);
    }

    [Fact]
    public void BasicBackground_UsesThemePalette() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(theme: CustomTheme());
        h.Feed(HideCursor + "\x1b[41m   \x1b[0m");
        AssertFilled(h, h.Snapshot(), 0, 3, Wpf(CustomRed), "SGR 41 must use palette[1], not a hardcoded red");
    });

    [Fact]
    public void ExtendedIndexedBackground_UsesThemePalette() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(theme: CustomTheme());
        h.Feed(HideCursor + "\x1b[48;5;2m   \x1b[0m");
        AssertFilled(h, h.Snapshot(), 0, 3, Wpf(CustomGreen), "48;5;2 must use palette[2]");
    });

    [Fact]
    public void Foreground_UsesThemePalette_AndBoldDoesNotBrighten() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(theme: CustomTheme());
        h.Feed(HideCursor + "\x1b[31m██\x1b[1m██\x1b[0m");
        var px = h.Snapshot();
        var normal = h.CellRect(0, 0, 2, inset: 2);
        var bold = h.CellRect(0, 2, 2, inset: 2);
        px.CountNear(normal, Wpf(CustomRed), 20).Should().BeGreaterThan(normal.Width * normal.Height / 3);
        px.CountNear(bold, Wpf(CustomRed), 20).Should().BeGreaterThan(bold.Width * bold.Height / 3,
            "bold palette 0-7 is not brightened (intense-as-bright off)");
        px.CountNear(bold, Wpf(CustomBrightRed), 40).Should().Be(0);
    });

    [Fact]
    public void Inverse_WithIndexedColors_ResolvesThroughPalette() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(theme: CustomTheme());
        h.Feed(HideCursor + "\x1b[7;32m  \x1b[0m" + "\x1b[7;38;5;1;48;5;2m  \x1b[0m");
        var px = h.Snapshot();
        AssertFilled(h, px, 0, 2, Wpf(CustomGreen), "inverse fg palette[2] becomes the cell background");
        AssertFilled(h, px, 2, 2, Wpf(CustomRed), "inverse fg 38;5;1 becomes the cell background");

        var attr = h.Session.Buffer.CellAt(0, 2).Attribute;
        var (fg, bg) = h.Control.ResolveCellColors(attr, isSelected: false);
        bg.Should().Be(Wpf(CustomRed));
        fg.Should().Be(Wpf(CustomGreen));
    });

    [Fact]
    public void Index256_UsesStandardCube_WithSixteenColorPalette() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(theme: CustomTheme());
        h.Feed(HideCursor + "\x1b[48;5;196m  \x1b[0m");
        AssertFilled(h, h.Snapshot(), 0, 2, Color.FromRgb(255, 0, 0), "index 196 falls back to the xterm cube");
    });

    [Fact]
    public void Index256_UsesThemePalette_WhenItHas256Entries() => Sta.Run(() =>
    {
        var theme = CustomTheme();
        var palette = Enumerable.Range(0, 256).Select(TerminalColor.StandardRgb).ToArray();
        Array.Copy(theme.Palette, palette, 16);
        palette[196] = new TerminalColor(0x20, 0x40, 0x60);
        theme.Palette = palette;

        using var h = new TerminalHarness(theme: theme);
        h.Feed(HideCursor + "\x1b[48;5;196m  \x1b[0m");
        AssertFilled(h, h.Snapshot(), 0, 2, Color.FromRgb(0x20, 0x40, 0x60), "a 256-entry palette overrides the cube");
    });

    [Fact]
    public void ThemeChange_RecolorsExistingIndexedCells() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(theme: CustomTheme());
        h.Feed(HideCursor + "\x1b[41m   \x1b[0m");
        AssertFilled(h, h.Snapshot(), 0, 3, Wpf(CustomRed), "before");

        var updated = CustomTheme();
        updated.Palette[1] = new TerminalColor(0x90, 0x10, 0x90);
        h.Control.UpdateSettings(updated, "Consolas", 16);
        AssertFilled(h, h.Snapshot(), 0, 3, Color.FromRgb(0x90, 0x10, 0x90), "after the theme change");
    });

    [Fact]
    public void Truecolor_IsUnaffectedByPalette() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(theme: CustomTheme());
        h.Feed(HideCursor + "\x1b[48;2;170;0;0m  \x1b[0m");
        AssertFilled(h, h.Snapshot(), 0, 2, Color.FromRgb(170, 0, 0), "truecolor is drawn as-is");
    });

    [Fact]
    public void DefaultTheme_BlackBackground_IsVisibleOnDefaultBackground() => Sta.Run(() =>
    {
        // Default harness theme: default GhosttyTheme palette on the (30,30,30) background.
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "\x1b[40m   \x1b[0m");
        var px = h.Snapshot();
        var black = new GhosttyTheme().Palette[0];
        AssertFilled(h, px, 0, 3, Wpf(black), "SGR 40 paints palette[0]");
        Pixels.Distance(Wpf(black), TerminalHarness.Bg).Should().BeGreaterThan(30, "palette[0] must differ from the default background");
    });

    [Fact]
    public void RenderWhileOutputStreamsOnAnotherThread_DoesNotThrowOrDeadlock() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        Exception? feederError = null;
        var feeder = new Thread(() =>
        {
            try
            {
                var rng = new Random(5);
                for (int i = 0; i < 3000; i++)
                {
                    var sb = new StringBuilder();
                    sb.Append("\x1b[").Append(30 + rng.Next(8)).Append('m').Append(new string('#', rng.Next(1, 120))).Append("\r\n");
                    if (i % 7 == 0) sb.Append(rng.Next(2) == 0 ? "\x1b[?1049h" : "\x1b[?1049l");
                    if (i % 11 == 0) sb.Append("\x1b[2J\x1b[H");
                    if (i % 13 == 0) sb.Append("\x1b[3S");
                    h.Session.FeedOutput(Encoding.UTF8.GetBytes(sb.ToString()));
                    if (i % 97 == 0) h.Session.Resize(rng.Next(5, 120), rng.Next(3, 40));
                }
            }
            catch (Exception ex) { feederError = ex; }
        });
        feeder.Start();

        int frames = 0;
        while (feeder.IsAlive)
        {
            h.Control.Render();
            _ = h.Control.GetCursorRect();
            frames++;
        }

        feeder.Join();
        feederError.Should().BeNull();
        frames.Should().BeGreaterThan(0);
        h.Snapshot();
        h.Control.RenderFailures.Should().Be(0, "rendering must never observe a torn buffer");
    });
}
