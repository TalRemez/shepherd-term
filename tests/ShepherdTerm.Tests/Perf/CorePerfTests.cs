using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.Daemon;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;
using static ShepherdTerm.Tests.Perf.PerfHarness;

namespace ShepherdTerm.Tests.Perf;

/// <summary>
/// Stage-by-stage throughput of the output path without a real shell:
/// VtParser → TerminalBuffer (TerminalSession.FeedOutput) → daemon wire encoding → pipe → client decoding.
/// Opt-in (STERM_PERF=1); prints numbers, asserts nothing.
/// </summary>
[Trait("Category", "Perf")]
[Collection("DaemonIpc")]
public class CorePerfTests(ITestOutputHelper output)
{
    private const int Lines = 50_000;

    [Fact]
    public void Parse_StageBreakdown()
    {
        if (!Enabled) return;

        var plain = PlainLines(Lines);
        var coloured = ColouredLines(5_000);

        foreach (var (name, data) in new[] { ("plain 50k lines", plain), ("coloured 5k full lines", coloured) })
        {
            // 1. Parser only, no-op callbacks.
            var parserOnly = Measure(() =>
            {
                var p = new VtParser { OnPrint = _ => { }, OnExecute = _ => { }, OnCsiDispatch = (_, _, _) => { }, OnOscDispatch = _ => { }, OnEscSequence = (_, _) => { } };
                foreach (var chunk in Chunks(data, 4096)) p.Feed(chunk);
            }, iterations: 3);
            Report(output, $"[parse-only] {name}: {data.Length / 1024} KB  median {parserOnly.MedianMs:F0} ms  {Mbps(data.Length, parserOnly.MedianMs)}  alloc/iter {parserOnly.AllocPerIter / 1024} KB");

            foreach (var (cols, rows) in new[] { (120, 30), (200, 50), (240, 70) })
            {
                // 2. Full TerminalSession.FeedOutput (parser + buffer + scrollback), 4 KB chunks like the read loop.
                var chunks = Chunks(data, 4096).Select(s => s.ToArray()).ToList();
                var full = Measure(() =>
                {
                    using var s = new TerminalSession("perf", cols, rows);
                    foreach (var chunk in chunks) s.FeedOutput(chunk);
                }, iterations: 1, warmup: 0);
                Report(output, $"[FeedOutput {cols}x{rows}] {name}: median {full.MedianMs:F0} ms  {Mbps(data.Length, full.MedianMs)}  alloc/iter {full.AllocPerIter / 1048576} MB");
            }
        }
    }

    [Fact]
    public void ScrollUp_CostPerLineFeed()
    {
        if (!Enabled) return;
        foreach (var (cols, rows, max) in new[] { (120, 30, 10_000), (120, 30, 100), (240, 70, 10_000), (240, 70, 100) })
        {
            var buffer = new TerminalBuffer(cols, rows, max);
            const int n = 20_000;
            var r = Measure(() =>
            {
                for (int i = 0; i < n; i++) buffer.ScrollUp(1);
            }, iterations: 5);
            Report(output, $"[ScrollUp] {cols}x{rows} maxScrollback={max}: median {r.MedianMs * 1000 / n:F2} us, min {r.MinMs * 1000 / n:F2} us per line feed at bottom; alloc/line {r.AllocPerIter / n} B");
        }
    }

    /// <summary>Print cost without scrolling (CR only), and a row-pointer-rotation prototype of ScrollUp for comparison.</summary>
    [Fact]
    public void Print_NoScroll_And_RowRotationPrototype()
    {
        if (!Enabled) return;
        var sb = new StringBuilder();
        for (int i = 1; i <= 50_000; i++) sb.Append("line ").Append(i).Append(" with some text\r");
        var data = Encoding.UTF8.GetBytes(sb.ToString());
        var chunks = Chunks(data, 4096).Select(s => s.ToArray()).ToList();
        var r = Measure(() => { using var s = new TerminalSession("p", 120, 30); foreach (var c in chunks) s.FeedOutput(c); }, iterations: 3);
        Report(output, $"[print no-scroll 120x30] 50k lines (CR only): {r.MedianMs:F0} ms = {r.MedianMs * 1000 / 50_000:F2} us/line, {Mbps(data.Length, r.MedianMs)}");

        // Prototype: jagged rows + rotate references (what a ring-of-rows screen would cost per LF).
        foreach (var (cols, rows) in new[] { (120, 30), (240, 70) })
        {
            var grid = new TerminalCell[rows][];
            for (int i = 0; i < rows; i++) grid[i] = new TerminalCell[cols];
            var scrollback = new ScrollbackBuffer<TerminalCell[]>(10_000);
            var blank = TerminalCell.Empty;
            const int n = 200_000;
            var p = Measure(() =>
            {
                for (int k = 0; k < n; k++)
                {
                    var top = grid[0];
                    Array.Copy(grid, 1, grid, 0, rows - 1);
                    scrollback.Add(top);                   // the row itself goes to scrollback, no cell copy
                    var fresh = new TerminalCell[cols];
                    Array.Fill(fresh, blank);
                    grid[rows - 1] = fresh;
                }
            }, iterations: 3);
            Report(output, $"[prototype row rotation {cols}x{rows}, new row per LF] median {p.MedianMs * 1000 / n:F2} us, min {p.MinMs * 1000 / n:F2} us per line feed");

            // Same, but recycle the row the full scrollback ring evicts (no steady-state allocation).
            var ring = new TerminalCell[10_000][];
            int head = 0, count = 0;
            var q = Measure(() =>
            {
                for (int k = 0; k < n; k++)
                {
                    var top = grid[0];
                    Array.Copy(grid, 1, grid, 0, rows - 1);
                    TerminalCell[] fresh;
                    if (count == ring.Length) { fresh = ring[head]; ring[head] = top; head = (head + 1) % ring.Length; }
                    else { ring[(head + count++) % ring.Length] = top; fresh = new TerminalCell[cols]; }
                    Array.Fill(fresh, blank);
                    grid[rows - 1] = fresh;
                }
            }, iterations: 3);
            Report(output, $"[prototype row rotation {cols}x{rows}, recycled rows] median {q.MedianMs * 1000 / n:F2} us, min {q.MinMs * 1000 / n:F2} us per line feed");
        }
    }

