using System.Text;
using ShepherdTerm.Core.Terminal;
using Xunit;
using Xunit.Abstractions;

namespace ShepherdTerm.UiTests;

/// <summary>
/// Opt-in (STERM_LIVE_TESTS=1) repro for the "first typed character appears twice" report:
/// spawns the real user shell under ConPTY and types one key at a time, like the UI does.
/// </summary>
public class LiveTypingRepro(ITestOutputHelper output)
{
    [Trait("Category", "Live")]
    [Fact]
    public void PowerShell_TypingOneKeyAtATime_DoesNotDoubleFirstChar()
    {
        if (Environment.GetEnvironmentVariable("STERM_LIVE_TESTS") != "1")
            return;

        var raw = new List<byte>();
        using var session = new TerminalSession("live-typing", 100, 20);
        session.RawOutputReceived += chunk => { lock (raw) raw.AddRange(chunk); };
        session.Start(Environment.GetEnvironmentVariable("STERM_REPRO_CMD") ?? "powershell.exe");
        if (Environment.GetEnvironmentVariable("STERM_REPRO_RESIZE") is { } rs)
        {
            foreach (var step in rs.Split(','))
            {
                Thread.Sleep(150);
                var parts = step.Split('x');
                session.Resize(int.Parse(parts[0]), int.Parse(parts[1]));
            }
        }
        Thread.Sleep(int.Parse(Environment.GetEnvironmentVariable("STERM_REPRO_WAIT") ?? "20000"));

        int before;
        lock (raw) before = raw.Count;
        foreach (var ch in "cd")
        {
            session.Write(ch.ToString());
            Thread.Sleep(int.Parse(Environment.GetEnvironmentVariable("STERM_REPRO_KEYDELAY") ?? "400"));
        }
        Thread.Sleep(1000);

        byte[] typed;
        lock (raw) typed = raw.Skip(before).ToArray();
        var esc = Encoding.UTF8.GetString(typed).Replace("\x1b", "\e").Replace("\b", "\b").Replace("\r", "\r").Replace("\n", "\n");
        output.WriteLine("output after typing: " + esc);

        int cursorRow = session.Buffer.CursorRow;
        for (int r = 0; r < session.Buffer.Rows; r++)
            output.WriteLine($"{r,2} {session.Buffer.GetLineText(r).TrimEnd()}");
        output.WriteLine($"cursor {session.Buffer.CursorRow},{session.Buffer.CursorCol}");

        var line = session.Buffer.GetLineText(cursorRow).TrimEnd();
        Assert.EndsWith("cd", line);
        Assert.DoesNotContain("ccd", line);
    }
}
