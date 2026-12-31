#pragma warning disable xUnit1031 // some tests block deliberately (client API is sync on connect)
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Daemon;
using FluentAssertions;
using Xunit;
using static ShepherdTerm.Tests.DaemonTestUtil;

namespace ShepherdTerm.Tests;

/// <summary>
/// Daemon IPC tests: in-process DaemonPipeServer / scriptable raw daemons and DaemonClient on random
/// pipe names. Never touches the real "sterm-daemon" pipe or starts a daemon process.
/// </summary>
[Collection("DaemonIpc")]
public class DaemonIpcCorrelationTests
{
    [Fact]
    public async Task Requests_CarryUniqueIncreasingIds()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        client.TryConnect(5000).Should().BeTrue();

        var t1 = client.PingAsync();
        var r1 = await raw.NextAsync();
        var t2 = client.PingAsync();
        var r2 = await raw.NextAsync();
        r1.Id.Should().NotBeNull();
        r2.Id.Should().BeGreaterThan(r1.Id!.Value);
        await raw.RespondAsync(r1, "pong");
        await raw.RespondAsync(r2, "pong");
        (await t1).Should().BeTrue();
        (await t2).Should().BeTrue();
    }

    [Fact]
    public async Task OutOfOrderResponses_AreMatchedById()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        client.TryConnect(5000).Should().BeTrue();

        var a = client.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.Ping });
        var ra = await raw.NextAsync();
        var b = client.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.SessionList });
        var rb = await raw.NextAsync();

        await raw.RespondAsync(rb, "for-B");
        await raw.RespondAsync(ra, "for-A");

        (await a)!.Data.Should().Be("for-A");
        (await b)!.Data.Should().Be("for-B");
    }

    [Fact]
    public async Task LateResponse_AfterTimeout_IsDropped_NotGivenToNextRequest()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        client.RequestTimeout = TimeSpan.FromMilliseconds(200);
        client.TryConnect(5000).Should().BeTrue();

        var a = await client.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.SessionCreate, PaneId = "p" });
        a.Should().BeNull("A timed out");
        client.TimedOutRequestCount.Should().Be(1);
        var ra = await raw.NextAsync();

        client.RequestTimeout = TimeSpan.FromSeconds(5);
        var b = client.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.SessionList });
        var rb = await raw.NextAsync();
        await raw.RespondAsync(ra, "late-create-payload");
        await raw.RespondAsync(rb, "[]");

        (await b)!.Data.Should().Be("[]");
        WaitUntil(() => client.DroppedResponseCount == 1).Should().BeTrue();
    }

    [Fact]
    public async Task Timeout_ReturnsNull_WithinBudget()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        client.RequestTimeout = TimeSpan.FromMilliseconds(150);
        client.TryConnect(5000).Should().BeTrue();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        (await client.PingAsync()).Should().BeFalse();
        sw.ElapsedMilliseconds.Should().BeLessThan(2000);
    }

    [Fact]
    public async Task ManyConcurrentRequests_AnsweredInRandomOrder_AllCorrelated()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        client.TryConnect(5000).Should().BeTrue();

        const int n = 100;
        var tasks = Enumerable.Range(0, n)
            .Select(i => client.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.SessionSnapshot, PaneId = "p" + i }))
            .ToList();
        var reqs = new List<DaemonRequest>();
        for (int i = 0; i < n; i++) reqs.Add(await raw.NextAsync());

        foreach (var r in reqs.OrderBy(_ => Random.Shared.Next()))
            await raw.RespondAsync(r, "data-" + r.PaneId);

        var results = await Task.WhenAll(tasks);
        for (int i = 0; i < n; i++)
            results[i]!.Data.Should().Be("data-p" + i);
    }

    [Fact]
    public async Task ResponseWithUnknownId_IsDropped()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        client.TryConnect(5000).Should().BeTrue();

        var t = client.PingAsync();
        var r = await raw.NextAsync();
        await raw.RespondAsync(r, "bogus", overrideId: 999_999);
        await raw.RespondAsync(r, "pong");
        (await t).Should().BeTrue();
        WaitUntil(() => client.DroppedResponseCount == 1).Should().BeTrue();
    }

    [Fact]
    public async Task UntaggedResponse_FromModernDaemon_IsDropped()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        client.TryConnect(5000).Should().BeTrue();

        var t = client.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.Ping });
        var r = await raw.NextAsync();
        await raw.SendAsync(JsonSerializer.Serialize(new DaemonResponse { Success = true, Data = "untagged" }));
        await raw.RespondAsync(r, "tagged");
        (await t)!.Data.Should().Be("tagged");
    }

    [Fact]
    public async Task EventsInterleavedWithResponses_AreDispatched_AndDoNotCompleteRequests()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        var bells = new ConcurrentQueue<string>();
        client.BellReceived += p => bells.Enqueue(p);
        client.TryConnect(5000).Should().BeTrue();

        var t = client.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.Ping });
        var r = await raw.NextAsync();
        await raw.SendEventAsync(DaemonMessageTypes.EventBell, "p1", null);
        await raw.SendEventAsync(DaemonMessageTypes.EventTitleChanged, "p1", "\"Success\":true");
        t.IsCompleted.Should().BeFalse();
        await raw.RespondAsync(r, "pong");
        (await t)!.Data.Should().Be("pong");
        WaitUntil(() => bells.Count == 1).Should().BeTrue();
    }

    [Fact]
    public async Task MalformedLinesFromDaemon_AreIgnored_AndConnectionSurvives()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        client.TryConnect(5000).Should().BeTrue();

        var t = client.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.Ping });
        var r = await raw.NextAsync();
        await raw.SendAsync("{not json");
        await raw.SendAsync("[1,2,3]");
        await raw.SendAsync("null");
        await raw.SendEventAsync(DaemonMessageTypes.EventOutput, "p", "%%%not-base64");
        await raw.RespondAsync(r, "pong");
        (await t)!.Data.Should().Be("pong");
        client.IsConnected.Should().BeTrue();
        client.MalformedLineCount.Should().BeGreaterThanOrEqualTo(3);
    }
}

