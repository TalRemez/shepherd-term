#pragma warning disable xUnit1031 // tasks are already completed synchronously by the listen loop
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Daemon;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Daemon protocol tests that never open the fixed "sterm-daemon" pipe. DaemonClient.LogDaemon is redirected
/// (DaemonClient.LogOverride) so nothing is appended to the real %LOCALAPPDATA%\ShepherdTerm\daemon-debug.log.
/// DaemonClient's listen loop is driven directly with an in-memory stream.
/// </summary>
public class DaemonMessagesIpcTests
{
    [Fact]
    public void MessageTypeConstants_AreUniqueAndUppercase()
    {
        var values = typeof(DaemonMessageTypes).GetFields()
            .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();
        values.Should().HaveCount(16).And.OnlyHaveUniqueItems();
        values.Should().AllSatisfy(v => v.Should().Be(v.ToUpperInvariant()));
    }

    [Fact]
    public void Request_SerializesPascalCase_AndRoundTrips()
    {
        var req = new DaemonRequest { Type = DaemonMessageTypes.SessionCreate, PaneId = "p", Cols = 80, Rows = 24, WorkingDirectory = @"C:\a b", Command = "pwsh -NoLogo" };
        var json = JsonSerializer.Serialize(req);
        json.Should().Contain("\"Type\":\"SESSION_CREATE\"").And.Contain("\"Cols\":80");
        json.Should().NotContain("\n");
        JsonSerializer.Deserialize<DaemonRequest>(json).Should().BeEquivalentTo(req);
    }

    [Fact]
    public void Request_OptionalFieldsDefaultToNull()
    {
        var req = JsonSerializer.Deserialize<DaemonRequest>("{\"Type\":\"PING\"}")!;
        req.PaneId.Should().BeNull();
        req.Cols.Should().BeNull();
        req.Data.Should().BeNull();
    }

    [Fact]
    public void Base64Payload_RoundTripsArbitraryBytes()
    {
        var bytes = Enumerable.Range(0, 256).Select(i => (byte)i).Concat(new byte[] { 0x1b, (byte)'[', (byte)'H', 0xC3 }).ToArray();
        var json = JsonSerializer.Serialize(new DaemonRequest { Type = DaemonMessageTypes.SessionWrite, PaneId = "p", Data = Convert.ToBase64String(bytes) });
        var back = JsonSerializer.Deserialize<DaemonRequest>(json)!;
        Convert.FromBase64String(back.Data!).Should().Equal(bytes);
    }

    [Fact]
    public void Base64Payload_LargeOutputStaysOnOneLine()
    {
        var bytes = new byte[1 << 20];
        new Random(42).NextBytes(bytes);
        var json = JsonSerializer.Serialize(new DaemonEvent { Type = DaemonMessageTypes.EventOutput, PaneId = "p", Data = Convert.ToBase64String(bytes) });
        json.Should().NotContain("\n");
        Convert.FromBase64String(JsonSerializer.Deserialize<DaemonEvent>(json)!.Data!).Should().Equal(bytes);
    }

    [Fact]
    public void Event_TitleWithQuotesAndNewlines_StaysOnOneLine()
    {
        var json = JsonSerializer.Serialize(new DaemonEvent { Type = DaemonMessageTypes.EventTitleChanged, PaneId = "p", Data = "a \"Success\"\nb" });
        json.Should().NotContain("\n");
        json.Should().NotContain("\"Success\"");
        JsonSerializer.Deserialize<DaemonEvent>(json)!.Data.Should().Be("a \"Success\"\nb");
    }

    [Fact]
    public void SessionInfo_RoundTrip()
    {
        var info = new DaemonSessionInfo { PaneId = "p", Cols = 100, Rows = 40, WorkingDirectory = "C:\\", Title = "pwsh", IsRunning = true, IsExisting = true };
        JsonSerializer.Deserialize<DaemonSessionInfo>(JsonSerializer.Serialize(info)).Should().BeEquivalentTo(info);
    }

    [Fact]
    public void Response_MalformedJson_Throws()
    {
        var act = () => JsonSerializer.Deserialize<DaemonResponse>("{\"Success\":tru");
        act.Should().Throw<JsonException>();
    }
}

public class DaemonClientListenLoopIpcTests
{
    static DaemonClientListenLoopIpcTests() => DaemonClient.LogOverride ??= _ => { };

