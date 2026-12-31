using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.Perf;

/// <summary>Command-line options of the in-app perf harness (<c>--perf [scenarios] --perf-out file</c>).</summary>
public sealed class PerfOptions
{
    public HashSet<string> Scenarios { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OutFile { get; set; }
    public bool UseDaemon => Scenarios.Contains("shell") || Scenarios.Contains("startup");
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool Exit { get; set; } = true;

    public static PerfOptions? Parse(string[] args)
    {
        int i = Array.IndexOf(args, "--perf");
        if (i < 0)
            return null;
        var o = new PerfOptions();
        var list = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1] : "render,contention,scroll,drag,echo,memory";
        foreach (var s in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            o.Scenarios.Add(s);
        int j = Array.IndexOf(args, "--perf-out");
        if (j >= 0 && j + 1 < args.Length)
            o.OutFile = args[j + 1];
        if (args.Contains("--perf-keep-open"))
            o.Exit = false;
        // The window fits a 1080p screen; the pane itself is 1600 x 960 DIPs (see MainWindow).
        o.WindowWidth = 1200;
        o.WindowHeight = 760;
        return o;
    }
}

/// <summary>
/// Measures the Avalonia renderer inside the real app window on the real GPU path, with the same
/// content and scenarios as the WPF <c>RenderPerfTests</c> (tests/ShepherdTerm.UiTests/Perf):
/// UI-thread frame cost (the WPF number), render-thread encode cost, change → drawn latency,
/// wheel ticks, drag selection, echo → frame, lock wait while output streams, real-shell input
/// latency through the daemon, startup and memory. Results go to stdout-less sinks: the
/// <c>--perf-out</c> file and %TEMP%\sterm-perf\results.txt.
/// </summary>
public sealed class PerfRunner(PerfWindow window, PerfOptions options)
{
    private readonly TerminalView _view = window.Terminal;
    private readonly List<string> _lines = [];