    [Fact]
    public void Wire_EncodeDecode_PerChunk()
    {
        if (!Enabled) return;
        foreach (var size in new[] { 16, 256, 4096 })
        {
            var chunk = new byte[size];
            new Random(1).NextBytes(chunk);
            int n = Math.Max(2000, 20_000_000 / size / 4);
            byte[]? line = null;

            var enc = Measure(() =>
            {
                for (int i = 0; i < n; i++)
                {
                    // Same as DaemonPipeServer: RawOutput → DaemonEvent JSON (base64) → UTF-8 in the writer loop.
                    var json = JsonSerializer.Serialize(new DaemonEvent { Type = DaemonMessageTypes.EventOutput, PaneId = "0123456789abcdef0123456789abcdef", Data = Convert.ToBase64String(chunk) });
                    line = Encoding.UTF8.GetBytes(json);
                }
            }, iterations: 3);

            var dec = Measure(() =>
            {
                for (int i = 0; i < n; i++)
                {
                    // Same as DaemonClient: PipeLineReader string → DaemonWireMessage → base64 decode.
                    var s = Encoding.UTF8.GetString(line!);
                    var msg = JsonSerializer.Deserialize<DaemonWireMessage>(s)!;
                    _ = Convert.FromBase64String(msg.Data!);
                }
            }, iterations: 3);

            long total = (long)n * size;
            Report(output, $"[wire {size} B chunks] encode {enc.MedianMs * 1000 / n:F2} us/chunk ({Mbps(total, enc.MedianMs)}, {enc.AllocPerIter / n} B alloc/chunk)  decode {dec.MedianMs * 1000 / n:F2} us/chunk ({Mbps(total, dec.MedianMs)}, {dec.AllocPerIter / n} B alloc/chunk)  wire bytes/payload {(double)line!.Length / size:F2}x");
        }
    }

    /// <summary>Real DaemonPipeServer + DaemonClient over a named pipe; output injected by a host that (optionally) parses first like the daemon.</summary>
    [Fact]
    public async Task Pipe_EndToEnd_InProcess()
    {
        if (!Enabled) return;
        var data = PlainLines(Lines);
        foreach (var (daemonParse, clientParse, chunkSize) in new[] { (false, false, 4096), (true, false, 4096), (true, true, 4096), (false, false, 64), (true, true, 64) })
        {
            var pipe = "sterm-perf-" + Guid.NewGuid().ToString("N");
            var host = new PumpHost(daemonParse);
            using var server = new DaemonPipeServer(host, pipe);
            server.Start();
            using var client = new DaemonClient(pipe) { ExpectedBuildIdProvider = () => null, DaemonLauncher = () => false };
            if (!client.TryConnect(5000)) { Report(output, "[pipe] connect failed"); return; }
            (await client.CreateSessionAsync("p", 120, 30)).Should().NotBeNull();

            var ui = new TerminalSession("ui", 120, 30) { DaemonWrite = _ => Task.CompletedTask, DaemonResize = (_, _) => Task.CompletedTask };
            long received = 0;
            var done = new ManualResetEventSlim();
            client.RawOutputReceived += (_, bytes) =>
            {
                if (clientParse) ui.FeedOutput(bytes);
                if (Interlocked.Add(ref received, bytes.Length) >= data.Length) done.Set();
            };

            var sw = Stopwatch.StartNew();
            foreach (var chunk in Chunks(data, chunkSize)) host.Emit("p", chunk.ToArray());
            double producedMs = sw.Elapsed.TotalMilliseconds;
            done.Wait(TimeSpan.FromSeconds(120));
            double ms = sw.Elapsed.TotalMilliseconds;
            Report(output, $"[pipe e2e chunk={chunkSize} daemonParse={daemonParse} clientParse={clientParse}] {data.Length / 1024} KB in {ms:F0} ms = {Mbps(data.Length, ms)} (producer done at {producedMs:F0} ms)");
            ui.Dispose();
        }
    }

