using System.Diagnostics;
using System.Text;
using ShepherdTerm.Core.Terminal;
using Xunit;
using Xunit.Abstractions;

namespace ShepherdTerm.Tests;

public class LiveShellRepro(ITestOutputHelper output)
{
    private sealed class Listener(StringBuilder sb) : TraceListener
    {
        public override void Write(string? message) => sb.Append(message);
        public override void WriteLine(string? message) => sb.AppendLine(message);
    }

    [Trait("Category", "Live")]
    [Fact]
    public void PowerShell_PromptAndTyping()
    {
        // Spawns a real shell under ConPTY; opt in with STERM_LIVE_TESTS=1.
        if (Environment.GetEnvironmentVariable("STERM_LIVE_TESTS") != "1")
            return;

        var log = new StringBuilder();
        var listener = new Listener(log);
        Trace.Listeners.Add(listener);
        var raw = new List<byte>();
        using var session = new TerminalSession("live", 100, 20);
        session.RawOutputReceived += chunk => { lock (raw) raw.AddRange(chunk); };
        session.Start(Environment.GetEnvironmentVariable("STERM_REPRO_CMD") ?? "powershell.exe");
        Thread.Sleep(int.Parse(Environment.GetEnvironmentVariable("STERM_REPRO_WAIT") ?? "9000"));
        // Two commands first, so the capture shows what the shell emits on every prompt (OSC 133;A, 9;9…).
        session.Write("cd\r");
        Thread.Sleep(3000);
        session.Write("echo hi\r");
        Thread.Sleep(3000);
        session.Write("cd");
        Thread.Sleep(1500);
        Trace.Listeners.Remove(listener);

        File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "sterm-raw.bin"), raw.ToArray());
        output.WriteLine($"raw bytes: {raw.Count}");
        output.WriteLine("swallowed: " + (log.Length == 0 ? "(none)" : log.ToString()[..Math.Min(3000, log.Length)]));
        for (int r = 0; r < session.Buffer.Rows; r++)
            output.WriteLine($"{r,2} {session.Buffer.GetLineText(r).TrimEnd()}");
        output.WriteLine($"cursor {session.Buffer.CursorRow},{session.Buffer.CursorCol}");
        static string C(TerminalColor c) => c.IsDefault ? "def" : $"{c.R:X2}{c.G:X2}{c.B:X2}";
        for (int r = 0; r < session.Buffer.Rows; r++)
        {
            var runs = new List<string>();
            string? last = null; int start = 0;
            for (int c = 0; c <= session.Buffer.Cols; c++)
            {
                string? key = null;
                if (c < session.Buffer.Cols)
                {
                    var a = session.Buffer.CellAt(r, c).Attribute;
                    key = $"fg={C(a.Foreground)} bg={C(a.Background)} fl={a.Flags}";
                }
                if (key != last)
                {
                    if (last != null) runs.Add($"[{start}-{c - 1}] {last}");
                    last = key; start = c;
                }
            }
            if (runs.Count > 1 || !runs[0].Contains("fg=def bg=def fl=None"))
                output.WriteLine($"row {r}: " + string.Join(" | ", runs));
        }
    }
}