    private sealed class Harness : IDisposable
    {
        public DaemonClient Client { get; } = new();
        public List<(string Pane, byte[] Data)> Output { get; } = [];
        public List<(string Pane, int Code)> Exited { get; } = [];
        public List<(string Pane, string Title)> Titles { get; } = [];
        public List<(string Pane, string Dir)> Cwds { get; } = [];
        public List<string> Bells { get; } = [];
        public int Disconnects;

        public Harness()
        {
            Client.RawOutputReceived += (p, d) => Output.Add((p, d));
            Client.SessionExited += (p, c) => Exited.Add((p, c));
            Client.TitleChanged += (p, t) => Titles.Add((p, t));
            Client.CwdChanged += (p, d) => Cwds.Add((p, d));
            Client.BellReceived += p => Bells.Add(p);
            Client.Disconnected += () => Disconnects++;
            Client.TestAttach(Stream.Null);
        }

        /// <summary>Registers a waiting request (as if sent); returns its id and response task.</summary>
        public (long Id, Task<DaemonResponse?> Task) Pending() => Client.TestRegisterPending();

        /// <summary>Runs the client's listen loop over the given lines until EOF.</summary>
        public void Feed(params string[] lines)
        {
            var bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");
            Client.TestRunListenLoop(new MemoryStream(bytes));
        }

        public void Dispose() => Client.Dispose();
    }

    private static string Evt(string type, string? pane, string? data) =>
        JsonSerializer.Serialize(new DaemonEvent { Type = type, PaneId = pane, Data = data });

    private static string Resp(bool ok, string? data = null, string? error = null, long? id = null) =>
        JsonSerializer.Serialize(new DaemonResponse { Id = id, Success = ok, Data = data, Error = error });

    [Fact]
    public void OutputEvent_DecodesBase64()
    {
        using var h = new Harness();
        h.Feed(Evt(DaemonMessageTypes.EventOutput, "p1", Convert.ToBase64String("\x1b[31mhi"u8.ToArray())));
        h.Output.Should().ContainSingle();
        h.Output[0].Pane.Should().Be("p1");
        Encoding.UTF8.GetString(h.Output[0].Data).Should().Be("\x1b[31mhi");
    }

    [Fact]
    public void OutputEvent_InvalidBase64_IsSkipped_AndLoopContinues()
    {
        using var h = new Harness();
        h.Feed(Evt(DaemonMessageTypes.EventOutput, "p1", "!!!notbase64"), Evt(DaemonMessageTypes.EventBell, "p1", null));
        h.Output.Should().BeEmpty();
        h.Bells.Should().Equal("p1");
    }

    [Fact]
    public void ExitedEvent_ParsesCode_OrMinusOne()
    {
        using var h = new Harness();
        h.Feed(Evt(DaemonMessageTypes.EventExited, "a", "3"), Evt(DaemonMessageTypes.EventExited, "b", "x"), Evt(DaemonMessageTypes.EventExited, "c", null));
        h.Exited.Should().Equal(("a", 3), ("b", -1), ("c", -1));
    }

    [Fact]
    public void TitleCwdBellEvents_Dispatch()
    {
        using var h = new Harness();
        h.Feed(
            Evt(DaemonMessageTypes.EventTitleChanged, "p", "vim"),
            Evt(DaemonMessageTypes.EventCwdChanged, "p", @"C:\src"),
            Evt(DaemonMessageTypes.EventBell, "p", null));
        h.Titles.Should().Equal(("p", "vim"));
        h.Cwds.Should().Equal(("p", @"C:\src"));
        h.Bells.Should().Equal("p");
    }

    [Fact]
    public void EventsMissingPaneOrData_AreIgnored()
    {
        using var h = new Harness();
        h.Feed(
            Evt(DaemonMessageTypes.EventOutput, null, "aGk="),
            Evt(DaemonMessageTypes.EventOutput, "p", null),
            Evt(DaemonMessageTypes.EventTitleChanged, "p", null),
            Evt(DaemonMessageTypes.EventBell, null, null));
        h.Output.Should().BeEmpty();
        h.Titles.Should().BeEmpty();
        h.Bells.Should().BeEmpty();
    }

    [Fact]
    public void MalformedAndUnknownLines_AreIgnored()
    {
        using var h = new Harness();
        h.Feed("{garbage", "", "[]", "null", Evt("SOMETHING_NEW", "p", "x"), "{\"Type\":\"\"}", Evt(DaemonMessageTypes.EventBell, "p", null));
        h.Bells.Should().Equal("p");
        h.Disconnects.Should().Be(1);
    }

