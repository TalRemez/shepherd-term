using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Terminal;
using Xunit;
using Xunit.Abstractions;

namespace ShepherdTerm.UiTests.Perf;

/// <summary>
/// Opt-in UI-thread cost measurements of <see cref="TerminalControl"/> (offscreen, no GPU):
/// frame build time (Render), scrolling, drag selection and the typing path.
/// Run: <c>$env:STERM_PERF='1'; dotnet test tests/ShepherdTerm.UiTests -c Release --filter "Category=Perf" --logger "console;verbosity=detailed"</c>.
/// Results are also appended to <c>%TEMP%\sterm-perf\results.txt</c>.
/// </summary>
[Trait("Category", "Perf")]
public class RenderPerfTests(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("STERM_PERF") == "1";

    // A maximized pane on a 1080p screen: ~205 x 58 cells with Consolas 14.
    private const double W = 1600, H = 960;
    private const int FontSize = 14;

    private void Report(string line)
    {
        output.WriteLine(line);
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "sterm-perf", "results.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
        }
        catch { }
    }

    private static (double Median, double P90, double Max) Stats(List<double> xs)
    {
        xs.Sort();
        return (xs[xs.Count / 2], xs[(int)(xs.Count * 0.9)], xs[^1]);
    }

    private static string Fmt(List<double> xs)
    {
        var (m, p, x) = Stats(xs);
        return $"median {m:F2} ms  p90 {p:F2} ms  max {x:F2} ms";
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

    private static string BlocksScreen(int commands, int outputLines)
    {
        var sb = new StringBuilder();
        for (int c = 0; c < commands; c++)
        {
            sb.Append("\u001b]133;A\u0007PS C:\\src> \u001b]133;B\u0007dir\r\n\u001b]133;C\u0007");
            for (int i = 0; i < outputLines; i++) sb.Append($"output {c}.{i} warning src/a.cs(1,2)\r\n");
            sb.Append($"\u001b]133;D;{c % 3}\u0007");
        }
        sb.Append("\u001b]133;A\u0007PS C:\\src> \u001b]133;B\u0007");
        return sb.ToString();
    }

    private static List<double> Frames(TerminalHarness h, int n, Action? before = null)
    {
        var xs = new List<double>(n);
        for (int i = 0; i < n + 3; i++)
        {
            before?.Invoke();
            var sw = Stopwatch.StartNew();
            h.Control.Render();
            if (i >= 3) xs.Add(sw.Elapsed.TotalMilliseconds);
        }
        return xs;
    }

    [Fact]
    public void Render_FullScreen_FrameCost()
    {
        if (!Enabled) return;
        Sta.Run(() =>
        {
            var hl = HighlightRules.Build(true, null, null);
            var cases = new (string Name, Func<TerminalHarness> Make, Func<TerminalHarness, string> Content)[]
            {
                ("plain, highlight off, blocks off", () => new TerminalHarness(W, H, fontSize: FontSize), h => PlainScreen(h.Control.VisibleRows)),
                ("16-colour words, highlight off", () => new TerminalHarness(W, H, fontSize: FontSize), h => ColouredScreen(h.Control.VisibleRows, h.Control.Columns)),
                ("plain, highlight ON (cache warm)", () => new TerminalHarness(W, H, fontSize: FontSize, highlight: hl), h => PlainScreen(h.Control.VisibleRows)),
                ("plain, blocks ON", () => new TerminalHarness(W, H, fontSize: FontSize, blocks: BlockOptions.AllOn), h => BlocksScreen(10, 4)),
                ("plain, highlight ON + blocks ON", () => new TerminalHarness(W, H, fontSize: FontSize, highlight: hl, blocks: BlockOptions.AllOn), h => BlocksScreen(10, 4)),
                ("empty screen", () => new TerminalHarness(W, H, fontSize: FontSize), _ => ""),
            };
            foreach (var (name, make, content) in cases)
            {
                using var h = make();
                h.Feed(content(h));
                var xs = Frames(h, 40);
                Report($"[render {h.Control.Columns}x{h.Control.VisibleRows}] {name}: {Fmt(xs)}");
            }

            // Highlight cache misses: every frame shows new rows (streaming output with highlight on).
            using (var h = new TerminalHarness(W, H, fontSize: FontSize, highlight: hl))
            {
                int k = 0;
                var xs = Frames(h, 30, () => h.Feed(PlainScreen(h.Control.VisibleRows, offset: 1000 * ++k)));
                Report($"[render {h.Control.Columns}x{h.Control.VisibleRows}] streaming new rows, highlight ON (cache misses): {Fmt(xs)}");
            }
            using (var h = new TerminalHarness(W, H, fontSize: FontSize))
            {
                int k = 0;
                var xs = Frames(h, 30, () => h.Feed(PlainScreen(h.Control.VisibleRows, offset: 1000 * ++k)));
                Report($"[render {h.Control.Columns}x{h.Control.VisibleRows}] streaming new rows, highlight off: {Fmt(xs)}");
            }

            // Where does a frame go? Colour resolution alone (per cell, incl. EffectiveForeground's contrast math).
            using (var h = new TerminalHarness(W, H, fontSize: FontSize))
            {
                var attr = TerminalAttribute.Default;
                int cells = h.Control.Columns * h.Control.VisibleRows;
                var sw = Stopwatch.StartNew();
                for (int f = 0; f < 20; f++)
                    for (int i = 0; i < cells; i++)
                        h.Control.ResolveCellColors(attr, false);
                Report($"[render parts] ResolveCellColors for one full frame ({cells} cells): {sw.Elapsed.TotalMilliseconds / 20:F2} ms");
            }
        });
    }

    /// <summary>Render while another thread streams output into the same session (SyncRoot contention).</summary>
    [Fact]
    public void Render_DuringStreamingOutput_LockWait()
    {
        if (!Enabled) return;
        Sta.Run(() =>
        {
            using var h = new TerminalHarness(W, H, fontSize: FontSize);
            var chunk = Encoding.UTF8.GetBytes(PlainScreen(160)); // ~16 KB, fed in 4 KB pieces like the read loop
            var pieces = Enumerable.Range(0, (chunk.Length + 4095) / 4096).Select(i => chunk.AsSpan(i * 4096, Math.Min(4096, chunk.Length - i * 4096)).ToArray()).ToList();
            using var stop = new CancellationTokenSource();
            long fed = 0;
            var feedChunkMs = new List<double>();
            var feeder = new Thread(() =>
            {
                while (!stop.IsCancellationRequested)
                    foreach (var p in pieces)
                    {
                        var sw = Stopwatch.StartNew();
                        h.Session.FeedOutput(p);
                        lock (feedChunkMs) feedChunkMs.Add(sw.Elapsed.TotalMilliseconds);
                        Interlocked.Add(ref fed, p.Length);
                    }
            }) { IsBackground = true };
            feeder.Start();
            Thread.Sleep(200);

            var lockWait = new List<double>();
            var frame = new List<double>();
            for (int i = 0; i < 40; i++)
            {
                var sw = Stopwatch.StartNew();
                lock (h.Session.SyncRoot) lockWait.Add(sw.Elapsed.TotalMilliseconds);
                sw.Restart();
                h.Control.Render();
                frame.Add(sw.Elapsed.TotalMilliseconds);
            }
            var sw2 = Stopwatch.StartNew();
            long fed0 = Interlocked.Read(ref fed);
            Thread.Sleep(1000);
            double mbps = (Interlocked.Read(ref fed) - fed0) / 1048576.0 / sw2.Elapsed.TotalSeconds;
            stop.Cancel();
            feeder.Join();
            List<double> chunks;
            lock (feedChunkMs) chunks = feedChunkMs.ToList();
            Report($"[contention {h.Control.Columns}x{h.Control.VisibleRows}] while streaming: UI lock wait {Fmt(lockWait)}; Render {Fmt(frame)}; FeedOutput per 4 KB chunk (lock held) {Fmt(chunks)}; parse rate {mbps:F2} MB/s");
        });
    }

    [Fact]
    public void Scroll_WheelTicks_InLongScrollback()
    {
        if (!Enabled) return;
        Sta.Run(() =>
        {
            var hl = HighlightRules.Build(true, null, null);
            foreach (var (name, highlight, blocks) in new[] { ("highlight off, blocks off", (HighlightRuleSet?)null, false), ("highlight ON", hl, false), ("blocks ON (collapsed blocks)", null, true), ("highlight ON + blocks ON", hl, true) })
            {
                using var h = new TerminalHarness(W, H, fontSize: FontSize, highlight: highlight, blocks: blocks ? BlockOptions.AllOn : null);
                if (blocks)
                {
                    h.Feed(BlocksScreen(400, 24)); // ~10k lines of scrollback in 400 command blocks
                    var all = h.Session.Blocks.Blocks.ToList();
                    for (int i = 0; i < all.Count; i += 3)
                        h.Control.SetBlockCollapsed(all[i], true);
                }
                else
                {
                    for (int i = 0; i < 10; i++) h.Feed(ColouredScreen(1000, h.Control.Columns, offset: i));
                }
                h.Control.Render();
                h.Control.ScrollByLines(-5000);
                h.Control.Render();

                var tick = new List<double>();
                var scrollOnly = new List<double>();
                for (int i = 0; i < 100; i++)
                {
                    var sw = Stopwatch.StartNew();
                    h.Control.ScrollByLines(i < 50 ? -3 : 3);
                    scrollOnly.Add(sw.Elapsed.TotalMilliseconds);
                    h.Control.Render(); // what the queued Render-priority dispatcher item does
                    tick.Add(sw.Elapsed.TotalMilliseconds);
                }
                Report($"[scroll {h.Control.Columns}x{h.Control.VisibleRows}, scrollback {h.Session.Buffer.ScrollbackCount}] {name}: wheel tick (ScrollByLines+Render) {Fmt(tick)}; ScrollByLines alone {Fmt(scrollOnly)}");
            }
        });
    }

    [Fact]
    public void Selection_DragAndHover()
    {
        if (!Enabled) return;
        Sta.Run(() =>
        {
            foreach (var blocks in new[] { false, true })
            {
                using var h = new TerminalHarness(W, H, fontSize: FontSize, blocks: blocks ? BlockOptions.AllOn : null);
                h.Feed(blocks ? BlocksScreen(20, 6) : PlainScreen(h.Control.VisibleRows));
                h.Control.Render();
                double cw = h.Control.CellWidth, ch = h.Control.CellHeight, left = h.Control.GridLeft;

                // Hover without buttons/modifiers (block hover hit-testing runs).
                var hover = new List<double>();
                for (int i = 0; i < 200; i++)
                {
                    var p = new Point(left + (i % h.Control.Columns) * cw + 1, (i % h.Control.VisibleRows) * ch + 1);
                    var sw = Stopwatch.StartNew();
                    h.Control.HandleMouseMoveAt(p, ModifierKeys.None);
                    hover.Add(sw.Elapsed.TotalMilliseconds);
                }

                // Ctrl+hover (URL + file path detection on the hovered row).
                var ctrlHover = new List<double>();
                for (int i = 0; i < 200; i++)
                {
                    var p = new Point(left + (i % h.Control.Columns) * cw + 1, (i / 4 % h.Control.VisibleRows) * ch + 1);
                    var sw = Stopwatch.StartNew();
                    h.Control.HandleMouseMoveAt(p, ModifierKeys.Control);
                    ctrlHover.Add(sw.Elapsed.TotalMilliseconds);
                }
                h.Control.HandleMouseMoveAt(new Point(1, 1), ModifierKeys.None);

                // Drag-select: button down, then moves across rows; each move queues a render (coalesced per dispatcher pass).
                h.Control.HandleLeftButtonDown(new Point(left + 2 * cw, 2 * ch), ModifierKeys.None, 1);
                var move = new List<double>();
                var moveAndRender = new List<double>();
                for (int i = 0; i < 100; i++)
                {
                    var p = new Point(left + (i * 7 % h.Control.Columns) * cw + 1, (2 + i % (h.Control.VisibleRows - 3)) * ch + 1);
                    var sw = Stopwatch.StartNew();
                    h.Control.HandleMouseMoveAt(p, ModifierKeys.None);
                    move.Add(sw.Elapsed.TotalMilliseconds);
                    h.Control.Render();
                    moveAndRender.Add(sw.Elapsed.TotalMilliseconds);
                }
                Report($"[mouse blocks={(blocks ? "ON" : "off")}] hover {Fmt(hover)}; Ctrl+hover {Fmt(ctrlHover)}; drag move (no render) {Fmt(move)}; drag move + Render {Fmt(moveAndRender)}");
            }
        });
    }

    [Fact]
    public void Typing_UiPath_RendersPerKeystroke()
    {
        if (!Enabled) return;
        Sta.Run(() =>
        {
            using var h = new TerminalHarness(W, H, fontSize: FontSize);
            h.Feed(PlainScreen(h.Control.VisibleRows - 1));
            h.Feed("PS C:\\src> ");
            Sta.DoEvents(DispatcherPriority.Background);
            var frameField = typeof(TerminalControl).GetField("_frameNumber", BindingFlags.NonPublic | BindingFlags.Instance)!;
            int Frame() => (int)frameField.GetValue(h.Control)!;

            var handle = new List<double>();
            var keyToEchoFrame = new List<double>();
            var framesPerKey = new List<double>();
            for (int i = 0; i < 40; i++)
            {
                Thread.Sleep(20); // ~50 keys/s: faster than anyone types
                int f0 = Frame();
                var sw = Stopwatch.StartNew();
                h.Control.HandleTextInput("a");
                handle.Add(sw.Elapsed.TotalMilliseconds);
                Sta.DoEvents(DispatcherPriority.Background); // the dispatcher runs whatever the key queued
                // The echo arrives on another thread (here: right away, ~1 ms in the real daemon path).
                var feeder = new Thread(() => h.Feed("a"));
                feeder.Start();
                feeder.Join();
                long t0 = Stopwatch.GetTimestamp();
                int before = Frame();
                // Renders are capped at about one per display frame, so a frame may be deferred
                // to the next composition tick: pump until it is drawn (or give up after 500 ms).
                while (Frame() == before && Stopwatch.GetElapsedTime(t0).TotalMilliseconds < 500)
                    Sta.DoEvents(DispatcherPriority.ApplicationIdle);
                keyToEchoFrame.Add(Frame() > before ? Stopwatch.GetElapsedTime(t0).TotalMilliseconds : double.NaN);
                framesPerKey.Add(Frame() - f0);
            }
            Report($"[typing] HandleTextInput (UI thread, excl. render) {Fmt(handle)}; echo FeedOutputâ†’frame rendered (idle dispatcher) {Fmt(keyToEchoFrame)}; full frames rendered per keystroke: {framesPerKey.Average():F1}");
        });
    }
}
