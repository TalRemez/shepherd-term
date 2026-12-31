using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Daemon;
using FluentAssertions;
using Xunit;
using static ShepherdTerm.Tests.DaemonTestUtil;

namespace ShepherdTerm.Tests;

/// <summary>
/// The daemon's output path: shell output is queued raw and encoded by the client's writer task
/// (not on the ConPTY read thread), adjacent chunks of one pane are merged per write batch, and a
/// snapshot never misses output that was already forwarded.
/// </summary>
[Collection("DaemonIpc")]
public class DaemonOutputForwardingTests
{
    private static (string? Json, string? PaneId, byte[]? Output) Out(string pane, string text) => (null, pane, Encoding.UTF8.GetBytes(text));
    private static (string? Json, string? PaneId, byte[]? Output) Line(DaemonEvent evt) => (JsonSerializer.Serialize(evt), null, null);

    private static List<(string Kind, string Pane, string Data)> Decode(string wire)
    {
        var events = new List<(string, string, string)>();
        var client = new DaemonClient();
        client.RawOutputReceived += (p, d) => events.Add(("out", p, Encoding.UTF8.GetString(d)));
        client.TitleChanged += (p, t) => events.Add(("title", p, t));
        client.TestRunListenLoop(new MemoryStream(Encoding.UTF8.GetBytes(wire)));
        return events;
    }

    [Fact]
    public async Task WriterBatch_MergesAdjacentOutputOfOnePane_AndKeepsOrderWithOtherEvents()
    {
        var wire = await DaemonPipeServer.TestWriteBatchAsync(
        [
            Out("p1", "ab"), Out("p1", "cd"),
            Line(new DaemonEvent { Type = DaemonMessageTypes.EventTitleChanged, PaneId = "p1", Data = "t" }),
            Out("p1", "ef"), Out("p2", "x"), Out("p1", "g"),
        ]);

        Decode(wire).Should().Equal(
            ("out", "p1", "abcd"),
            ("title", "p1", "t"),
            ("out", "p1", "ef"),
            ("out", "p2", "x"),
            ("out", "p1", "g"));
    }

    [Fact]
    public async Task WriterBatch_CapsAMergedEventAtOneConPtyRead()
    {
        var chunk = new string('a', 20 * 1024);
        var items = Enumerable.Range(0, 8).Select(_ => Out("p", chunk)).ToList();

        var events = Decode(await DaemonPipeServer.TestWriteBatchAsync(items));

        events.Should().HaveCountGreaterThan(1);
        events.Should().AllSatisfy(e => Encoding.UTF8.GetByteCount(e.Data).Should().BeLessThanOrEqualTo(DaemonPipeServer.MaxCoalescedOutputBytes));
        string.Concat(events.Select(e => e.Data)).Should().Be(string.Concat(Enumerable.Repeat(chunk, 8)));
    }

    [Fact]
    public async Task OutputLine_IsAPlainDaemonEvent_ThatOlderAppsCanRead()
    {
        var payload = new byte[] { 0x00, 0x1b, 0xff, (byte)'+', (byte)'/', 0xfb, 0xef };
        var wire = await DaemonPipeServer.TestWriteBatchAsync([(null, "p\"1", payload)]);

        wire.Should().EndWith("\n").And.Subject.TrimEnd('\n').Should().NotContain("\n");
        var evt = JsonSerializer.Deserialize<DaemonEvent>(wire.TrimEnd('\n'))!; // what older apps do
        evt.Type.Should().Be(DaemonMessageTypes.EventOutput);
        evt.PaneId.Should().Be("p\"1");
        Convert.FromBase64String(evt.Data!).Should().Equal(payload);
    }