[Collection("DaemonIpc")]
public class DaemonIpcLegacyTests
{
    [Fact]
    public void LegacyDaemon_IsDetected_AndFlaggedOutdated()
    {
        using var raw = new RawDaemon(RawHelloMode.Legacy);
        using var client = NewClient(raw.PipeName);
        client.TryConnect(5000).Should().BeTrue();
        client.IsLegacyDaemon.Should().BeTrue();
        client.DaemonInfo.Should().BeNull();
        client.IsDaemonOutdated.Should().BeTrue();
        client.StatusMessage.Should().Contain("outdated");
    }

    [Fact]
    public async Task LegacyDaemon_UntaggedResponses_MatchedInOrder_WriteAcksDropped()
    {
        using var raw = new RawDaemon(RawHelloMode.Legacy);
        using var client = NewClient(raw.PipeName);
        client.TryConnect(5000).Should().BeTrue();

        await client.WriteAsync("p", "x");
        var w = await raw.NextAsync();
        w.Type.Should().Be(DaemonMessageTypes.SessionWrite);
        var t = client.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.Ping });
        var p = await raw.NextAsync();

        await raw.RespondAsync(w);          // v1 daemons ack every write
        await raw.RespondAsync(p, "pong");  // then answer the ping, untagged
        (await t)!.Data.Should().Be("pong");
        client.DroppedResponseCount.Should().Be(1);
    }

    [Fact]
    public async Task LegacyDaemon_TimedOutRequest_LateAnswerDoesNotShiftLaterResponses()
    {
        using var raw = new RawDaemon(RawHelloMode.Legacy);
        using var client = NewClient(raw.PipeName);
        client.RequestTimeout = TimeSpan.FromMilliseconds(150);
        client.TryConnect(5000).Should().BeTrue();

        (await client.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.SessionList })).Should().BeNull();
        var ra = await raw.NextAsync();
        client.RequestTimeout = TimeSpan.FromSeconds(5);
        var b = client.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.Ping });
        var rb = await raw.NextAsync();
        await raw.RespondAsync(ra, "late-list");
        await raw.RespondAsync(rb, "pong");
        (await b)!.Data.Should().Be("pong");
    }

    [Fact]
    public void SilentPeer_HandshakeTimesOut_ConnectFails()
    {
        using var raw = new RawDaemon(RawHelloMode.Silent);
        using var client = NewClient(raw.PipeName);
        client.HandshakeTimeout = TimeSpan.FromMilliseconds(200);
        client.TryConnect(5000).Should().BeFalse();
        client.IsConnected.Should().BeFalse();
    }
}

[Collection("DaemonIpc")]
public class DaemonIpcFireAndForgetTests
{
    [Fact]
    public async Task Write_IsFireAndForget_NoIdNoReplyFlag()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        client.TryConnect(5000).Should().BeTrue();