    [Fact]
    public void PendingRequest_ReceivesResponse()
    {
        using var h = new Harness();
        var tcs = h.Pending();
        h.Feed(Resp(true, "pong")); // untagged = legacy daemon, matched in send order
        tcs.Task.IsCompleted.Should().BeTrue();
        tcs.Task.Result!.Success.Should().BeTrue();
        tcs.Task.Result.Data.Should().Be("pong");
        h.Client.TestPendingCount.Should().Be(0);
    }

    [Fact]
    public void PendingRequest_ReceivesTaggedResponse()
    {
        using var h = new Harness();
        var tcs = h.Pending();
        h.Feed(Resp(true, "pong", id: tcs.Id));
        tcs.Task.Result!.Data.Should().Be("pong");
        h.Client.TestPendingCount.Should().Be(0);
    }

    [Fact]
    public void PendingRequest_EventsBeforeResponse_AreDispatched_NotTreatedAsResponse()
    {
        using var h = new Harness();
        var tcs = h.Pending();
        h.Feed(Evt(DaemonMessageTypes.EventOutput, "p", "aGk="), Evt(DaemonMessageTypes.EventBell, "p", null), Resp(false, error: "nope"));
        h.Output.Should().ContainSingle();
        h.Bells.Should().ContainSingle();
        tcs.Task.Result!.Success.Should().BeFalse();
        tcs.Task.Result.Error.Should().Be("nope");
    }

    [Fact]
    public void EventWithSuccessLikeTitle_IsNotMistakenForResponse()
    {
        using var h = new Harness();
        var tcs = h.Pending();
        h.Feed(Evt(DaemonMessageTypes.EventTitleChanged, "p", "\"Success\":true"), Resp(true, "real"));
        h.Titles.Should().ContainSingle();
        tcs.Task.Result!.Data.Should().Be("real");
    }

    [Fact]
    public void ResponseWithNoPendingRequest_IsDropped()
    {
        using var h = new Harness();
        h.Feed(Resp(true, "orphan"), Evt(DaemonMessageTypes.EventBell, "p", null));
        h.Bells.Should().Equal("p");
    }

    [Fact]
    public void Eof_CompletesPendingWithNull_AndRaisesDisconnected()
    {
        using var h = new Harness();
        var tcs = h.Pending();
        h.Feed();
        tcs.Task.IsCompleted.Should().BeTrue();
        tcs.Task.Result.Should().BeNull();
        h.Disconnects.Should().Be(1);
        Priv.GetField<bool>(h.Client, "_connected").Should().BeFalse();
        h.Client.IsConnected.Should().BeFalse();
    }

    [Fact]
    public void StaleResponseAfterTimeout_IsNotDeliveredToNextRequest()
    {
        // Regression: without request ids a late response (after the 3 s timeout) was handed to whatever
        // request was pending next. Responses are now matched by id.
        using var h = new Harness();
        var a = h.Pending();
        h.Client.TestTimeout(a.Id).Should().BeTrue(); // A timed out
        var next = h.Pending(); // request B is pending; response A (stale) arrives first
        h.Feed(Resp(true, "response-for-A", id: a.Id), Resp(true, "response-for-B", id: next.Id));
        a.Task.Result.Should().BeNull();
        next.Task.Result!.Data.Should().Be("response-for-B");
        h.Client.DroppedResponseCount.Should().Be(1);
    }

    [Fact]
    public void StaleUntaggedResponseAfterTimeout_LegacyDaemon_IsNotDeliveredToNextRequest()
    {
        // Legacy daemons do not echo ids but answer every line in order: FIFO matching stays exact.
        using var h = new Harness();
        var a = h.Pending();
        h.Client.TestTimeout(a.Id);
        var next = h.Pending();
        h.Feed(Resp(true, "response-for-A"), Resp(true, "response-for-B"));
        next.Task.Result!.Data.Should().Be("response-for-B");
    }

    [Fact]
    public void Client_NotConnected_ByDefault_AndDisposeIsIdempotent()
    {
        var c = new DaemonClient();
        c.IsConnected.Should().BeFalse();
        c.Dispose();
        c.Dispose();
    }
}

/// <summary>DaemonPipeServer request handling and event broadcast, without opening the daemon pipe.</summary>
public class DaemonPipeServerIpcTests
{
    private static (DaemonPipeServer Server, DaemonSessionManager Mgr) NewServer()
    {
        var mgr = new DaemonSessionManager();
        return (new DaemonPipeServer(mgr), mgr);
    }

    private static DaemonResponse Process(DaemonPipeServer s, string json) =>
        JsonSerializer.Deserialize<DaemonResponse>((string)Priv.Invoke(s, "ProcessRequest", json)!)!;

