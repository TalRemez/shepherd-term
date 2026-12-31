using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.IPC;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Real named-pipe tests on unique random pipe names (never the app's "sterm" pipe).
/// Each half is tested against a hand-written raw peer, plus end-to-end client/server tests.
/// (Previously both sides wrote a UTF-8 BOM before reading and deadlocked each other; neither sends a BOM now.)
/// </summary>
// Real pipes with timeouts: run alone so a loaded parallel run can't trip them.
[Collection("RealTimeTimers")]
public class NamedPipeRoundTripIpcTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly string _tag = "test-" + Guid.NewGuid().ToString("N");
    private readonly NamedPipeServer _server;
    private readonly ConcurrentQueue<(string Cmd, Dictionary<string, string> Args)> _received = new();

    public NamedPipeRoundTripIpcTests()
    {
        _server = new NamedPipeServer(_tag);
        _server.OnCommand = (cmd, args) =>
        {
            _received.Enqueue((cmd, new Dictionary<string, string>(args)));
            return Task.FromResult(JsonSerializer.Serialize(new { ok = true, cmd }));
        };
        _server.Start();
    }

    public void Dispose() => _server.Dispose();

    /// <summary>Raw client: writes one request line, then reads one response line (server sends no BOM).</summary>
    private static async Task<string?> RawRequest(string pipeName, string requestLine)
    {
        using var pipe = new NamedPipeClientStream(".", PipeEndpoint.StreamName(pipeName), PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(requestLine + "\n")).AsTask().WaitAsync(Timeout);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
        return await reader.ReadLineAsync().WaitAsync(Timeout);
    }

    private Task<string?> Raw(string line) => RawRequest("sterm-" + _tag, line);

    /// <summary>Raw server that captures the exact request line NamedPipeClient sends.</summary>
    private static async Task<(string? Line, string Response)> CaptureClientLine(string command, Dictionary<string, string>? args)
    {
        var tag = "test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(PipeEndpoint.StreamName("sterm-" + tag), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var send = Task.Run(() => NamedPipeClient.SendCommand(command, args, tag, 5000));
        await server.WaitForConnectionAsync().WaitAsync(Timeout);
        using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
        var line = await reader.ReadLineAsync().WaitAsync(Timeout);
        await server.WriteAsync(Encoding.UTF8.GetBytes("{\"ok\":true}\n")).AsTask().WaitAsync(Timeout);
        var response = await send.WaitAsync(Timeout);
        return (line, response);
    }

    /// <summary>What the app's OnCommand would receive for the given client args (client encoding + server parsing).</summary>
    private static async Task<Dictionary<string, string>> ClientToServerArgs(Dictionary<string, string> args)
    {
        var (line, _) = await CaptureClientLine("CMD", args);
        var (cmd, parsed) = NamedPipeServer.ParseRequestLine(line!);
        cmd.Should().Be("CMD");
        return parsed;
    }

    // ── End-to-end ────────────────────────────────────────────────────

    [Fact]
    public async Task EndToEnd_ClientAndServer_DoNotDeadlock()
    {
        // Regression (was a bug): NamedPipeClient.SendCommand and NamedPipeServer.HandleConnection both build
        // StreamWriter(pipe, Encoding.UTF8) { AutoFlush = true } before reading; the AutoFlush setter synchronously writes
        // the UTF-8 BOM and blocks until the peer reads, while the peer does the same, so every `sterm` CLI call hangs
        // forever (the client timeout covers only Connect/Read, not this write). Fix: new UTF8Encoding(false).
        var send = Task.Run(() => NamedPipeClient.SendCommand("status", null, _tag, 3000));
        var finished = await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(6)));
        finished.Should().BeSameAs(send, "the CLI request should complete instead of deadlocking");
        (await send).Should().Contain("\"ok\":true");
    }

    // ── Server half (raw BOM-aware client) ─────────────────────────────

    [Fact]
    public async Task Server_UppercasesCommand_AndReturnsHandlerResponse()
    {
        var resp = await Raw("workspace.list");
        using var doc = JsonDocument.Parse(resp!);
        doc.RootElement.GetProperty("cmd").GetString().Should().Be("WORKSPACE.LIST");
        _received.Single().Cmd.Should().Be("WORKSPACE.LIST");
    }

    [Fact]
    public async Task Server_ParsesKeyValueArgs()
    {
        await Raw("NOTIFY title=Build body=\"all tests passed\" subtitle=x=y");
        _received.Single().Args.Should().Equal(new Dictionary<string, string>
        {
            ["title"] = "Build", ["body"] = "all tests passed", ["subtitle"] = "x=y",
        });
    }

    [Fact]
    public async Task Server_ParsesJsonArgs()
    {
        await Raw("pane.write {\"text\":\"a \\\"quoted\\\" b\\nnext\",\"submit\":\"true\"}");
        var (cmd, args) = _received.Single();
        cmd.Should().Be("PANE.WRITE");
        args["text"].Should().Be("a \"quoted\" b\nnext");
        args["submit"].Should().Be("true");
    }

    [Fact]
    public async Task Server_UnicodeArgs()
    {
        await Raw("NOTIFY body=\"héllo→世界😀\"");
        _received.Single().Args["body"].Should().Be("héllo→世界😀");
    }

    [Fact]
    public async Task Server_SequentialConnections()
    {
        for (int i = 0; i < 4; i++)
            await Raw($"PING i={i}");
        _received.Select(r => r.Args["i"]).Should().Equal("0", "1", "2", "3");
    }

    [Fact]
    public async Task Server_ConcurrentClients()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => Raw($"PING i={i}"))));
        responses.Should().AllSatisfy(r => r.Should().Contain("\"ok\":true"));
        _received.Select(r => r.Args["i"]).Should().BeEquivalentTo(Enumerable.Range(0, 6).Select(i => i.ToString()));
    }

    [Fact]
    public async Task Server_EmptyRequestLine_ClosesWithoutCallingHandler()
    {
        (await Raw("")).Should().BeNull();
        _received.Should().BeEmpty();
    }

    [Fact]
    public async Task Server_NoHandler_ReturnsErrorJson()
    {
        var tag = "test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServer(tag);
        server.Start();
        (await RawRequest("sterm-" + tag, "STATUS")).Should().Contain("No handler registered");
    }

    [Fact]
    public async Task Server_HandlerThrows_ClientGetsErrorResponse()
    {
        // Regression (was a bug): HandleConnection only catches IOException/OperationCanceledException; a throwing OnCommand closes the
        // pipe with no reply (client reads EOF) and the exception is lost as an unobserved task exception.
        var tag = "test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServer(tag);
        server.OnCommand = (_, _) => throw new InvalidOperationException("boom");
        server.Start();
        (await RawRequest("sterm-" + tag, "STATUS")).Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Server_MultiLineHandlerResponse_IsDeliveredWhole()
    {
        // Regression (was a bug): responses are framed by a single newline with no escaping; a handler returning indented JSON is
        // truncated to its first line ("{") on the client side.
        var tag = "test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServer(tag);
        server.OnCommand = (_, _) => Task.FromResult(JsonSerializer.Serialize(new { ok = true }, new JsonSerializerOptions { WriteIndented = true }));
        server.Start();
        (await RawRequest("sterm-" + tag, "STATUS")).Should().Contain("\"ok\": true");
    }

    // ── Client half (raw server) ───────────────────────────────────────

    [Fact]
    public async Task Client_SendsCommandAndArgsAsOneJsonLine()
    {
        var (line, response) = await CaptureClientLine("NOTIFY", new() { ["title"] = "Build", ["body"] = "all good" });
        line.Should().Be("{\"command\":\"NOTIFY\",\"args\":{\"title\":\"Build\",\"body\":\"all good\"}}");
        response.Should().Be("{\"ok\":true}");
    }

    [Fact]
    public async Task Client_NoArgs_SendsBareCommand()
    {
        (await CaptureClientLine("STATUS", null)).Line.Should().Be("{\"command\":\"STATUS\",\"args\":{}}");
    }

    [Fact]
    public async Task ClientToServer_SimpleAndSpacedValues()
    {
        var args = await ClientToServerArgs(new() { ["title"] = "Build", ["body"] = "all tests passed", ["empty"] = "" });
        args.Should().Equal(new Dictionary<string, string> { ["title"] = "Build", ["body"] = "all tests passed", ["empty"] = "" });
    }

    [Fact]
    public async Task ClientToServer_UnicodeValue()
    {
        (await ClientToServerArgs(new() { ["body"] = "héllo 世界 😀" }))["body"].Should().Be("héllo 世界 😀");
    }

    [Fact]
    public async Task ClientToServer_ApostropheWithoutSpaces_IsPreserved()
    {
        // Regression (was a bug): client only quotes values containing spaces; server treats a bare ' as a quote char, so "don't" arrives as "dont".
        (await ClientToServerArgs(new() { ["body"] = "don't" }))["body"].Should().Be("don't");
    }

    [Fact]
    public async Task ClientToServer_ValueWithDoubleQuotesAndSpaces_IsPreserved()
    {
        // Regression (was a bug): client wraps in "..." without escaping embedded quotes, so the server splits the value apart.
        (await ClientToServerArgs(new() { ["text"] = "echo \"hello world\"" }))["text"].Should().Be("echo \"hello world\"");
    }

    [Fact]
    public async Task ClientToServer_ValueWithNewline_IsPreserved()
    {
        // Regression (was a bug): line-based protocol with no escaping; a newline in a value truncates the request (server uses ReadLine).
        var args = await ClientToServerArgs(new() { ["text"] = "line1\nline2", ["submit"] = "true" });
        args.Should().Contain("text", "line1\nline2").And.Contain("submit", "true");
    }

    [Fact]
    public async Task Client_NoServer_FailsWithinTimeout()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var act = () => NamedPipeClient.SendCommand("STATUS", null, "test-none-" + Guid.NewGuid().ToString("N"), 300);
        await act.Should().ThrowAsync<Exception>();
        sw.ElapsedMilliseconds.Should().BeLessThan(3000);
    }

    [Fact]
    public async Task Client_NoServer_ThrowsTimeoutException()
    {
        // Regression (was a bug): SendCommand times out via CancellationToken -> OperationCanceledException, but the CLI only catches
        // TimeoutException for its "Could not connect to Shepherd Term. Is it running?" message (prints "operation was canceled").
        var act = () => NamedPipeClient.SendCommand("STATUS", null, "test-none-" + Guid.NewGuid().ToString("N"), 300);
        await act.Should().ThrowAsync<TimeoutException>();
    }
}