        var t = client.WriteAsync("p", "ls\r");
        t.IsCompleted.Should().BeTrue("writes do not wait for the daemon");
        var w = await raw.NextAsync();
        w.Type.Should().Be(DaemonMessageTypes.SessionWrite);
        w.NoReply.Should().BeTrue();
        w.Id.Should().BeNull();
        Encoding.UTF8.GetString(Convert.FromBase64String(w.Data!)).Should().Be("ls\r");
    }

    [Fact]
    public async Task Resize_IsFireAndForget()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        client.TryConnect(5000).Should().BeTrue();

        client.ResizeAsync("p", 100, 40).IsCompleted.Should().BeTrue();
        var r = await raw.NextAsync();
        r.Type.Should().Be(DaemonMessageTypes.SessionResize);
        r.NoReply.Should().BeTrue();
        (r.Cols, r.Rows).Should().Be((100, 40));
    }

    [Fact]
    public async Task TenThousandWrites_ArriveInOrder()
    {
        using var d = new InProcDaemon();
        var client = d.Connect();
        (await client.CreateSessionAsync("p", 80, 24)).Should().NotBeNull();

        var expected = new StringBuilder();
        for (int i = 0; i < 10_000; i++)
        {
            var s = i + ";";
            expected.Append(s);
            _ = client.WriteAsync("p", s);
        }

        WaitUntil(() => d.Host.Written("p").Length >= expected.Length, 20_000).Should().BeTrue();
        d.Host.WrittenText("p").Should().Be(expected.ToString());
        client.DroppedResponseCount.Should().Be(0, "a v2 daemon does not reply to writes");
    }

    [Fact]
    public async Task BurstOfWrites_IsCoalesced()
    {
        using var d = new InProcDaemon();
        var client = d.Connect();
        await client.CreateSessionAsync("p", 80, 24);

        for (int i = 0; i < 5_000; i++)
            _ = client.WriteAsync("p", "x");

        WaitUntil(() => d.Host.Written("p").Length == 5_000, 20_000).Should().BeTrue();
        client.WriteLinesSent.Should().BeLessThan(5_000);
        d.Host.Ops.Count(o => o == "write:p").Should().Be((int)client.WriteLinesSent);
    }

    [Fact]
    public async Task WritesToDifferentPanes_AreNotMerged_AndKeepPerPaneOrder()
    {
        using var d = new InProcDaemon();
        var client = d.Connect();
        await client.CreateSessionAsync("a", 80, 24);
        await client.CreateSessionAsync("b", 80, 24);

        for (int i = 0; i < 500; i++)
        {
            _ = client.WriteAsync("a", "a" + i + ",");
            _ = client.WriteAsync("b", "b" + i + ",");
        }

        var expA = string.Concat(Enumerable.Range(0, 500).Select(i => "a" + i + ","));
        var expB = string.Concat(Enumerable.Range(0, 500).Select(i => "b" + i + ","));
        WaitUntil(() => d.Host.WrittenText("a").Length == expA.Length && d.Host.WrittenText("b").Length == expB.Length).Should().BeTrue();
        d.Host.WrittenText("a").Should().Be(expA);
        d.Host.WrittenText("b").Should().Be(expB);
    }

    [Fact]
    public async Task WriteThenResizeThenClose_PreserveOrdering()
    {
        using var d = new InProcDaemon();
        var client = d.Connect();
        await client.CreateSessionAsync("p", 80, 24);

        _ = client.WriteAsync("p", "exit\r");
        _ = client.ResizeAsync("p", 90, 30);
        await client.CloseSessionAsync("p");

        d.Host.Ops.Where(o => o.EndsWith(":p") || o.StartsWith("resize:p")).Should()
            .Equal("create:p", "write:p", "resize:p:90x30", "close:p");
    }

    [Fact]
    public async Task Write_Utf8Payload_RoundTripsExactly()
    {
        using var d = new InProcDaemon();
        var client = d.Connect();
        await client.CreateSessionAsync("p", 80, 24);
        var bytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        await client.WriteAsync("p", bytes);
        await client.WriteAsync("p", "héllo 世界 😀");
        await client.PingAsync(); // same connection, processed in order
        d.Host.Written("p").Should().Equal(bytes.Concat(Encoding.UTF8.GetBytes("héllo 世界 😀")));
    }

    [Fact]
    public void Write_WhenNotConnected_IsNoOp()
    {
        using var client = NewClient(NewPipeName());
        client.Invoking(c => c.WriteAsync("p", "x").Wait()).Should().NotThrow();
        client.Invoking(c => c.ResizeAsync("p", 1, 1).Wait()).Should().NotThrow();
    }
}

[Collection("DaemonIpc")]
public class DaemonIpcServerTests
{
    private static string Req(DaemonRequest r) => JsonSerializer.Serialize(r);

    [Fact]
    public void Server_EchoesRequestId()
    {
        using var d = new InProcDaemon();
        var (id, lines) = d.Server.TestAddClient("c");
        var resp = d.Server.TestProcess(id, Req(new DaemonRequest { Id = 42, Type = DaemonMessageTypes.Ping }));
        JsonSerializer.Deserialize<DaemonResponse>(resp!)!.Id.Should().Be(42);
    }

    [Fact]
    public void Server_NoReplyRequests_GetNoResponse_EvenOnError()
    {
        using var d = new InProcDaemon();
        var (id, _) = d.Server.TestAddClient("c");
        d.Server.TestProcess(id, Req(new DaemonRequest { Type = DaemonMessageTypes.SessionWrite, PaneId = "p", Data = "aGk=", NoReply = true })).Should().BeNull();
        d.Server.TestProcess(id, Req(new DaemonRequest { Type = DaemonMessageTypes.SessionWrite, Data = "%%", NoReply = true })).Should().BeNull();
    }

    [Fact]
    public void Server_LegacyClientWrite_StillGetsUntaggedReply()
    {
        using var d = new InProcDaemon();
        var (id, _) = d.Server.TestAddClient("c");
        var resp = d.Server.TestProcess(id, "{\"Type\":\"SESSION_WRITE\",\"PaneId\":\"p\",\"Data\":\"aGk=\"}");
        resp.Should().NotBeNull();
        resp.Should().NotContain("\"Id\"");
        JsonSerializer.Deserialize<DaemonResponse>(resp!)!.Success.Should().BeTrue();
    }

    [Fact]
    public void Server_UnknownCommand_ReturnsError_WithId()
    {
        using var d = new InProcDaemon();
        var (id, _) = d.Server.TestAddClient("c");
        var r = JsonSerializer.Deserialize<DaemonResponse>(d.Server.TestProcess(id, Req(new DaemonRequest { Id = 7, Type = "BOGUS" }))!)!;
        r.Success.Should().BeFalse();
        r.Id.Should().Be(7);
        r.Error.Should().Contain("Unknown command");
    }

    [Fact]
    public async Task Server_MalformedLines_DoNotKillConnection()
    {
        using var d = new InProcDaemon();
        using var pipe = new NamedPipeClientStream(".", PipeEndpoint.StreamName(d.PipeName), PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        var reader = new PipeLineReader(pipe);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes("{garbage\n\n[1]\n{\"Id\":5,\"Type\":\"PING\"}\n"));

        var r1 = await reader.ReadLineAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var r2 = await reader.ReadLineAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var r3 = await reader.ReadLineAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        JsonSerializer.Deserialize<DaemonResponse>(r1!)!.Error.Should().Be("Invalid request");
        JsonSerializer.Deserialize<DaemonResponse>(r2!)!.Success.Should().BeFalse();
        var pong = JsonSerializer.Deserialize<DaemonResponse>(r3!)!;
        pong.Id.Should().Be(5);
        pong.Data.Should().Be("pong");
    }

