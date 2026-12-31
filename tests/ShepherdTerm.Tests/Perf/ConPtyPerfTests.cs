using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.Daemon;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;
using static ShepherdTerm.Tests.Perf.PerfHarness;

namespace ShepherdTerm.Tests.Perf;

/// <summary>
/// Real shells under ConPTY: output throughput and keystroke echo latency for
/// raw ConPTY (no parsing), a local TerminalSession and a daemon-backed session
/// (in-process DaemonSessionManager + DaemonPipeServer + DaemonClient on a private pipe).
/// Opt-in (STERM_PERF=1); prints numbers, asserts nothing.
/// </summary>
[Trait("Category", "Perf")]
[Trait("OS", "Windows")]
[Collection("DaemonIpc")]
[SupportedOSPlatform("windows")]
public class ConPtyPerfTests(ITestOutputHelper output)
{
    private const string Marker = "PERFDONE";
    private const string PowerShell = "powershell.exe -NoLogo -NoProfile";

    public enum Mode { RawConPty, RawOpenConsole, Local, Daemon }

    [Fact]
    public async Task Throughput_RealShell()
    {
        if (!Enabled || !OperatingSystem.IsWindows()) return;
        int lines = int.TryParse(Environment.GetEnvironmentVariable("STERM_PERF_LINES"), out var l) ? l : 50_000;
        var file = Path.Combine(Path.GetTempPath(), "sterm-perf", $"lines-{lines}.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (!File.Exists(file))
            File.WriteAllBytes(file, PlainLines(lines));
        long size = new FileInfo(file).Length;

        var commands = new (string Name, string Cmd)[]
        {
            ("startup only", $"cmd.exe /c echo {Marker}"),
            ($"cmd type {size / 1024} KB", $"cmd.exe /c \"type \"{file}\" & echo {Marker}\""),
            ($"pwsh Get-Content {size / 1024} KB", $"{PowerShell} -Command \"[Console]::Out.Write([IO.File]::ReadAllText('{file}')); 'PERF'+'DONE'\""),
            ($"pwsh 1..{lines} | %", $"{PowerShell} -Command \"1..{lines} | % {{ \\\"line $_ with some text\\\" }}; 'PERF'+'DONE'\""),
        };

        foreach (var (name, cmd) in commands)
            foreach (var mode in Enum.GetValues<Mode>().Where(m => m != Mode.RawOpenConsole || OpenConsolePty.Available))
            {
                var (ms, bytes) = await RunToMarker(mode, cmd, TimeSpan.FromSeconds(180));
                Report(output, $"[throughput {mode}] {name}: {(ms < 0 ? "TIMEOUT" : $"{ms:F0} ms")}, {bytes / 1024} KB of VT from ConPTY");
            }
    }

    [Fact]
    public async Task EchoLatency_RealShell()
    {
        if (!Enabled || !OperatingSystem.IsWindows()) return;
        foreach (var shell in new[] { "cmd.exe", PowerShell })
            foreach (var mode in Enum.GetValues<Mode>().Where(m => m != Mode.RawOpenConsole || OpenConsolePty.Available))
            {
                var (samples, detail) = await MeasureEcho(mode, shell, keys: 40);
                if (samples.Count == 0) { Report(output, $"[echo {mode}] {shell}: no samples"); continue; }
                samples.Sort();
                Report(output, $"[echo {mode}] {shell}: n={samples.Count} median {samples[samples.Count / 2]:F2} ms  p90 {samples[(int)(samples.Count * 0.9)]:F2} ms  max {samples[^1]:F2} ms {detail}");
            }
    }

    // ───────────────────────── plumbing ─────────────────────────

    private sealed class Rig : IDisposable
    {
        public Action<string>? Write;
        public readonly List<IDisposable> Owned = [];
        /// <summary>Raised with the bytes the "app" side has fully processed (raw: read; local/daemon: parsed into the UI buffer).</summary>
        public event Action<byte[]>? Processed;
        /// <summary>Daemon mode only: bytes the daemon-side session read from ConPTY (before the pipe).</summary>
        public event Action<byte[]>? DaemonRead;
        public TerminalSession? UiSession;
        public void RaiseProcessed(byte[] b) => Processed?.Invoke(b);
        public void RaiseDaemonRead(byte[] b) => DaemonRead?.Invoke(b);
        public void Dispose() { for (int i = Owned.Count - 1; i >= 0; i--) { try { Owned[i].Dispose(); } catch { } } }
    }

    private static async Task<Rig> StartRig(Mode mode, string command)
    {
        var rig = new Rig();
        switch (mode)
        {
            case Mode.RawConPty:
            case Mode.RawOpenConsole:
            {
                var console = mode == Mode.RawConPty ? PseudoConsole.Create(120, 30) : OpenConsolePty.Create(120, 30);
                var process = new TerminalProcess(console, command, Path.GetTempPath());
                var read = new FileStream(console.ReadPipe, FileAccess.Read);
                var write = new FileStream(console.WritePipe, FileAccess.Write);
                rig.Owned.Add(console); rig.Owned.Add(process); rig.Owned.Add(read); rig.Owned.Add(write);
                rig.Write = s => { var b = Encoding.UTF8.GetBytes(s); write.Write(b); write.Flush(); };
                var t = new Thread(() =>
                {
                    var buf = new byte[4096];
                    try
                    {
                        int n;
                        while ((n = read.Read(buf, 0, buf.Length)) > 0)
                            rig.RaiseProcessed(buf.AsSpan(0, n).ToArray());
                    }
                    catch { }
                }) { IsBackground = true };
                t.Start();
                break;
            }
            case Mode.Local:
            {
                var s = new TerminalSession("perf-local", 120, 30);
                rig.Owned.Add(s);
                rig.UiSession = s;
                s.RawOutputReceived += rig.RaiseProcessed; // raised after ParseLocked
                s.Start(command, Path.GetTempPath());
                rig.Write = s.Write;
                break;
            }
            case Mode.Daemon:
            {
                var pipe = "sterm-perf-" + Guid.NewGuid().ToString("N");
                var mgr = new DaemonSessionManager();
                var server = new DaemonPipeServer(mgr, pipe);
                server.Start();
                var client = new DaemonClient(pipe) { ExpectedBuildIdProvider = () => null, DaemonLauncher = () => false };
                rig.Owned.Add(mgr); rig.Owned.Add(server); rig.Owned.Add(client);
                if (!client.TryConnect(5000)) throw new InvalidOperationException("connect failed");
                var ui = new TerminalSession("perf-daemon", 120, 30)
                {
                    DaemonWrite = d => client.WriteAsync("perf-daemon", d),
                    DaemonResize = (c, r) => client.ResizeAsync("perf-daemon", c, r),
                };
                rig.Owned.Add(ui);
                rig.UiSession = ui;
                ui.RawOutputReceived += rig.RaiseProcessed;
                mgr.RawOutput += (_, d) => rig.RaiseDaemonRead(d);
                // Same as SurfaceViewModel.OnDaemonRawOutput.
                client.RawOutputReceived += (pane, d) => { if (pane == "perf-daemon") ui.FeedOutput(d); };
                var info = await client.CreateSessionAsync("perf-daemon", 120, 30, Path.GetTempPath(), command);
                if (info == null) throw new InvalidOperationException("create failed");
                rig.Write = ui.Write;
                break;
            }
        }
        return rig;
    }

    private static async Task<(double Ms, long Bytes)> RunToMarker(Mode mode, string command, TimeSpan timeout)
    {
        long total = 0;
        var done = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sw = Stopwatch.StartNew();
        var tail = new StringBuilder();
        using var rig = await StartRig(mode, command).ConfigureAwait(false);
        rig.Processed += bytes =>
        {
            Interlocked.Add(ref total, bytes.Length);
            lock (tail)
            {
                tail.Append(Encoding.UTF8.GetString(bytes));
                if (tail.ToString().Contains(Marker)) done.TrySetResult(sw.Elapsed.TotalMilliseconds);
                if (tail.Length > 64) tail.Remove(0, tail.Length - 64);
            }
        };
        var finished = await Task.WhenAny(done.Task, Task.Delay(timeout)).ConfigureAwait(false);
        return (finished == done.Task ? done.Task.Result : -1, Interlocked.Read(ref total));
    }

    private static async Task<(List<double> Samples, string Detail)> MeasureEcho(Mode mode, string shell, int keys)
    {
        using var rig = await StartRig(mode, shell).ConfigureAwait(false);
        long lastOutput = Stopwatch.GetTimestamp();
        var seen = new StringBuilder();
        rig.Processed += b => { Interlocked.Exchange(ref lastOutput, Stopwatch.GetTimestamp()); lock (seen) seen.Append(Encoding.UTF8.GetString(b)); };

        // Wait for the prompt: 1.5 s of silence after some output.
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(100).ConfigureAwait(false);
            bool any; lock (seen) any = seen.Length > 0;
            if (any && Stopwatch.GetElapsedTime(Interlocked.Read(ref lastOutput)) > TimeSpan.FromMilliseconds(1500)) break;
        }

        var samples = new List<double>();
        var daemonSamples = new List<double>();
        const string letters = "abcdefghijklmnopqrstuvwxyz";
        for (int i = 0; i < keys; i++)
        {
            char ch = letters[i % letters.Length];
            var got = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gotDaemon = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnProcessed(byte[] b) { if (Array.IndexOf(b, (byte)ch) >= 0) got.TrySetResult(Stopwatch.GetTimestamp()); }
            void OnDaemon(byte[] b) { if (Array.IndexOf(b, (byte)ch) >= 0) gotDaemon.TrySetResult(Stopwatch.GetTimestamp()); }
            rig.Processed += OnProcessed;
            rig.DaemonRead += OnDaemon;
            long t0 = Stopwatch.GetTimestamp();
            rig.Write!(ch.ToString());
            var finished = await Task.WhenAny(got.Task, Task.Delay(3000)).ConfigureAwait(false);
            rig.Processed -= OnProcessed;
            rig.DaemonRead -= OnDaemon;
            if (finished == got.Task)
            {
                samples.Add(Stopwatch.GetElapsedTime(t0, got.Task.Result).TotalMilliseconds);
                if (gotDaemon.Task.IsCompleted)
                    daemonSamples.Add(Stopwatch.GetElapsedTime(t0, gotDaemon.Task.Result).TotalMilliseconds);
            }
            await Task.Delay(60).ConfigureAwait(false); // let redraw traffic settle, like typing at ~15 cps
        }

        string detail = "";
        if (daemonSamples.Count > 0)
        {
            daemonSamples.Sort();
            detail = $"(daemon-side read median {daemonSamples[daemonSamples.Count / 2]:F2} ms → pipe+client adds {samples[samples.Count / 2] - daemonSamples[daemonSamples.Count / 2]:F2} ms)";
        }
        return (samples, detail);
    }