    static DaemonPipeServerIpcTests() => DaemonClient.LogOverride ??= _ => { };

    [Fact]
    public void ProcessRequest_JsonNull_InvalidRequest()
    {
        var (s, _) = NewServer();
        var r = Process(s, "null");
        r.Success.Should().BeFalse();
        r.Error.Should().Be("Invalid request");
    }

    [Theory]
    [InlineData("{bad json")]
    [InlineData("[1,2]")]
    [InlineData("{\"Type\":5}")]
    public void ProcessRequest_Malformed_ReturnsErrorNotThrow(string json)
    {
        var (s, _) = NewServer();
        var r = Process(s, json);
        r.Success.Should().BeFalse();
        r.Error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void ProcessRequest_WriteWithoutPaneId_Fails()
    {
        var (s, _) = NewServer();
        var r = Process(s, JsonSerializer.Serialize(new DaemonRequest { Type = DaemonMessageTypes.SessionWrite, Data = "aGk=" }));
        r.Success.Should().BeFalse();
        r.Error.Should().Contain("PaneId");
    }

    [Fact]
    public void ProcessRequest_WriteInvalidBase64_Fails()
    {
        var (s, _) = NewServer();
        var r = Process(s, JsonSerializer.Serialize(new DaemonRequest { Type = DaemonMessageTypes.SessionWrite, PaneId = "p", Data = "%%%" }));
        r.Success.Should().BeFalse();
    }

    [Fact]
    public void ProcessRequest_WriteToUnknownPane_ReportsSuccess()
    {
        // Characterization: writes to a non-existent session are silently dropped and still report success.
        var (s, _) = NewServer();
        var r = Process(s, JsonSerializer.Serialize(new DaemonRequest { Type = DaemonMessageTypes.SessionWrite, PaneId = "ghost", Data = "aGk=" }));
        r.Success.Should().BeTrue();
    }

    [Fact]
    public void ProcessRequest_WriteNullData_IsAccepted()
    {
        var (s, _) = NewServer();
        Process(s, JsonSerializer.Serialize(new DaemonRequest { Type = DaemonMessageTypes.SessionWrite, PaneId = "p" })).Success.Should().BeTrue();
    }

    [Fact]
    public void Broadcast_SessionEvents_AreReadableByDaemonClient()
    {
        var (server, mgr) = NewServer();
        var (clientId, channel) = server.TestAddClient("c1");
        server.TestSetOwner("p1", clientId); // events are routed to the pane's owner only

        void Raise(string evt, params object[] args) =>
            ((Delegate)typeof(DaemonSessionManager).GetField(evt, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(mgr)!)
                .DynamicInvoke(args);

        var payload = new byte[] { 0x00, 0x1b, 0xff, (byte)'A' };
        Raise("RawOutput", "p1", payload);
        Raise("SessionExited", "p1", 7);
        Raise("TitleChanged", "p1", "my \"title\"");
        Raise("CwdChanged", "p1", @"C:\x");
        Raise("BellReceived", "p1");

        var lines = new List<string>();
        while (channel.TryRead(out var l)) lines.Add(l);
        lines.Should().HaveCount(5).And.AllSatisfy(l => l.Should().NotContain("\n"));

        var client = new DaemonClient();
        byte[]? got = null; int? code = null; string? title = null, cwd = null, bell = null;
        client.RawOutputReceived += (_, d) => got = d;
        client.SessionExited += (_, c) => code = c;
        client.TitleChanged += (_, t) => title = t;
        client.CwdChanged += (_, d) => cwd = d;
        client.BellReceived += p => bell = p;
        client.TestRunListenLoop(new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n")));

        got.Should().Equal(payload);
        code.Should().Be(7);
        title.Should().Be("my \"title\"");
        cwd.Should().Be(@"C:\x");
        bell.Should().Be("p1");
    }

    [Fact]
    public void SessionManager_Empty_State()
    {
        using var mgr = new DaemonSessionManager();
        mgr.ActiveSessionCount.Should().Be(0);
        mgr.ListSessions().Should().BeEmpty();
        mgr.GetSnapshot("x").Should().BeNull();
        mgr.GetSession("x").Should().BeNull();
        mgr.Invoking(m => m.WriteToSession("x", [1])).Should().NotThrow();
        mgr.Invoking(m => m.ResizeSession("x", 10, 10)).Should().NotThrow();
        mgr.Invoking(m => m.CloseSession("x")).Should().NotThrow();
    }
}