    [Fact]
    public async Task Server_SplitUtf8AcrossReads_IsDecodedCorrectly()
    {
        using var d = new InProcDaemon();
        using var pipe = new NamedPipeClientStream(".", PipeEndpoint.StreamName(d.PipeName), PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);

        const string cwd = "C:\\Ünï\\世界😀";
        var bytes = Encoding.UTF8.GetBytes("{\"Id\":1,\"Type\":\"SESSION_CREATE\",\"PaneId\":\"p\",\"WorkingDirectory\":\"" + cwd.Replace("\\", "\\\\") + "\"}\n");
        int split = Array.IndexOf(bytes, (byte)0xE4) + 1; // inside the 3-byte '世'
        split.Should().BeGreaterThan(1);
        await pipe.WriteAsync(bytes.AsMemory(0, split));
        await pipe.FlushAsync();
        await Task.Delay(100); // force a separate read on the server
        int emoji = Array.IndexOf(bytes, (byte)0xF0) + 2; // inside the 4-byte emoji
        await pipe.WriteAsync(bytes.AsMemory(split, emoji - split));
        await pipe.FlushAsync();
        await Task.Delay(100);
        await pipe.WriteAsync(bytes.AsMemory(emoji));

        var reader = new PipeLineReader(pipe);
        var resp = await reader.ReadLineAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        JsonSerializer.Deserialize<DaemonResponse>(resp!)!.Success.Should().BeTrue();
        d.Host.Creates.Single().Cwd.Should().Be(cwd);
    }

    [Fact]
    public void Server_SurvivesClientsThatConnectAndVanish()
    {
        using var d = new InProcDaemon();
        for (int i = 0; i < 5; i++)
        {
            using var p = new NamedPipeClientStream(".", PipeEndpoint.StreamName(d.PipeName), PipeDirection.InOut, PipeOptions.Asynchronous);
            p.Connect(5000);
        }
        var client = d.Connect();
        client.PingAsync().GetAwaiter().GetResult().Should().BeTrue();
        WaitUntil(() => d.Server.ConnectedClients == 1).Should().BeTrue();
    }

    [Fact]
    public async Task Server_ConcurrentEventsAndResponses_NeverInterleaveBytes()
    {
        using var d = new InProcDaemon();
        var client = d.Connect();
        await client.CreateSessionAsync("p", 80, 24);
        int outputs = 0;
        var bad = 0;
        // The writer merges adjacent chunks of a pane into one event, but always whole chunks.
        client.RawOutputReceived += (_, data) =>
        {
            if (data.Length % 300 != 0 || data.Chunk(300).Any(c => c.Any(b => b != c[0]))) Interlocked.Increment(ref bad);
            Interlocked.Add(ref outputs, data.Length / 300);
        };

        var producers = Enumerable.Range(0, 4).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
                d.Host.Output("p", Enumerable.Repeat((byte)('a' + t), 300).ToArray());
        })).ToList();
        var pings = Enumerable.Range(0, 50).Select(_ => client.PingAsync()).ToList();

        await Task.WhenAll(producers);
        (await Task.WhenAll(pings)).Should().AllSatisfy(ok => ok.Should().BeTrue());
        WaitUntil(() => Volatile.Read(ref outputs) == 2000, 10_000).Should().BeTrue();
        bad.Should().Be(0);
        client.MalformedLineCount.Should().Be(0);
    }

    [Fact]
    [Trait("OS", "Windows")]
    public void CurrentUserSecurity_GrantsOnlyCurrentUser()
    {
        if (!OperatingSystem.IsWindows()) return; // a pipe DACL; Unix sockets use CurrentUserOnly instead
        var sec = DaemonPipeServer.CreateCurrentUserSecurity();
        var rules = sec.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        rules.Should().ContainSingle();
        rules[0].IdentityReference.Should().Be(WindowsIdentity.GetCurrent().User);
        rules[0].AccessControlType.Should().Be(AccessControlType.Allow);
        sec.AreAccessRulesProtected.Should().BeTrue("inherited ACEs (e.g. Everyone) must not apply");
    }

    [Fact]
    public void Server_StopsCleanly_AndPipeIsGone()
    {
        var d = new InProcDaemon();
        var name = d.PipeName;
        d.Dispose();
        using var c = NewClient(name);
        c.TryConnect(200).Should().BeFalse();
    }
}

[Collection("DaemonIpc")]
public class DaemonIpcEventTests
{
    [Fact]
    public async Task AllEventKinds_AreDispatchedToOwner()
    {
        using var d = new InProcDaemon();
        var client = d.Connect();
        await client.CreateSessionAsync("p", 80, 24);

        var got = new ConcurrentQueue<string>();
        client.RawOutputReceived += (p, data) => got.Enqueue($"out:{p}:{Encoding.UTF8.GetString(data)}");
        client.TitleChanged += (p, t) => got.Enqueue($"title:{p}:{t}");
        client.CwdChanged += (p, c) => got.Enqueue($"cwd:{p}:{c}");
        client.BellReceived += p => got.Enqueue($"bell:{p}");
        client.SessionExited += (p, c) => got.Enqueue($"exit:{p}:{c}");

        d.Host.Output("p", "\u001b[31mhi"u8.ToArray());
        d.Host.Title("p", "vim \"x\"");
        d.Host.Cwd("p", @"C:\src");
        d.Host.Bell("p");
        d.Host.Exit("p", 3);

        WaitUntil(() => got.Count == 5).Should().BeTrue();
        got.Should().Equal("out:p:\u001b[31mhi", "title:p:vim \"x\"", @"cwd:p:C:\src", "bell:p", "exit:p:3");
    }

