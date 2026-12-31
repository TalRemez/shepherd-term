using System.Windows.Media;
using System.Windows.Threading;
using FluentAssertions;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>Renderer caches (colors, shaped text runs) must never change what is drawn.</summary>
public class RenderCacheTests
{
    private const string HideCursor = "\u001b[?25l";

    // The WCAG formula exactly as the renderer computed it per cell before the caches.
    private static double ReferenceLuminance(Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private static double ReferenceContrast(Color a, Color b)
    {
        double la = ReferenceLuminance(a), lb = ReferenceLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static Color ReferenceReadable(Color fg, Color bg, double minRatio) =>
        ReferenceContrast(fg, bg) >= minRatio ? fg
            : ReferenceLuminance(bg) > 0.4 ? Color.FromRgb(0x1E, 0x1E, 0x1E) : Color.FromRgb(0xE6, 0xE6, 0xE6);

    private static IEnumerable<(Color Fg, Color Bg)> ColorPairs()
    {
        var rng = new Random(1234);
        Color Next() => Color.FromRgb((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
        for (int i = 0; i < 2000; i++)
            yield return (Next(), Next());
        // Edge cases: identical, black/white, near the 0.03928 linear threshold.
        yield return (Colors.Black, Colors.Black);
        yield return (Colors.White, Colors.Black);
        yield return (Color.FromRgb(10, 10, 10), Color.FromRgb(11, 11, 11));
    }

    [Fact]
    public void ContrastRatio_EqualsTheUncachedFormula_Exactly()
    {
        for (int v = 0; v < 256; v++)
        {
            var c = Color.FromRgb((byte)v, (byte)v, (byte)v);
            ColorContrast.RelativeLuminance(c).Should().Be(ReferenceLuminance(c));
        }

        foreach (var (fg, bg) in ColorPairs())
            ColorContrast.ContrastRatio(fg, bg).Should().Be(ReferenceContrast(fg, bg));
    }

    [Fact]
    public void ReadableColorCache_ReturnsTheUncachedResult_OnMissAndHit()
    {
        var cache = new ReadableColorCache(2.0);
        foreach (var (fg, bg) in ColorPairs())
        {
            var expected = ReferenceReadable(fg, bg, 2.0);
            cache.Get(fg, bg).Should().Be(expected);
            cache.Get(fg, bg).Should().Be(expected);
        }
    }

    [Fact]
    public void ReadableColorCache_StaysBounded()
    {
        var cache = new ReadableColorCache(2.0, capacity: 16);
        foreach (var (fg, bg) in ColorPairs().Take(100))
            cache.Get(fg, bg);
        cache.Count.Should().BeLessThanOrEqualTo(16);
    }

    [Fact]
    public void EffectiveForeground_EqualsTheUncachedComputation() => Sta.Run(() =>
    {
        foreach (var (fg, bg) in ColorPairs().Take(200))
        {
            using var h = new TerminalHarness(theme: new GhosttyTheme
            {
                Background = new TerminalColor(bg.R, bg.G, bg.B),
                Foreground = new TerminalColor(fg.R, fg.G, fg.B),
            });
            h.Control.EffectiveBackground.Should().Be(bg);
            h.Control.EffectiveForeground.Should().Be(ReferenceReadable(fg, bg, 1.5));
        }
    });

    [Fact]
    public void ThemeChange_InvalidatesCachedThemeColors() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "Hello");
        h.Snapshot();
        h.Control.EffectiveForeground.Should().Be(TerminalHarness.Fg);

        var light = new GhosttyTheme
        {
            Background = new TerminalColor(250, 250, 250),
            Foreground = new TerminalColor(20, 40, 160),
        };
        h.Control.UpdateSettings(light, "Consolas", 16);

        h.Control.EffectiveBackground.Should().Be(Color.FromRgb(250, 250, 250));
        h.Control.EffectiveForeground.Should().Be(Color.FromRgb(20, 40, 160));
        var px = h.Snapshot();
        px.CountNear(h.CellRect(0, 0, 5), Color.FromRgb(20, 40, 160)).Should().BeGreaterThan(10, "text is drawn in the new theme's foreground");
    });

    [Fact]
    public void ThemeEditedInPlace_IsPickedUp() => Sta.Run(() =>
    {
        // The theme object is mutable; a cached color must not outlive an edit to it.
        using var h = new TerminalHarness();
        h.Control.EffectiveForeground.Should().Be(TerminalHarness.Fg);

        h.Control.CurrentTheme.Foreground = new TerminalColor(200, 120, 20);
        h.Control.CurrentTheme.Background = new TerminalColor(5, 5, 40);

        h.Control.EffectiveForeground.Should().Be(Color.FromRgb(200, 120, 20));
        h.Control.EffectiveBackground.Should().Be(Color.FromRgb(5, 5, 40));
    });

    [Fact]
    public void ThemeChange_ClearsSelectionContrastCache() => Sta.Run(() =>
    {
        var theme = new GhosttyTheme
        {
            Background = new TerminalColor(30, 30, 30),
            Foreground = new TerminalColor(220, 220, 220),
            SelectionBackground = new TerminalColor(200, 200, 200),
        };
        using var h = new TerminalHarness(theme: theme);
        h.Feed(HideCursor + "Hello");
        h.Control.Selection.StartSelection(0, 0);
        h.Control.Selection.ExtendSelection(0, 4);
        h.Snapshot();
        h.Control.SelectionReadableColors.Count.Should().BeGreaterThan(0);

        h.Control.UpdateSettings(new GhosttyTheme
        {
            Background = new TerminalColor(250, 250, 250),
            Foreground = new TerminalColor(10, 10, 10),
        }, "Consolas", 16);

        h.Control.SelectionReadableColors.Count.Should().Be(0);
    });

    [Fact]
    public void CachedTextRuns_DrawTheSamePixelsAsFormattedText() => Sta.Run(() =>
    {
        // Plain, bold, italic, dim, underline, colors, inverse, selection, wide/emoji/combining
        // neighbours (drawn per glyph), and the block cursor.
        const string esc = "\u001b";
        string text =
            "plain words  and  spaces: src/Foo.cs(12,5) -> => != 404 12.5ms\r\n" +
            $"{esc}[1mbold{esc}[0m {esc}[3mitalic{esc}[0m {esc}[1;3mboth{esc}[0m {esc}[2mdim{esc}[0m {esc}[4munder{esc}[0m {esc}[9mstrike{esc}[0m\r\n" +
            $"{esc}[31mred{esc}[0m {esc}[38;5;200m256{esc}[0m {esc}[38;2;250;100;20mtrue{esc}[0m {esc}[7minverse{esc}[0m {esc}[44mon blue{esc}[0m\r\n" +
            "wide 中文 emoji 😀 icon \uE0B0 e\u0301 tail\r\n" +
            "PS C:\\src> typing";

        Pixels Draw(bool cached, string font)
        {
            using var h = new TerminalHarness(width: 640, height: 160, font: font);
            h.Control.TextRuns.Enabled = cached;
            h.Control.IsPaneFocused = true;
            h.Feed(text);
            h.Control.Selection.StartSelection(1, 2);
            h.Control.Selection.ExtendSelection(2, 6);
            h.Snapshot();
            return h.Snapshot(); // second frame: replayed from the cache
        }

        foreach (var font in new[] { "Consolas", "Cascadia Mono" })
        {
            var expected = Draw(cached: false, font);
            var actual = Draw(cached: true, font);
            int differing = 0;
            for (int y = 0; y < expected.Height; y++)
                for (int x = 0; x < expected.Width; x++)
                    if (expected.At(x, y) != actual.At(x, y))
                        differing++;
            differing.Should().Be(0, $"cached runs must be pixel-identical ({font})");
        }
    });

    [Fact]
    public void TextRunCache_SecondFrame_ShapesNothingNew() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Feed(HideCursor + "error: failed at src/Foo.cs(12,5)\r\nsecond line of words");
        h.Control.Render();
        TextRunCache.IsSupported.Should().BeTrue("the WPF internals the cache replays are present");
        h.Control.TextRuns.Uncacheable.Should().Be(0);
        int misses = h.Control.TextRuns.Misses, hits = h.Control.TextRuns.Hits;

        h.Control.Render();

        h.Control.TextRuns.Misses.Should().Be(misses);
        h.Control.TextRuns.Hits.Should().BeGreaterThan(hits);
    });
}

