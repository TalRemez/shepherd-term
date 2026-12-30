using System.Text;
using ShepherdTerm.Core.Terminal;
using Xunit;
using Xunit.Abstractions;

namespace ShepherdTerm.Tests;

public class OscLiveProbe(ITestOutputHelper output)
{
    // Opt-in (STERM_LIVE_TESTS=1). Set STERM_REPRO_CMD to a shell command that prints
    // ESC]777;notify;T777;B777 BEL (and optionally OSC 9), e.g. a small PowerShell script.
    [Trait("Category", "Live")]
    [Fact]
    public void ConPtyOsc_RaisesNotification()
    {
        if (Environment.GetEnvironmentVariable("STERM_LIVE_TESTS") != "1") return;
        var got = new List<string>();
        using var local = new TerminalSession("probe-local", 100, 20);
        local.NotificationReceived += (t, s, b) => { lock (got) got.Add($"local: {t} | {b}"); };
        var raw = new List<byte>();
        local.RawOutputReceived += c => { lock (raw) raw.AddRange(c); };
        var cmd = Environment.GetEnvironmentVariable("STERM_REPRO_CMD");
        if (string.IsNullOrEmpty(cmd)) return;
        local.Start(cmd);
        // PowerShell start-up time varies a lot; wait for the notifications instead of a fixed sleep.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            lock (got) if (got.Count(g => g.StartsWith("local: ")) >= 2) break;
            Thread.Sleep(200);
        }
        Thread.Sleep(500);

        // Same bytes fed into a daemon-style mirror session (FeedOutput path).
        using var mirror = new TerminalSession("probe-mirror", 100, 20);
        mirror.DaemonWrite = _ => Task.CompletedTask;
        mirror.NotificationReceived += (t, s, b) => { lock (got) got.Add($"mirror: {t} | {b}"); };
        byte[] bytes; lock (raw) bytes = raw.ToArray();
        mirror.FeedOutput(bytes);

        output.WriteLine($"raw bytes {bytes.Length}");
        lock (got) foreach (var g in got) output.WriteLine(g);
        output.WriteLine(got.Count == 0 ? "NO NOTIFICATIONS" : $"{got.Count} notifications");

        // ConPTY passes OSC 777/9 through, and both the local and the daemon-mirror path raise them.
        lock (got)
        {
            Assert.Contains(got, g => g.StartsWith("local: ") && g.Contains("B777"));
            Assert.Contains(got, g => g.StartsWith("mirror: ") && g.Contains("B777"));
        }
    }
}