    [Fact]
    public async Task Events_ForUnownedPane_AreNotDelivered()
    {
        using var d = new InProcDaemon();
        var client = d.Connect();
        await client.CreateSessionAsync("mine", 80, 24);
        var panes = new ConcurrentQueue<string>();
        client.BellReceived += p => panes.Enqueue(p);

        d.Host.Bell("someone-elses");
        d.Host.Bell("mine");
        WaitUntil(() => panes.Count >= 1).Should().BeTrue();
        await client.PingAsync();
        panes.Should().Equal("mine");
    }

    [Fact]
    public async Task ExitedEvent_ReleasesLocalAttachment()
    {
        using var d = new InProcDaemon();
        var client = d.Connect();
        await client.CreateSessionAsync("p", 80, 24);
        client.AttachedPanes.Should().Contain("p");
        d.Host.Exit("p", 0);
        WaitUntil(() => !client.AttachedPanes.Contains("p")).Should().BeTrue();
    }

    [Fact]
    public async Task SplitUtf8InEventFromDaemon_IsDecodedCorrectly()
    {
        using var raw = new RawDaemon();
        using var client = NewClient(raw.PipeName);
        var titles = new ConcurrentQueue<string>();
        client.TitleChanged += (_, t) => titles.Enqueue(t);
        client.TryConnect(5000).Should().BeTrue();

        var bytes = Encoding.UTF8.GetBytes("{\"Type\":\"TITLE_CHANGED\",\"PaneId\":\"p\",\"Data\":\"日本語😀\"}\n");
        int split = Array.IndexOf(bytes, (byte)0xE6) + 1;
        await raw.SendBytesAsync(bytes[..split]);
        await Task.Delay(100);
        await raw.SendBytesAsync(bytes[split..]);
        WaitUntil(() => titles.Count == 1).Should().BeTrue();
        titles.Single().Should().Be("日本語😀");
    }
}

[Collection("DaemonIpc")]
public class DaemonIpcTakeoverTests
{
    [Fact]
    public async Task SecondClientAttach_TakesOver_FirstGetsDetached()
    {
        using var d = new InProcDaemon();
        var a = d.Connect();
        var b = d.Connect();
        var detachedA = new ConcurrentQueue<string>();
        var detachedB = new ConcurrentQueue<string>();
        a.Detached += p => detachedA.Enqueue(p);
        b.Detached += p => detachedB.Enqueue(p);

        (await a.CreateSessionAsync("p", 80, 24))!.IsExisting.Should().BeFalse();
        (await b.CreateSessionAsync("p", 80, 24))!.IsExisting.Should().BeTrue();

        WaitUntil(() => detachedA.Count == 1).Should().BeTrue();
        detachedA.Should().Equal("p");
        detachedB.Should().BeEmpty();
        a.AttachedPanes.Should().NotContain("p");
        b.AttachedPanes.Should().Contain("p");
    }

    [Fact]
    public async Task AfterTakeover_OnlyNewOwnerCanType()
    {
        using var d = new InProcDaemon();
        var a = d.Connect();
        var b = d.Connect();
        await a.CreateSessionAsync("p", 80, 24);
        await b.CreateSessionAsync("p", 80, 24);

        await a.WriteAsync("p", "A");
        await a.PingAsync(); // A's write has been processed once its ping returns
        await b.WriteAsync("p", "B");
        await b.PingAsync();
        d.Host.WrittenText("p").Should().Be("B");
    }

    [Fact]
    public async Task AfterTakeover_OutputGoesOnlyToNewOwner()
    {
        using var d = new InProcDaemon();
        var a = d.Connect();
        var b = d.Connect();
        int outA = 0, outB = 0;
        a.RawOutputReceived += (_, _) => Interlocked.Increment(ref outA);
        b.RawOutputReceived += (_, _) => Interlocked.Increment(ref outB);
        await a.CreateSessionAsync("p", 80, 24);
        await b.CreateSessionAsync("p", 80, 24);

        d.Host.Output("p", [1, 2, 3]);
        WaitUntil(() => outB == 1).Should().BeTrue();
        await a.PingAsync();
        outA.Should().Be(0);
    }

    [Fact]
    public async Task NonOwner_CannotCloseSession()
    {
        using var d = new InProcDaemon();
        var a = d.Connect();
        var b = d.Connect();
        await a.CreateSessionAsync("p", 80, 24);
        await b.CreateSessionAsync("p", 80, 24);
        await a.CloseSessionAsync("p");
        d.Host.Ops.Should().NotContain("close:p");
        await b.CloseSessionAsync("p");
        d.Host.Ops.Should().Contain("close:p");
    }

    [Fact]
    public async Task SameClient_NeverAttachesTwice()
    {
        using var d = new InProcDaemon();
        var a = d.Connect();
        var first = a.CreateSessionAsync("p", 80, 24);
        var second = a.CreateSessionAsync("p", 80, 24);
        (await first).Should().NotBeNull();
        (await second).Should().BeNull("a single app process must not attach the same pane twice");
        await a.PingAsync();
        d.Host.Ops.Count(o => o == "create:p").Should().Be(1);
    }

