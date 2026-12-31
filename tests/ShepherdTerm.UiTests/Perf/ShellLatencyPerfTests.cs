using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using ShepherdTerm.Core.Terminal;
using Xunit;
using Xunit.Abstractions;

namespace ShepherdTerm.UiTests.Perf;

/// <summary>
/// Opt-in: keystroke → real shell echo → frame rendered, through a local ConPTY <c>cmd.exe</c>
/// (no profile, no daemon). The WPF counterpart of the Avalonia app's <c>--perf shell-local</c>
/// scenario (Avalonia port decision gate). Runs only with <c>STERM_PERF=1</c>.
/// </summary>
[Trait("Category", "Perf")]
public class ShellLatencyPerfTests(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("STERM_PERF") == "1";

    private static string Fmt(List<double> xs)
    {
        xs = xs.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList();
        return xs.Count == 0 ? "n/a" : $"median {xs[xs.Count / 2]:F2} ms  p90 {xs[(int)(xs.Count * 0.9)]:F2} ms  max {xs[^1]:F2} ms";
    }

    [Fact]
    public void Typing_RealShell_KeyToEchoFrame()
    {
        if (!Enabled) return;
        string line = Sta.Run(() =>
        {
            using var h = new TerminalHarness(1600, 960, fontSize: 14);
            using var session = new TerminalSession("perf-shell", 120, 30);
            long outputTs = 0;
            session.RawOutputReceived += _ => Interlocked.CompareExchange(ref outputTs, Stopwatch.GetTimestamp(), 0);
            h.Control.AttachSession(session);
            session.Start(command: "cmd.exe /Q /K prompt $G");

            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 3000)
                Sta.DoEvents(DispatcherPriority.ApplicationIdle);

            var keyToOutput = new List<double>();
            var keyToFrame = new List<double>();
            for (int i = 0; i < 40; i++)
            {
                var pause = Stopwatch.StartNew();
                while (pause.ElapsedMilliseconds < 60)
                    Sta.DoEvents(DispatcherPriority.ApplicationIdle);
                Interlocked.Exchange(ref outputTs, 0);
                long t0 = Stopwatch.GetTimestamp();
                h.Control.HandleTextInput("x");
                int framesAtOutput = -1;
                double frameMs = double.NaN;
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 1000)
                {
                    Sta.DoEvents(DispatcherPriority.ApplicationIdle);
                    if (framesAtOutput < 0 && Interlocked.Read(ref outputTs) != 0)
                        framesAtOutput = h.Control.FrameCount;
                    else if (framesAtOutput >= 0 && h.Control.FrameCount > framesAtOutput)
                    {
                        frameMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                        break;
                    }
                }
                long ots = Interlocked.Read(ref outputTs);
                keyToOutput.Add(ots != 0 ? Stopwatch.GetElapsedTime(t0, ots).TotalMilliseconds : double.NaN);
                keyToFrame.Add(frameMs);
            }
            session.Write("\u0003");
            return $"[shell input latency, local ConPTY cmd.exe] key → echo output arrives {Fmt(keyToOutput)}; key → echo frame rendered (UI Render) {Fmt(keyToFrame)}";
        });
        output.WriteLine(line);
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "sterm-perf", "results.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] [wpf] {line}{Environment.NewLine}");
        }
        catch { }
    }
}