    /// <summary>
    /// ConPTY hosted by OpenConsole.exe through conpty.dll (NuGet Microsoft.Windows.Console.ConPTY,
    /// what Windows Terminal and VS Code ship) instead of the inbox conhost behind kernel32.
    /// Set STERM_PERF_CONPTY_DIR to a folder holding conpty.dll + OpenConsole.exe.
    /// </summary>
    private static class OpenConsolePty
    {
        private static readonly string? Dir = Environment.GetEnvironmentVariable("STERM_PERF_CONPTY_DIR");
        public static bool Available => Dir != null && File.Exists(Path.Combine(Dir, "conpty.dll")) && File.Exists(Path.Combine(Dir, "OpenConsole.exe"));

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Winapi)]
        private delegate int CreateFn(int size, IntPtr input, IntPtr output, uint flags, out IntPtr hpc);

        public static PseudoConsole Create(short cols, short rows)
        {
            var lib = System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(Dir!, "conpty.dll"));
            var create = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<CreateFn>(
                System.Runtime.InteropServices.NativeLibrary.GetExport(lib, "ConptyCreatePseudoConsole"));
            if (!CreatePipe(out var inRead, out var inWrite, IntPtr.Zero, 0) || !CreatePipe(out var outRead, out var outWrite, IntPtr.Zero, 0))
                throw new InvalidOperationException("CreatePipe failed");
            int hr = create((rows << 16) | (ushort)cols, inRead.DangerousGetHandle(), outWrite.DangerousGetHandle(), 0, out var hpc);
            if (hr != 0) throw new InvalidOperationException($"ConptyCreatePseudoConsole 0x{hr:X8}");
            inRead.Dispose();
            outWrite.Dispose();
            // PseudoConsole's constructor is private; an HPCON from conpty.dll has the layout kernel32's CreateProcess expects (Windows Terminal does the same).
            var ctor = typeof(PseudoConsole).GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)[0];
            return (PseudoConsole)ctor.Invoke([hpc, outRead, inWrite]);
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out Microsoft.Win32.SafeHandles.SafeFileHandle read, out Microsoft.Win32.SafeHandles.SafeFileHandle write, IntPtr sa, int size);
    }
}