    [Fact]
    public async Task Detach_StopsEvents_AndAllowsReattach()
    {
        using var d = new InProcDaemon();
        var a = d.Connect();
        int bells = 0;
        a.BellReceived += _ => Interlocked.Increment(ref bells);
        await a.CreateSessionAsync("p", 80, 24);
        a.DetachSession("p");
        await a.PingAsync();
        d.Server.GetPaneOwner("p").Should().BeNull();
        d.Host.Bell("p");
        await a.PingAsync();
        bells.Should().Be(0);

        (await a.CreateSessionAsync("p", 80, 24))!.IsExisting.Should().BeTrue();
        d.Host.Bell("p");
        WaitUntil(() => bells == 1).Should().BeTrue();
    }

    [Fact]
    public async Task OwnerDisconnect_ReleasesOwnership()
    {
        using var d = new InProcDaemon();
        var a = d.Connect();
        await a.CreateSessionAsync("p", 80, 24);
        d.Server.GetPaneOwner("p").Should().NotBeNull();
        a.Dispose();
        WaitUntil(() => d.Server.GetPaneOwner("p") == null).Should().BeTrue();
    }
}

[Collection("DaemonIpc")]
public class DaemonIpcVersionTests
{
    [Fact]
    public void Hello_ReportsVersionInfo()
    {
        using var d = new InProcDaemon(buildId: "build-X");
        d.Host.LiveOverride = 2;
        var c = d.Connect(expectedBuild: "build-X");
        c.DaemonInfo.Should().NotBeNull();
        c.DaemonInfo!.ProtocolVersion.Should().Be(DaemonProtocol.Version);
        c.DaemonInfo.BuildId.Should().Be("build-X");
        c.DaemonInfo.ProcessId.Should().Be(Environment.ProcessId);
        c.DaemonInfo.LiveSessions.Should().Be(2);
        c.DaemonInfo.Clients.Should().Be(1);
        c.IsDaemonOutdated.Should().BeFalse();
        c.StatusMessage.Should().BeNull();
    }

    private static DaemonHelloInfo Hello(string build, int protocol = DaemonProtocol.Version) =>
        new() { ProtocolVersion = protocol, BuildId = build };

    [Fact]
    public void Policy_SameBuild_IsCompatible() =>
        DaemonVersionPolicy.Decide(Hello("a"), "a", 3, 2).Should().Be(DaemonVersionDecision.Compatible);

    [Fact]
    public void Policy_DifferentBuild_Idle_Restarts() =>
        DaemonVersionPolicy.Decide(Hello("old"), "new", 0, 0).Should().Be(DaemonVersionDecision.Restart);

    [Fact]
    public void Policy_DifferentBuild_LiveSessions_KeepsOutdated() =>
        DaemonVersionPolicy.Decide(Hello("old"), "new", 1, 0).Should().Be(DaemonVersionDecision.UseOutdated);

    [Fact]
    public void Policy_DifferentBuild_OtherClients_KeepsOutdated() =>
        DaemonVersionPolicy.Decide(Hello("old"), "new", 0, 1).Should().Be(DaemonVersionDecision.UseOutdated);

    [Fact]
    public void Policy_LegacyDaemon_IsOutdated()
    {
        DaemonVersionPolicy.Decide(null, "new", 0, 0).Should().Be(DaemonVersionDecision.Restart);
        DaemonVersionPolicy.Decide(null, null, 4, 0).Should().Be(DaemonVersionDecision.UseOutdated);
    }

    [Fact]
    public void Policy_ProtocolMismatch_IsOutdated_EvenIfBuildUnknown()
    {
        DaemonVersionPolicy.IsOutdated(Hello("a", protocol: 99), null).Should().BeTrue();
        DaemonVersionPolicy.IsOutdated(Hello("a"), null).Should().BeFalse("unknown expected build: compare protocol only");
    }

    [Fact]
    public void Client_OutdatedDaemonWithSessions_IsKept_AndStatusSurfaced()
    {
        using var d = new InProcDaemon(buildId: "old");
        d.Host.LiveOverride = 1;
        var c = DaemonTestUtil.NewClient(d.PipeName, "new");
        int statusChanges = 0;
        c.StatusChanged += () => statusChanges++;
        c.ConnectOrStartDaemon(5000).Should().BeTrue();
        c.IsConnected.Should().BeTrue();
        c.IsDaemonOutdated.Should().BeTrue();
        c.StatusMessage.Should().Be("Daemon outdated — restart to update");
        statusChanges.Should().BeGreaterThan(0);
        c.EvaluateVersionDecision().Should().Be(DaemonVersionDecision.UseOutdated);
        c.Dispose();
    }