    [Fact]
    public void Snapshot_CostUnderLock()
    {
        if (!Enabled) return;
        using var s = new TerminalSession("snap", 200, 50);
        foreach (var chunk in Chunks(ColouredLines(10_000, 200), 4096)) s.FeedOutput(chunk.ToArray());
        TerminalBufferSnapshot? snap = null;
        var create = Measure(() => snap = s.CreateBufferSnapshot(3000), iterations: 5);
        string? json = null;
        var ser = Measure(() => json = snap!.ToJson(), iterations: 5);
        Report(output, $"[snapshot 200x50, 3000 coloured lines] CreateBufferSnapshot (holds SyncRoot) {create.MedianMs:F1} ms, {create.AllocPerIter / 1024} KB; ToJson {ser.MedianMs:F1} ms, json {json!.Length / 1024} KB");

        using var p = new TerminalSession("snap2", 200, 50);
        foreach (var chunk in Chunks(PlainLines(10_000), 4096)) p.FeedOutput(chunk.ToArray());
        var createPlain = Measure(() => snap = p.CreateBufferSnapshot(3000), iterations: 5);
        Report(output, $"[snapshot 200x50, 3000 plain lines] CreateBufferSnapshot {createPlain.MedianMs:F1} ms, {createPlain.AllocPerIter / 1024} KB");
    }

    [Fact]
    public void PerChunk_Trackers()
    {
        if (!Enabled) return;
        var tracker = new PaneActivityTracker();
        tracker.OnOutput("p", 1);
        const int n = 1_000_000;
        var t = Measure(() => { for (int i = 0; i < n; i++) tracker.OnOutput("p", 4096); }, iterations: 3);
        Report(output, $"[PaneActivityTracker.OnOutput] {t.MedianMs * 1e6 / n:F0} ns/chunk, {t.AllocPerIter / n} B alloc/chunk");

        // OSC 133 marks with output between them (CommandBlockTracker.OnMark inside the parser).
        var sb = new StringBuilder();
        for (int i = 0; i < 5000; i++)
            sb.Append("\u001b]133;A\u0007PS> \u001b]133;B\u0007dir\r\n\u001b]133;C\u0007").Append("output line\r\n", 0, 13).Append("\u001b]133;D;0\u0007");
        var marks = Encoding.UTF8.GetBytes(sb.ToString());
        var withMarks = Measure(() => { using var s = new TerminalSession("m", 120, 30); foreach (var c in Chunks(marks, 4096)) s.FeedOutput(c.ToArray()); }, iterations: 3);
        var noMarks = Encoding.UTF8.GetBytes(System.Text.RegularExpressions.Regex.Replace(sb.ToString(), "\u001b\\]133;[^\u0007]*\u0007", ""));
        var without = Measure(() => { using var s = new TerminalSession("m", 120, 30); foreach (var c in Chunks(noMarks, 4096)) s.FeedOutput(c.ToArray()); }, iterations: 3);
        Report(output, $"[CommandBlockTracker] 5000 prompts with OSC133 {withMarks.MedianMs:F1} ms vs stripped {without.MedianMs:F1} ms");

        // Per-chunk fixed cost of FeedOutput itself (lock + ToArray + events) with tiny chunks.
        using var tiny = new TerminalSession("tiny", 120, 30);
        var one = new byte[] { (byte)'x' };
        var tc = Measure(() => { for (int i = 0; i < 200_000; i++) tiny.FeedOutput(one); }, iterations: 3);
        Report(output, $"[FeedOutput 1-byte chunk] {tc.MedianMs * 1e6 / 200_000:F0} ns/chunk, {tc.AllocPerIter / 200_000} B alloc/chunk");
    }

    private sealed class PumpHost(bool parse) : IDaemonSessionHost
    {
        private readonly TerminalSession _session = new("daemon-side", 120, 30);
        public event Action<string, byte[]>? RawOutput;
        public event Action<string, int>? SessionExited { add { } remove { } }
        public event Action<string, string>? TitleChanged { add { } remove { } }
        public event Action<string, string>? CwdChanged { add { } remove { } }
        public event Action<string>? BellReceived { add { } remove { } }
        public int ActiveSessionCount => 1;
        public int LiveSessionCount => 1;

        public void Emit(string pane, byte[] chunk)
        {
            if (parse) _session.FeedOutput(chunk); // the daemon parses before forwarding (TerminalSession.ReadLoop)
            RawOutput?.Invoke(pane, chunk);
        }

        public DaemonSessionInfo CreateSession(string paneId, int cols, int rows, string? workingDirectory, string? command, IReadOnlyDictionary<string, string>? environment = null)
            => new() { PaneId = paneId, Cols = cols, Rows = rows, IsRunning = true };
        public void WriteToSession(string paneId, byte[] data) { }
        public void ResizeSession(string paneId, int cols, int rows) { }
        public void CloseSession(string paneId) { }
        public List<DaemonSessionInfo> ListSessions() => [];
        public string? GetSnapshot(string paneId) => null;
    }
}