    [Fact]
    public void RawOutput_ReachesTheOwnerBeforeTheHostReturns()
    {
        // The session host raises RawOutput from its read loop; forwarding must not wait for anything
        // (no encoding, no parse) beyond queueing the chunk for the owner's writer.
        using var d = new InProcDaemon();
        var (clientId, lines) = d.Server.TestAddClient("c1");
        d.Server.TestSetOwner("p1", clientId);

        d.Host.Output("p1", Encoding.UTF8.GetBytes("forwarded"));

        lines.TryRead(out var line).Should().BeTrue("the chunk is queued synchronously by the read thread's event");
        var evt = JsonSerializer.Deserialize<DaemonEvent>(line!)!;
        Encoding.UTF8.GetString(Convert.FromBase64String(evt.Data!)).Should().Be("forwarded");
    }

    [Fact]
    public async Task OutputProgress_SnapshotWaitsUntilForwardedOutputIsParsed()
    {
        var progress = new DaemonSessionManager.OutputProgress();
        progress.OnForwarded(); // forwarded to the app, not parsed yet (forward-before-parse)

        progress.WaitForParsed(TimeSpan.FromMilliseconds(50)).Should().BeFalse();

        var waiter = Task.Run(() => progress.WaitForParsed(TimeSpan.FromSeconds(10)));
        await Task.Delay(20);
        progress.OnParsed();
        (await waiter.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
    }

    [Fact]
    public void ConnectOrStartDaemon_NoPipe_StartsTheDaemonWithoutWaitingForAConnectTimeout()
    {
        var sw = Stopwatch.StartNew();
        long launchedAtMs = -1;
        using var c = new DaemonClient(NewPipeName())
        {
            ExpectedBuildIdProvider = () => null,
            DaemonLauncher = () => { launchedAtMs = sw.ElapsedMilliseconds; return false; },
        };

        c.ConnectOrStartDaemon(quickTimeoutMs: 10_000).Should().BeFalse();

        launchedAtMs.Should().BeGreaterThanOrEqualTo(0);
        launchedAtMs.Should().BeLessThan(5_000, "a missing pipe is detected at once instead of after the 10 s connect timeout");
    }

    [Fact]
    public void ConnectOrStartDaemon_PipeExists_ConnectsWithoutLaunching()
    {
        using var d = new InProcDaemon();
        WaitUntil(() => NamedPipeClient.PipeNameExists(d.PipeName)).Should().BeTrue("the accept loop starts on its own thread");
        bool launched = false;
        using var c = new DaemonClient(d.PipeName)
        {
            ExpectedBuildIdProvider = () => null,
            DaemonLauncher = () => launched = true,
        };

        c.ConnectOrStartDaemon(5000).Should().BeTrue();
        launched.Should().BeFalse();
    }

    // The daemon's read loop is TerminalSession.ProcessReadChunk: RawOutputReceived (forward) before the parse.
    [Trait("Category", "Live")]
    [Trait("OS", "Windows")]
    [Fact]
    public void RealShell_DaemonForwardsOutputBeforeParsingIt()
    {
        if (Environment.GetEnvironmentVariable("STERM_LIVE_TESTS") != "1" || !OperatingSystem.IsWindows())
            return;

        using var mgr = new DaemonSessionManager();
        const string marker = "sterm-forward-first";
        bool? parsedBeforeForward = null;
        mgr.RawOutput += (pane, data) =>
        {
            if (parsedBeforeForward != null || !Encoding.UTF8.GetString(data).Contains(marker)) return;
            var session = mgr.GetSession(pane)!;
            lock (session.SyncRoot)
                parsedBeforeForward = Enumerable.Range(0, session.Buffer.Rows).Any(r => session.Buffer.GetLineText(r).Contains(marker));
        };

        mgr.CreateSession("live-order", 100, 30, null, $"cmd.exe /c echo {marker}& ping -n 2 127.0.0.1 >nul");
        WaitUntil(() => parsedBeforeForward != null, 15_000).Should().BeTrue();
        parsedBeforeForward.Should().BeFalse("the app gets the bytes before the daemon spends time parsing them");
        mgr.CloseSession("live-order");
    }
}