    [Fact]
    public void Client_OutdatedIdleDaemon_IsShutDownAndReplaced()
    {
        var pipe = NewPipeName();
        var oldServer = new DaemonPipeServer(new FakeSessionHost(), pipe) { BuildId = "old" };
        var oldStopped = new ManualResetEventSlim();
        oldServer.ShutdownRequested += () => { oldServer.Stop(); oldStopped.Set(); };
        oldServer.Start();

        DaemonPipeServer? fresh = null;
        using var c = new DaemonClient(pipe)
        {
            ExpectedBuildIdProvider = () => "new",
            DaemonLauncher = () =>
            {
                oldStopped.Wait(5000).Should().BeTrue("the old daemon must have exited first");
                fresh = new DaemonPipeServer(new FakeSessionHost(), pipe) { BuildId = "new" };
                fresh.Start();
                return true;
            },
        };
        int disconnects = 0;
        c.Disconnected += () => disconnects++;
        try
        {
            c.ConnectOrStartDaemon(5000).Should().BeTrue();
            c.DaemonInfo!.BuildId.Should().Be("new");
            c.IsDaemonOutdated.Should().BeFalse();
            c.PingAsync().GetAwaiter().GetResult().Should().BeTrue();
            disconnects.Should().Be(0, "an intentional restart is not a crash");
        }
        finally
        {
            oldServer.Dispose();
            fresh?.Dispose();
        }
    }

    [Fact]
    public void Shutdown_IsRefused_WhileSessionsLive()
    {
        using var d = new InProcDaemon();
        d.Host.LiveOverride = 1;
        bool requested = false;
        d.Server.ShutdownRequested += () => requested = true;
        var c = d.Connect();
        var r = c.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.Shutdown }).GetAwaiter().GetResult();
        r!.Success.Should().BeFalse();
        r.Error.Should().Contain("live session");
        Thread.Sleep(150);
        requested.Should().BeFalse();
    }

    [Fact]
    public void Shutdown_WhenIdle_RaisesShutdownRequested()
    {
        using var d = new InProcDaemon();
        using var requested = new ManualResetEventSlim();
        d.Server.ShutdownRequested += () => requested.Set();
        var c = d.Connect();
        c.SendRawRequestAsync(new DaemonRequest { Type = DaemonMessageTypes.Shutdown }).GetAwaiter().GetResult()!.Success.Should().BeTrue();
        requested.Wait(2000).Should().BeTrue();
    }

    [Fact]
    public void IdlePolicy_ExitsOnlyWhenNoClientsNoSessionsAndTimeoutElapsed()
    {
        var now = DateTime.UtcNow;
        var t = TimeSpan.FromMinutes(10);
        DaemonIdlePolicy.ShouldExit(0, 0, now - TimeSpan.FromMinutes(11), now, t).Should().BeTrue();
        DaemonIdlePolicy.ShouldExit(0, 0, now - TimeSpan.FromMinutes(5), now, t).Should().BeFalse();
        DaemonIdlePolicy.ShouldExit(1, 0, now - TimeSpan.FromHours(1), now, t).Should().BeFalse();
        DaemonIdlePolicy.ShouldExit(0, 1, now - TimeSpan.FromHours(1), now, t).Should().BeFalse();
        DaemonIdlePolicy.DefaultIdleTimeout.Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void Server_LastActivity_AdvancesOnRequests()
    {
        using var d = new InProcDaemon();
        var before = d.Server.LastActivityUtc;
        Thread.Sleep(20);
        var c = d.Connect();
        c.PingAsync().GetAwaiter().GetResult();
        d.Server.LastActivityUtc.Should().BeAfter(before);
    }

    [Fact]
    public void BuildId_DependsOnFileContents()
    {
        using var dir = new TempDirForDaemon();
        File.WriteAllBytes(Path.Combine(dir.Path, "sterm-daemon.dll"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir.Path, "ShepherdTerm.Core.dll"), [4, 5, 6]);
        var id1 = DaemonBuildInfo.ComputeBuildId(dir.Path);
        DaemonBuildInfo.ComputeBuildId(dir.Path).Should().Be(id1);
        File.WriteAllBytes(Path.Combine(dir.Path, "ShepherdTerm.Core.dll"), [4, 5, 7]);
        DaemonBuildInfo.ComputeBuildId(dir.Path).Should().NotBe(id1);
        DaemonBuildInfo.ComputeBuildId(Path.Combine(dir.Path, "missing")).Should().BeNull();
    }

    private sealed class TempDirForDaemon : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sterm-buildid-" + Guid.NewGuid().ToString("N"));
        public TempDirForDaemon() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
    }
}