    private void Report(string line)
    {
        _lines.Add(line);
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "sterm-perf", "results.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] [avalonia] {line}{Environment.NewLine}");
            if (options.OutFile != null)
                File.AppendAllText(options.OutFile, line + Environment.NewLine);
        }
        catch { }
    }

    private static string Fmt(List<double> xs)
    {
        if (xs.Count == 0) return "n/a";
        xs = xs.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList();
        if (xs.Count == 0) return "n/a";
        return $"median {xs[xs.Count / 2]:F2} ms  p90 {xs[(int)(xs.Count * 0.9)]:F2} ms  max {xs[^1]:F2} ms";
    }

    public async Task RunAsync()
    {
        try
        {
            Report($"=== Avalonia perf {DateTime.Now:yyyy-MM-dd HH:mm} pid {Environment.ProcessId} scale {window.RenderScaling:F2} rendering={Environment.GetEnvironmentVariable("STERM_AVALONIA_RENDERING") ?? "angle"} composition={Environment.GetEnvironmentVariable("STERM_AVALONIA_COMPOSITION") ?? "default"}");
            var s = options.Scenarios;
            if (s.Contains("startup")) await Startup();
            if (s.Contains("render")) await FullFrames();
            if (s.Contains("contention")) await Contention();
            if (s.Contains("scroll")) await Scroll();
            if (s.Contains("drag")) await Drag();
            if (s.Contains("echo")) await Echo();
            if (s.Contains("shell")) await ShellLatency(daemon: true);
            if (s.Contains("shell-local")) await ShellLatency(daemon: false);
            if (s.Contains("screenshot")) await Screenshot();
            if (s.Contains("memory")) Memory();
        }
        catch (Exception ex)
        {
            Report($"PERF FAILED: {ex}");
        }
        finally
        {
            Report("=== done");
            if (options.Exit)
                window.Close();
        }
    }

    // --- Content (same generators as the WPF RenderPerfTests) ---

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

    private static string UnicodeScreen(int lines)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < lines; i++)
            sb.Append($"\u001b[3{i % 7 + 1}m日本語テキスト {i}\u001b[0m café e\u0301 \U0001F600 \U0001F44D\U0001F3FD \uF07B \uE0B0 \U000F0219 → ✓ ✗ ─┼─ \u001b[1mbold\u001b[0m \u001b[3mitalic\u001b[0m \u001b[4munder\u001b[0m\r\n");
        return sb.ToString();
    }

    private TerminalSession NewHarnessSession(HighlightRuleSet? highlight = null)
    {
        var session = new TerminalSession("perf", _view.Columns, _view.VisibleRows)
        {
            DaemonWrite = _ => Task.CompletedTask,
            DaemonResize = (_, _) => Task.CompletedTask,
        };
        _view.SetTheme(new GhosttyTheme
        {
            Background = new TerminalColor(30, 30, 30),
            Foreground = new TerminalColor(220, 220, 220),
            FontFamily = "Consolas",
            FontSize = 14,
        });
        _view.Highlighting = highlight ?? HighlightRuleSet.Empty;
        // Same grid as the WPF harness (207 x 58 cells, Consolas 14).
        _view.Width = 207 * _view.CellWidth + 0.01;
        _view.Height = 58 * _view.CellHeight + 0.01;
        _view.UpdateLayout();
        _view.AttachSession(session);
        return session;
    }

    private static void Feed(TerminalSession s, string vt) => s.FeedOutput(Encoding.UTF8.GetBytes(vt));

    /// <summary>Waits until the render thread has drawn a frame built at or after now.</summary>
    private async Task<(long Sequence, long DrawnTs)> NextDrawnFrame(int timeoutMs = 1000)
    {
        long target = _view.LastBuiltSequence + 1;
        var sw = Stopwatch.StartNew();
        _view.RequestRender();
        while (Volatile.Read(ref _view.Stats.LastDrawnSequence) < target && sw.ElapsedMilliseconds < timeoutMs)
            await WaitDrawn(timeoutMs);
        return (Volatile.Read(ref _view.Stats.LastDrawnSequence), Volatile.Read(ref _view.Stats.LastDrawnTimestamp));
    }

    /// <summary>Event-driven wait for the render thread's next drawn frame (no timer-resolution polling).</summary>
    private async Task WaitDrawn(int timeoutMs = 1000)
    {
        var t = _view.Stats.NextFrameDrawn();
        await Task.WhenAny(t, Task.Delay(timeoutMs));
    }

    private async Task Settle()
    {
        for (int i = 0; i < 3; i++)
            await NextDrawnFrame();
        await Task.Delay(50);
    }

    // --- Scenarios ---

    private async Task FullFrames()
    {
        var hl = HighlightRules.Build(true, null, null);
        var cases = new (string Name, HighlightRuleSet? Highlight, Func<TerminalSession, string> Content)[]
        {
            ("plain, highlight off", null, _ => PlainScreen(_view.VisibleRows)),
            ("16-colour words, highlight off", null, _ => ColouredScreen(_view.VisibleRows, _view.Columns)),
            ("plain, highlight ON (cache warm)", hl, _ => PlainScreen(_view.VisibleRows)),
            ("unicode/CJK/emoji/nerd icons", null, _ => UnicodeScreen(_view.VisibleRows)),
            ("empty screen", null, _ => ""),
        };
        foreach (var (name, highlight, content) in cases)
        {
            var session = NewHarnessSession(highlight);
            await Settle();
            Feed(session, content(session));
            await Settle();

            // UI-thread cost per frame: lock + viewport copy + frame build (what WPF's Render() measures).
            var build = new List<double>();
            for (int i = 0; i < 43; i++)
            {
                var sw = Stopwatch.StartNew();
                var f = _view.BuildFrame();
                double ms = sw.Elapsed.TotalMilliseconds;
                _view.RecycleFrame(f);
                if (i >= 3) build.Add(ms);
            }

            // Real pipeline: build → render thread draws (encode) → next frame; frame period too.
            _view.Stats.Reset();
            var period = new List<double>();
            long last = 0;
            for (int i = 0; i < 40; i++)
            {
                var (_, ts) = await NextDrawnFrame();
                if (last != 0) period.Add(Stopwatch.GetElapsedTime(last, ts).TotalMilliseconds);
                last = ts;
            }
            var draw = _view.Stats.DrawTimes();
            Report($"[render {_view.Columns}x{_view.VisibleRows}] {name}: UI build {Fmt(build)}; render-thread draw {Fmt(draw)}; frame period {Fmt(period)}; draw calls {_view.Stats.LastDrawCalls}");
        }

        // Streaming new rows every frame (output in flight): UI build + draw per frame.
        foreach (var (name, highlight) in new[] { ("highlight off", (HighlightRuleSet?)null), ("highlight ON (cache misses)", hl) })
        {
            var session = NewHarnessSession(highlight);
            await Settle();
            var build = new List<double>();
            _view.Stats.Reset();
            for (int k = 1; k <= 30; k++)
            {
                Feed(session, highlight == null ? ColouredScreen(_view.VisibleRows, _view.Columns, offset: 1000 * k) : PlainScreen(_view.VisibleRows, offset: 1000 * k));
                var sw = Stopwatch.StartNew();
                var f = _view.BuildFrame();
                build.Add(sw.Elapsed.TotalMilliseconds);
                _view.RecycleFrame(f);
                await NextDrawnFrame();
            }
            Report($"[render {_view.Columns}x{_view.VisibleRows}] streaming new rows, {name}: UI build {Fmt(build)}; render-thread draw {Fmt(_view.Stats.DrawTimes())}");
        }
    }

    private async Task Contention()
    {
        var session = NewHarnessSession();
        await Settle();
        var chunk = Encoding.UTF8.GetBytes(PlainScreen(160));
        var pieces = Enumerable.Range(0, (chunk.Length + 4095) / 4096).Select(i => chunk.AsSpan(i * 4096, Math.Min(4096, chunk.Length - i * 4096)).ToArray()).ToList();
        using var stop = new CancellationTokenSource();
        long fed = 0;
        var feeder = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
                foreach (var p in pieces)
                {
                    session.FeedOutput(p);
                    Interlocked.Add(ref fed, p.Length);
                }
        }) { IsBackground = true };
        feeder.Start();
        await Task.Delay(200);

        var lockWait = new List<double>();
        var readLockWait = new List<double>();
        var build = new List<double>();
        for (int i = 0; i < 40; i++)
        {
            var sw = Stopwatch.StartNew();
            lock (session.SyncRoot) lockWait.Add(sw.Elapsed.TotalMilliseconds);
            sw.Restart();
            using (session.LockForRead()) readLockWait.Add(sw.Elapsed.TotalMilliseconds);
            sw.Restart();
            var f = _view.BuildFrame();
            build.Add(sw.Elapsed.TotalMilliseconds);
            _view.RecycleFrame(f);
            await Task.Delay(5);
        }
        _view.Stats.Reset();
        long fed0 = Interlocked.Read(ref fed);
        var t = Stopwatch.StartNew();
        await Task.Delay(1000);
        double mbps = (Interlocked.Read(ref fed) - fed0) / 1048576.0 / t.Elapsed.TotalSeconds;
        long frames = _view.Stats.FramesDrawn;
        stop.Cancel();
        feeder.Join();
        Report($"[contention {_view.Columns}x{_view.VisibleRows}] while streaming: UI lock wait {Fmt(lockWait)}; LockForRead wait {Fmt(readLockWait)}; UI build {Fmt(build)}; frames drawn/s {frames / t.Elapsed.TotalSeconds:F0}; output→drawn {Fmt(_view.Stats.Latencies())}; parse rate {mbps:F2} MB/s");
    }

    private async Task Scroll()
    {
        var session = NewHarnessSession();
        for (int i = 0; i < 10; i++) Feed(session, ColouredScreen(1000, _view.Columns, offset: i));
        await Settle();
        _view.ScrollByLines(-5000);
        await Settle();

        var tick = new List<double>();
        for (int i = 0; i < 100; i++)
        {
            var sw = Stopwatch.StartNew();
            _view.ScrollByLines(i < 50 ? -3 : 3);
            var f = _view.BuildFrame();
            tick.Add(sw.Elapsed.TotalMilliseconds);
            _view.RecycleFrame(f);
        }
        // End to end through the scheduler: tick → frame drawn on the render thread.
        var e2e = new List<double>();
        for (int i = 0; i < 60; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            _view.ScrollByLines(i < 30 ? -3 : 3);
            var (_, ts) = await NextDrawnFrame();
            e2e.Add(Stopwatch.GetElapsedTime(t0, ts).TotalMilliseconds);
            await Task.Delay(20);
        }
        Report($"[scroll {_view.Columns}x{_view.VisibleRows}, scrollback {session.Buffer.ScrollbackCount}] wheel tick (ScrollByLines + UI build) {Fmt(tick)}; tick → drawn {Fmt(e2e)}");
    }

    private async Task Drag()
    {
        var session = NewHarnessSession();
        Feed(session, PlainScreen(_view.VisibleRows));
        await Settle();
        double cw = _view.CellWidth, ch = _view.CellHeight;
        _view.HandleLeftButtonDown(new Point(2 * cw, 2 * ch), 1);
        var move = new List<double>();
        for (int i = 0; i < 100; i++)
        {
            var p = new Point((i * 7 % _view.Columns) * cw + 1, (2 + i % (_view.VisibleRows - 3)) * ch + 1);
            var sw = Stopwatch.StartNew();
            _view.HandleMouseMoveAt(p);
            var f = _view.BuildFrame();
            move.Add(sw.Elapsed.TotalMilliseconds);
            _view.RecycleFrame(f);
        }
        var e2e = new List<double>();
        for (int i = 0; i < 60; i++)
        {
            var p = new Point((i * 11 % _view.Columns) * cw + 1, (3 + i % (_view.VisibleRows - 4)) * ch + 1);
            long t0 = Stopwatch.GetTimestamp();
            _view.HandleMouseMoveAt(p);
            var (_, ts) = await NextDrawnFrame();
            e2e.Add(Stopwatch.GetElapsedTime(t0, ts).TotalMilliseconds);
            await Task.Delay(16);
        }
        Report($"[mouse] drag move + UI build {Fmt(move)}; drag move → drawn {Fmt(e2e)}");
    }

    private async Task Echo()
    {
        var session = NewHarnessSession();
        Feed(session, PlainScreen(_view.VisibleRows - 1));
        Feed(session, "PS C:\\src> ");
        await Settle();
        var built = new List<double>();
        var drawn = new List<double>();
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(20);
            _view.HandleTextInput("a");
            long t0 = 0, fed = 0;
            // The echo arrives on another thread, like the daemon listener / ConPTY reader.
            var feeder = new Thread(() =>
            {
                t0 = Stopwatch.GetTimestamp();
                Feed(session, "a");
                fed = Stopwatch.GetTimestamp();
            });
            feeder.Start();
            feeder.Join();
            var done = new TaskCompletionSource<(long Built, long Drawn)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _view.ProbeFrameAfter(fed, (b, d) => done.TrySetResult((b, d)));
            await Task.WhenAny(done.Task, Task.Delay(500));
            if (done.Task.IsCompleted)
            {
                var (b, d) = done.Task.Result;
                built.Add(Stopwatch.GetElapsedTime(t0, b).TotalMilliseconds);
                drawn.Add(Stopwatch.GetElapsedTime(t0, d).TotalMilliseconds);
            }
        }
        Report($"[typing] echo FeedOutput → frame built (UI) {Fmt(built)}; echo FeedOutput → frame drawn (render thread) {Fmt(drawn)}");
    }

    /// <summary>
    /// Keystroke → real shell echo → frame built (UI) / drawn (render thread), with cmd.exe and no
    /// profile; through the daemon (the app's normal path) or a local ConPTY session (the same
    /// setup as the WPF ShellLatencyPerfTests).
    /// </summary>
    private async Task ShellLatency(bool daemon)
    {
        string shell = OperatingSystem.IsWindows() ? "cmd.exe /Q /K prompt $G" : "/bin/sh";
        int cols = Math.Max(20, _view.Columns), rows = Math.Max(5, _view.VisibleRows);
        TerminalSession session;
        if (daemon)
        {
            session = App.Sessions.Start("perf-" + Guid.NewGuid().ToString("N")[..8], "perf", "perf", cols, rows, shell: shell);
        }
        else
        {
            session = new TerminalSession("perf-local", cols, rows);
            session.Start(command: shell);
        }
        _view.AttachSession(session);
        long outputTs = 0, parsedTs = 0;
        session.RawOutputReceived += _ => Interlocked.CompareExchange(ref outputTs, Stopwatch.GetTimestamp(), 0);
        session.OutputReceived += () => Interlocked.CompareExchange(ref parsedTs, Stopwatch.GetTimestamp(), 0);
        var wait = Stopwatch.StartNew();
        while (Interlocked.Read(ref outputTs) == 0 && wait.ElapsedMilliseconds < 10000)
            await Task.Delay(10);
        await Task.Delay(2000);
        await Settle();

        var keyToOutput = new List<double>();
        var keyToBuilt = new List<double>();
        var keyToDrawn = new List<double>();
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(60);
            Interlocked.Exchange(ref outputTs, 0);
            Interlocked.Exchange(ref parsedTs, 0);
            // Armed before the key: the first frame built after the echo was parsed (the output
            // handler sets parsedTs on the read thread), so no frame can be missed.
            var done = new TaskCompletionSource<(long Built, long Drawn)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _view.ProbeFrameAfter(() => Interlocked.Read(ref parsedTs), (b, d) => done.TrySetResult((b, d)));
            long t0 = Stopwatch.GetTimestamp();
            _view.HandleTextInput("x");
            await Task.WhenAny(done.Task, Task.Delay(1000));
            long ots = Interlocked.Read(ref outputTs);
            if (ots == 0)
            {
                keyToOutput.Add(double.NaN);
                keyToBuilt.Add(double.NaN);
                keyToDrawn.Add(double.NaN);
                continue;
            }
            keyToOutput.Add(Stopwatch.GetElapsedTime(t0, ots).TotalMilliseconds);
            if (done.Task.IsCompleted)
            {
                var (b, d) = done.Task.Result;
                keyToBuilt.Add(Stopwatch.GetElapsedTime(t0, b).TotalMilliseconds);
                keyToDrawn.Add(Stopwatch.GetElapsedTime(t0, d).TotalMilliseconds);
            }
        }
        session.Write("\u0003");
        Report($"[shell input latency, {(daemon ? "daemon" : "local ConPTY")} + cmd.exe] key → echo output arrives {Fmt(keyToOutput)}; key → echo frame built (UI) {Fmt(keyToBuilt)}; key → echo frame drawn (render thread) {Fmt(keyToDrawn)}");
        if (daemon)
            App.Sessions.Close(session.PaneId, session);
        else
            session.Dispose();
    }

    private async Task Startup()
    {
        // Process start → first frame drawn with the shell's prompt (daemon-backed pane).
        var started = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        var session = App.Sessions.Start("perf-" + Guid.NewGuid().ToString("N")[..8], "perf", "perf", Math.Max(20, _view.Columns), Math.Max(5, _view.VisibleRows),
            shell: OperatingSystem.IsWindows() ? "cmd.exe /Q /K prompt $G" : "/bin/sh");
        _view.AttachSession(session);
        var firstWindowFrame = DateTime.UtcNow;
        long outputTs = 0;
        session.RawOutputReceived += _ => Interlocked.CompareExchange(ref outputTs, Stopwatch.GetTimestamp(), 0);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 15000)
        {
            long ots = Interlocked.Read(ref outputTs);
            if (ots != 0 && _view.LastBuildTimestamp > ots && Volatile.Read(ref _view.Stats.LastDrawnSequence) >= _view.LastBuiltSequence)
                break;
            await Task.Delay(1);
        }
        var drawnAt = DateTime.UtcNow - TimeSpan.FromMilliseconds(Stopwatch.GetElapsedTime(Volatile.Read(ref _view.Stats.LastDrawnTimestamp)).TotalMilliseconds);
        Report($"[startup] process start → window shown {(firstWindowFrame - started).TotalMilliseconds:F0} ms; → first prompt frame drawn {(drawnAt - started).TotalMilliseconds:F0} ms (daemon {(App.Sessions.DaemonReady.IsCompletedSuccessfully && App.Sessions.DaemonReady.Result ? "connected" : "unavailable, local shell")})");
        App.Sessions.Close(session.PaneId, session);
    }

    /// <summary>Renders a correctness sample through the real GPU path and saves the window as PNG.</summary>
    private async Task Screenshot()
    {
        var session = NewHarnessSession(HighlightRules.Build(true, null, null));
        _view.Width = 100 * _view.CellWidth;
        _view.Height = 24 * _view.CellHeight;
        _view.UpdateLayout();
        await Settle();
        Feed(session, "\u001b[2J\u001b[H");
        Feed(session, "plain ASCII: The quick brown fox jumps over the lazy dog 0123456789 ~!@#$%^&*()_+{}|:\"<>?\r\n");
        Feed(session, "\u001b[31mred\u001b[32m green\u001b[33m yellow\u001b[34m blue\u001b[35m magenta\u001b[36m cyan\u001b[0m \u001b[1mbold\u001b[0m \u001b[3mitalic\u001b[0m \u001b[4munderline\u001b[0m \u001b[9mstrike\u001b[0m \u001b[2mdim\u001b[0m \u001b[7minverse\u001b[0m\r\n");
        Feed(session, "\u001b[38;2;255;128;0mtruecolor orange\u001b[0m \u001b[48;5;24m 256-colour bg \u001b[0m \u001b[41m red bg \u001b[0m\r\n");
        Feed(session, "wide: \u65E5\u672C\u8A9E\u30C6\u30AD\u30B9\u30C8 \u4E2D\u6587 \uD55C\uAD6D\uC5B4 | emoji: \U0001F600 \U0001F44D\U0001F3FD \U0001F468\u200D\U0001F469\u200D\U0001F467 \u2764\uFE0F |\r\n");
        Feed(session, "combining: cafe\u0301 n\u0303 a\u0308 | nerd: \uE0B0 \uF07B \uF113 \U000F0219 | box: \u250C\u2500\u252C\u2500\u2510 \u2502x\u2502 \u2514\u2500\u2534\u2500\u2518 | \u2713 \u2717 \u2192\r\n");
        Feed(session, "highlight rules: error: failed  warning: deprecated  passed  https://example.com/path  src/Foo/Bar.cs(12,5)\r\n");
        Feed(session, "PS C:\\src> ");
        _view.Focus();
        _view.HandleLeftButtonDown(new Point(4 * _view.CellWidth, 0.5 * _view.CellHeight), 1);
        _view.HandleMouseMoveAt(new Point(18 * _view.CellWidth, 0.5 * _view.CellHeight));
        await Settle();
        await Task.Delay(300);
        var path = Path.Combine(Path.GetTempPath(), "sterm-perf", "avalonia-screenshot.png");
        var compositor = global::Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(window)!.Compositor;
        using var bmp = await compositor.CreateCompositionVisualSnapshot(global::Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(window)!, window.RenderScaling);
        bmp.Save(path, new global::Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        Report($"[screenshot] {path}; {InkSummary(path)}");
    }

    /// <summary>
    /// Text evidence that the frame really has content (CI can't look at the PNG): the share of
    /// pixels that differ from the theme background, and how many distinct colors there are.
    /// </summary>
    private static string InkSummary(string pngPath)
    {
        // The compositor snapshot can't copy its pixels: decode the PNG we just wrote.
        using var decoded = SkiaSharp.SKBitmap.Decode(pngPath);
        if (decoded == null)
            return "screenshot could not be decoded";
        int w = decoded.Width, h = decoded.Height;
        using var rgba = decoded.Copy(SkiaSharp.SKColorType.Rgba8888);
        var pixels = rgba.Bytes;
        int ink = 0;
        var colors = new HashSet<int>();
        for (int i = 0; i < pixels.Length; i += 4)
        {
            // Theme background is (30, 30, 30); count anything clearly different (BGRA or RGBA alike).
            int r = pixels[i], g = pixels[i + 1], b = pixels[i + 2];
            if (Math.Abs(r - 30) + Math.Abs(g - 30) + Math.Abs(b - 30) > 24)
                ink++;
            if (colors.Count < 4096)
                colors.Add((r << 16) | (g << 8) | b);
        }
        return $"{w}x{h} px, {100.0 * ink / (w * h):F1}% non-background pixels, {colors.Count} distinct colors";
    }

    private void Memory()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var p = Process.GetCurrentProcess();
        p.Refresh();
        Report($"[memory] working set {p.WorkingSet64 / 1048576.0:F0} MB; private {p.PrivateMemorySize64 / 1048576.0:F0} MB; managed heap {GC.GetTotalMemory(false) / 1048576.0:F0} MB");
    }
}