/// <summary>Render scheduling: one frame per change, none for no-ops.</summary>
[Collection("RealTimeTimers")]
public class RenderSchedulingTests
{
    private static void DrainRenders(TerminalControl control)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        do
        {
            Sta.DoEvents(DispatcherPriority.ApplicationIdle);
            if (!control.IsRenderPending)
                return;
            Thread.Sleep(5);
        }
        while (DateTime.UtcNow < deadline);
        throw new TimeoutException("render never ran");
    }

    [Fact]
    public void ClearSelection_WithNoSelection_DoesNotQueueARender() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        DrainRenders(h.Control);
        int frames = h.Control.FrameCount;

        h.Control.Selection.ClearSelection();

        h.Control.IsRenderPending.Should().BeFalse();
        Sta.DoEvents(DispatcherPriority.ApplicationIdle);
        h.Control.FrameCount.Should().Be(frames);
    });

    [Fact]
    public void ClearSelection_WithASelection_QueuesARender() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        h.Control.Selection.StartSelection(0, 0);
        DrainRenders(h.Control);

        h.Control.Selection.ClearSelection();

        h.Control.IsRenderPending.Should().BeTrue();
    });

    [Fact]
    public void Typing_WithNothingSelected_QueuesNoExtraFrame() => Sta.Run(() =>
    {
        // Before, every keystroke drew a frame for the (empty) selection clear and another for the echo.
        using var h = new TerminalHarness();
        h.Feed("PS C:\\src> ");
        DrainRenders(h.Control);

        h.Control.HandleTextInput("a");

        h.Control.IsRenderPending.Should().BeFalse("only the echo should draw a frame");
        h.AllWrites.Should().Be("a");
    });

    [Fact]
    public void BurstOfOutput_RendersOneFrame() => Sta.Run(() =>
    {
        using var h = new TerminalHarness();
        DrainRenders(h.Control);
        int frames = h.Control.FrameCount;

        for (int i = 0; i < 50; i++)
            h.Feed($"line {i}\r\n");
        DrainRenders(h.Control);

        h.Control.FrameCount.Should().Be(frames + 1);
        h.Session.Buffer.GetLineText(h.Session.Buffer.CursorRow - 1).Should().StartWith("line 49");
    });

    [Fact]
    public void OutputRightAfterAFrame_IsStillDrawn() => Sta.Run(() =>
    {
        // Frames are capped at about one per display frame; a request inside that window is
        // deferred, never dropped.
        using var h = new TerminalHarness();
        h.Control.Render();
        int frames = h.Control.FrameCount;

        h.Feed("echo");
        DrainRenders(h.Control);

        // The point is "not dropped": under load another timer (e.g. cursor blink) may add a frame.
        h.Control.FrameCount.Should().BeGreaterThan(frames);
    });
}