[Collection("DaemonIpc")]
public class DaemonIpcLifecycleTests
{
    [Fact]
    public void Dispose_DoesNotRaiseDisconnected()
    {
        using var d = new InProcDaemon();
        var c = d.Connect();
        int disconnects = 0;
        c.Disconnected += () => Interlocked.Increment(ref disconnects);
        c.Dispose();
        Thread.Sleep(300);
        disconnects.Should().Be(0);
        c.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task Dispose_CompletesPendingRequestsWithNull()
    {
        using var d = new InProcDaemon();
        d.Host.SnapshotGate = new ManualResetEventSlim();
        var c = d.Connect();
        await c.CreateSessionAsync("p", 80, 24);
        var snap = c.GetSnapshotAsync("p");
        await Task.Delay(100);
        c.Dispose();
        (await snap.WaitAsync(TimeSpan.FromSeconds(3))).Should().BeNull();
    }

    [Fact]
    public async Task AfterDispose_CallsAreHarmless()
    {
        using var d = new InProcDaemon();
        var c = d.Connect();
        c.Dispose();
        (await c.PingAsync()).Should().BeFalse();
        (await c.ListSessionsAsync()).Should().BeEmpty();
        (await c.CreateSessionAsync("p", 1, 1)).Should().BeNull();
        await c.WriteAsync("p", "x");
        c.TryConnect(200).Should().BeFalse("a disposed client stays disposed");
    }

    [Fact]
    public async Task ServerDeath_RaisesDisconnected_AndFailsPendingRequests()
    {
        var d = new InProcDaemon();
        d.Host.SnapshotGate = new ManualResetEventSlim();
        var c = d.Connect();
        using var disconnected = new ManualResetEventSlim();
        c.Disconnected += () => disconnected.Set();
        await c.CreateSessionAsync("p", 80, 24);
        var snap = c.GetSnapshotAsync("p");
        await Task.Delay(100);

        d.Server.Stop();
        disconnected.Wait(5000).Should().BeTrue();
        (await snap.WaitAsync(TimeSpan.FromSeconds(3))).Should().BeNull();
        c.IsConnected.Should().BeFalse();
        c.AttachedPanes.Should().BeEmpty();
        d.Dispose();
        c.Dispose();
    }

    [Fact]
    public async Task Reconnect_AfterDaemonRestart_Works()
    {
        var pipe = NewPipeName();
        var host = new FakeSessionHost();
        var first = new InProcDaemon(pipe, host: host);
        var c = DaemonTestUtil.NewClient(pipe);
        c.TryConnect(5000).Should().BeTrue();
        await c.CreateSessionAsync("p", 80, 24);
        using var lost = new ManualResetEventSlim();
        c.Disconnected += () => lost.Set();
        first.Dispose();
        lost.Wait(5000).Should().BeTrue();

        using var second = new InProcDaemon(pipe, host: host);
        c.TryConnect(5000).Should().BeTrue();
        (await c.PingAsync()).Should().BeTrue();
        (await c.CreateSessionAsync("p", 80, 24))!.IsExisting.Should().BeTrue("re-attach is allowed after reconnect");
        c.Dispose();
    }

    [Fact]
    public void Connect_NoServer_FailsFast()
    {
        using var c = NewClient(NewPipeName());
        var sw = System.Diagnostics.Stopwatch.StartNew();
        c.TryConnect(100).Should().BeFalse();
        sw.ElapsedMilliseconds.Should().BeLessThan(3000);
        c.StartDaemonAndConnect(maxRetries: 1).Should().BeFalse("the test launcher never starts anything");
    }
}

public class PipeLineReaderTests
{
    private static PipeLineReader Reader(byte[] bytes, int max = 1024, int buffer = 7) =>
        new(new MemoryStream(bytes), max, buffer);

    [Fact]
    public void SplitsLines_AcrossTinyBuffers_AndKeepsUtf8Intact()
    {
        var r = Reader(Encoding.UTF8.GetBytes("héllo 世界😀\nsecond\r\n\nthird\n"));
        r.ReadLine().Should().Be("héllo 世界😀");
        r.ReadLine().Should().Be("second");
        r.ReadLine().Should().Be("");
        r.ReadLine().Should().Be("third");
        r.ReadLine().Should().BeNull();
    }

    [Fact]
    public void OversizedLine_IsDropped_NextLineSurvives()
    {
        var r = Reader(Encoding.UTF8.GetBytes(new string('x', 5000) + "\nok\n"), max: 100);
        r.ReadLine().Should().Be("ok");
        r.OversizedLinesDropped.Should().Be(1);
    }

    [Fact]
    public void UnterminatedTrailingFragment_IsNotReturned()
    {
        var r = Reader(Encoding.UTF8.GetBytes("a\npartial"));
        r.ReadLine().Should().Be("a");
        r.ReadLine().Should().BeNull();
    }

    [Fact]
    public async Task Async_MatchesSync()
    {
        var r = Reader(Encoding.UTF8.GetBytes("one\ntwo\n"));
        (await r.ReadLineAsync()).Should().Be("one");
        (await r.ReadLineAsync()).Should().Be("two");
        (await r.ReadLineAsync()).Should().BeNull();
    }
}

/// <summary>Opt-in: a real ConPTY shell behind the real DaemonSessionManager (STERM_LIVE_TESTS=1).</summary>
[Collection("DaemonIpc")]
public class DaemonIpcLiveTests
{
    [Trait("Category", "Live")]
    [Trait("OS", "Windows")]
    [Fact]
    public async Task RealShell_EchoRoundTrip()
    {
        if (Environment.GetEnvironmentVariable("STERM_LIVE_TESTS") != "1" || !OperatingSystem.IsWindows())
            return;

        var pipe = NewPipeName();
        using var mgr = new DaemonSessionManager();
        using var server = new DaemonPipeServer(mgr, pipe);
        server.Start();
        using var c = NewClient(pipe);
        c.TryConnect(5000).Should().BeTrue();

        var output = new StringBuilder();
        c.RawOutputReceived += (_, d) => { lock (output) output.Append(Encoding.UTF8.GetString(d)); };
        (await c.CreateSessionAsync("live", 100, 30, command: "cmd.exe")).Should().NotBeNull();
        await Task.Delay(1500);
        await c.WriteAsync("live", "echo sterm-live-ok\r");
        WaitUntil(() => { lock (output) return output.ToString().Contains("sterm-live-ok\r\n") || output.ToString().Split("sterm-live-ok").Length > 2; }, 15_000)
            .Should().BeTrue();
        (await c.GetSnapshotAsync("live")).Should().NotBeNull();
        await c.CloseSessionAsync("live");
    }
}

// These tests measure real pipe timeouts; running them alongside the rest of the suite
// starves the thread pool and makes the timing assertions flaky.
[CollectionDefinition("DaemonIpc", DisableParallelization = true)]
public sealed class DaemonIpcCollection;
