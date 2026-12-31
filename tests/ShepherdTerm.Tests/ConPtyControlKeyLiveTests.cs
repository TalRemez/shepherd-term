using System.Text;
using FluentAssertions;
using ShepherdTerm.Core.Terminal;
using Xunit;
using Xunit.Abstractions;

namespace ShepherdTerm.Tests;

/// <summary>
/// Do the quick keys' control bytes reach a console app through ConPTY? In particular Ctrl+S
/// (0x13), which could be eaten as XOFF / the console's "pause" key. A small PowerShell probe sets
/// the console input mode the way a TUI does, reads key events with ReadConsoleInputW and prints
/// each character code. Opt in with STERM_LIVE_TESTS=1.
/// <para>
/// Finding (Windows 11, ConPTY in-box): ConPTY has no XOFF flow control on its input pipe; it turns
/// 0x13 into a Ctrl+S key event. conhost treats Ctrl+S as "pause output" only while the app's input
/// mode has ENABLE_LINE_INPUT (cooked mode). TUIs such as Claude Code (raw mode: line input,
/// echo and processed input off) get the key, so plain 0x13 is the right encoding.
/// </para>
/// </summary>
public class ConPtyControlKeyLiveTests(ITestOutputHelper output)
{
    private const string ProbeScript = """
        param([string]$mode)
        Add-Type -TypeDefinition @'
        using System; using System.Runtime.InteropServices;
        public static class StermKeyProbe {
          [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
          public struct KEY_EVENT_RECORD { public int bKeyDown; public ushort wRepeatCount; public ushort wVirtualKeyCode; public ushort wVirtualScanCode; public char UnicodeChar; public uint dwControlKeyState; }
          [StructLayout(LayoutKind.Explicit, CharSet=CharSet.Unicode)]
          public struct INPUT_RECORD { [FieldOffset(0)] public ushort EventType; [FieldOffset(4)] public KEY_EVENT_RECORD KeyEvent; }
          [DllImport("kernel32.dll")] public static extern IntPtr GetStdHandle(int n);
          [DllImport("kernel32.dll")] public static extern bool GetConsoleMode(IntPtr h, out uint m);
          [DllImport("kernel32.dll")] public static extern bool SetConsoleMode(IntPtr h, uint m);
          [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] public static extern bool ReadConsoleInputW(IntPtr h, [Out] INPUT_RECORD[] b, int n, out int r);
        }
        '@
        $h = [StermKeyProbe]::GetStdHandle(-10)
        $m = 0
        [void][StermKeyProbe]::GetConsoleMode($h, [ref]$m)
        # 1 processed, 2 line, 4 echo, 0x200 virtual terminal input
        if ($mode -eq 'raw') { $m = $m -band (-bnot 7) }
        if ($mode -eq 'rawvt') { $m = ($m -band (-bnot 7)) -bor 0x200 }
        if ($mode -eq 'line') { $m = $m -bor 7 }
        [void][StermKeyProbe]::SetConsoleMode($h, $m)
        [Console]::Out.WriteLine("READY")
        $buf = New-Object StermKeyProbe+INPUT_RECORD[] 16
        $n = 0
        while ($true) {
          [void][StermKeyProbe]::ReadConsoleInputW($h, $buf, 16, [ref]$n)
          for ($i = 0; $i -lt $n; $i++) {
            $r = $buf[$i]
            if ($r.EventType -eq 1 -and $r.KeyEvent.bKeyDown -ne 0) {
              $c = [int]$r.KeyEvent.UnicodeChar
              [Console]::Out.WriteLine(('K{0:X2}' -f $c))
              if ($c -eq 0x71) { exit 0 }
            }
          }
        }
        """;

    [Trait("Category", "Live")]
    [Theory]
    [InlineData("raw", true)]
    [InlineData("rawvt", true)]
    [InlineData("line", false)]
    public void CtrlS_ReachesRawModeApps_ThroughConPty(string mode, bool expectCtrlS)
    {
        if (Environment.GetEnvironmentVariable("STERM_LIVE_TESTS") != "1")
            return;

        var dir = Path.Combine(Path.GetTempPath(), "sterm-keyprobe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, "probe.ps1");
        File.WriteAllText(script, ProbeScript, new UTF8Encoding(true));
        var text = new StringBuilder();
        try
        {
            using var session = new TerminalSession("keyprobe", 100, 30);
            session.RawOutputReceived += chunk => { lock (text) text.Append(Encoding.UTF8.GetString(chunk)); };
            session.Start($"powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File \"{script}\" {mode}");
            WaitFor(() => Text().Contains("READY"), TimeSpan.FromSeconds(30)).Should().BeTrue("the probe should start: " + Text());

            // Same as the quick-key bar: one write per key press, a short gap between them.
            foreach (var key in new[] { "\u0002", "\u0018", "\u0013", "\u001b[Z", "q" })
            {
                session.Write(key);
                Thread.Sleep(50);
            }
            if (!expectCtrlS)
                session.Write("q"); // a paused console needs another key to resume
            WaitFor(() => Text().Contains("K71"), TimeSpan.FromSeconds(10));
            var seen = Text();
            output.WriteLine($"mode={mode}: " + string.Join(' ', seen.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('K'))));

            seen.Should().Contain("K02", "Ctrl+B");
            seen.Should().Contain("K18", "Ctrl+X");
            if (expectCtrlS)
                seen.Should().Contain("K13", "Ctrl+S must reach a raw-mode app");
            else
                seen.Should().NotContain("K13", "cooked (line input) mode uses Ctrl+S as pause");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }

        string Text()
        {
            lock (text) return text.ToString();
        }
    }

    private static bool WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (condition())
                return true;
            Thread.Sleep(100);
        }
        return condition();
    }
}
