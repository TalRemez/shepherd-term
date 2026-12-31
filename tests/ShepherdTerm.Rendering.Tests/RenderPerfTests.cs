using System.Diagnostics;
using System.Text;
using ShepherdTerm.Core.Terminal;
using Xunit;
using Xunit.Abstractions;

namespace ShepherdTerm.Rendering.Tests;

/// <summary>
/// Opt-in UI-thread cost of the Avalonia renderer without a window: viewport copy under the lock +
/// <see cref="FrameBuilder"/> (what the Avalonia pane does per frame on the UI thread), plus the
/// atlas renderer on a CPU raster canvas (software fallback; the app draws on the GPU). Same
/// content and grid (207 x 58) as the WPF RenderPerfTests.
/// Run: <c>$env:STERM_PERF='1'; dotnet test tests/ShepherdTerm.Rendering.Tests -c Release --filter "Category=Perf" --logger "console;verbosity=detailed"</c>.
/// </summary>
[Trait("Category", "Perf")]
public class RenderPerfTests(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("STERM_PERF") == "1";
    private const int Cols = 207, Rows = 58;

    private void Report(string line)
    {
        output.WriteLine(line);
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "sterm-perf", "results.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] [avalonia-headless] {line}{Environment.NewLine}");
        }
        catch { }
    }

    private static string Fmt(List<double> xs)
    {
        xs.Sort();
        return $"median {xs[xs.Count / 2]:F2} ms  p90 {xs[(int)(xs.Count * 0.9)]:F2} ms  max {xs[^1]:F2} ms";
    }

    private static string PlainScreen(int lines, int offset = 0)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < lines; i++)
            sb.Append($"line {i + offset} with some text: warning at src/Foo/Bar.cs(12,5) see https://example.com/x/{i} ERROR 404 passed 12.5ms\r\n");
        return sb.ToString();
    }

    private static string ColouredScreen(int lines, int cols, int offset = 0)
    {
        var sb = new StringBuilder();
        string[] words = ["error:", "warning", "src/Foo/Bar.cs(12,5):", "https://example.com/x", "OK", "12.5ms", "passed", "[INFO]"];
        for (int i = 0; i < lines; i++)
        {
            int len = 0, w = 0;
            while (len < cols - 24)
            {
                var word = words[(i + offset + w) % words.Length];
                sb.Append("\u001b[").Append(31 + (w % 7)).Append('m').Append(word).Append("\u001b[0m ");
                len += word.Length + 1;
                w++;
            }
            sb.Append("\r\n");
        }
        return sb.ToString();
    }

    private static string Osc(string body) => $"\u001b]{body}\u0007";

    /// <summary>Coloured output as shell-integrated commands: prompt + command, 7 output rows, exit code (every 3rd fails).</summary>
    private static string BlockScreen(int lines, int cols, int offset = 0)
    {
        var sb = new StringBuilder();
        for (int b = 0; b * 8 < lines; b++)
        {
            sb.Append(Osc("133;A")).Append("PS> ").Append(Osc("133;B")).Append("build step ").Append(b + offset).Append("\r\n").Append(Osc("133;C"));
            sb.Append(ColouredScreen(7, cols, offset + b));
            sb.Append(Osc($"133;D;{((b + offset) % 3 == 0 ? 1 : 0)}"));
        }
        return sb.ToString();
    }

    private static List<double> Time(int n, Action body, Action? before = null)
    {
        var xs = new List<double>(n);
        for (int i = 0; i < n + 3; i++)
        {
            before?.Invoke();
            var sw = Stopwatch.StartNew();
            body();
            if (i >= 3) xs.Add(sw.Elapsed.TotalMilliseconds);
        }
        return xs;
    }

    [Fact]
    public void FrameBuild_FullScreen()
    {
        if (!Enabled) return;
        var hl = HighlightRules.Build(true, null, null);
        var cases = new (string Name, HighlightRuleSet? Highlight, Func<string> Content)[]
        {
            ("plain, highlight off", null, () => PlainScreen(Rows)),
            ("16-colour words, highlight off", null, () => ColouredScreen(Rows, Cols)),
            ("plain, highlight ON (cache warm)", hl, () => PlainScreen(Rows)),
            ("empty screen", null, () => ""),
        };
        foreach (var (name, highlight, content) in cases)
        {
            using var h = new RenderHarness(Cols, Rows);
            h.Builder.Highlighting = highlight ?? HighlightRuleSet.Empty;
            h.Feed(content());
            var build = Time(40, () =>
            {
                using (h.Session.LockForRead())
                    h.Session.Buffer.CopyViewport(h.View, 0, Rows, Cols);
                h.Builder.Build(h.Frame, h.View, Cols, Rows, h.State);
            });
            h.Render();
            using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(h.WidthPx, h.HeightPx, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
            var raster = Time(20, () => h.Renderer.Render(surface.Canvas, null, h.Frame, surface));
            Report($"[headless {Cols}x{Rows}] {name}: UI copy+build {Fmt(build)}; CPU-raster draw {Fmt(raster)}");
        }

        // Command blocks: the same coloured output split into OSC 133 blocks (a block every 8 rows),
        // built through the pane's path (viewport copy + block snapshot in one lock, then the frame).
        foreach (var (name, blocks, hover, scroll) in new (string, BlockOptions, bool, int)[]
        {
            ("blocks OFF", BlockOptions.Off, false, 0),
            ("blocks ON", BlockOptions.AllOn, false, 0),
            ("blocks ON, hovered block + toolbar", BlockOptions.AllOn, true, 0),
            ("blocks ON, scrolled back (sticky header)", BlockOptions.AllOn, false, -30),
        })
        {
            using var h = new RenderHarness(Cols, Rows, blocks: blocks);
            h.Feed(BlockScreen(Rows * 2, Cols));
            h.Build(scroll);
            if (hover)
            {
                h.State.HoverBlock = h.Blocks.Blocks.Count > 0 ? h.Blocks.Blocks[^1].Block : null;
                h.State.HoverButton = 1;
                h.State.AtPrompt = true;
            }
            var build = Time(60, () => h.Build(scroll));
            Report($"[headless {Cols}x{Rows}] 16-colour words in OSC 133 blocks, {name}: UI copy+build {Fmt(build)}");
        }
        foreach (var (name, blocks) in new[] { ("blocks OFF", BlockOptions.Off), ("blocks ON", BlockOptions.AllOn) })
        {
            using var h = new RenderHarness(Cols, Rows, blocks: blocks);
            h.Feed(BlockScreen(Rows, Cols));
            int k = 0;
            var build = Time(30, () => h.Build(), () => h.Feed(BlockScreen(Rows, Cols, offset: 1000 * ++k)));
            Report($"[headless {Cols}x{Rows}] streaming new blocks, {name}: UI copy+build {Fmt(build)}");
        }

        foreach (var (name, highlight) in new[] { ("highlight off", (HighlightRuleSet?)null), ("highlight ON (cache misses)", hl) })
        {
            using var h = new RenderHarness(Cols, Rows);
            h.Builder.Highlighting = highlight ?? HighlightRuleSet.Empty;
            int k = 0;
            var build = Time(30, () =>
            {
                using (h.Session.LockForRead())
                    h.Session.Buffer.CopyViewport(h.View, 0, Rows, Cols);
                h.Builder.Build(h.Frame, h.View, Cols, Rows, h.State);
            }, () => h.Feed(PlainScreen(Rows, offset: 1000 * ++k)));
            Report($"[headless {Cols}x{Rows}] streaming new rows, {name}: UI copy+build {Fmt(build)}");
        }
    }
}
