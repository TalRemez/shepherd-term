using System.Diagnostics;
using System.Text.Json;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>Claude Code / Codex hook payloads, the event → state mapping and the per-pane agent session record.</summary>
public class AgentHookTests
{
    private static string Payload(string evt, string extra = "") =>
        $$"""{"session_id":"abc-123","transcript_path":"C:\\Users\\me\\.claude\\projects\\x\\abc-123.jsonl","cwd":"C:\\src\\app","hook_event_name":"{{evt}}"{{extra}}}""";

    private static readonly Dictionary<string, string> Env = new()
    {
        ["STERM_PANE_ID"] = "pane-7",
        ["STERM_SURFACE_ID"] = "surface-7",
        ["STERM_WORKSPACE_ID"] = "ws-7",
    };

    private static string? GetEnv(string name) => Env.GetValueOrDefault(name);

    [Fact]
    public void ParsePayload_ReadsIdsCwdAndEvent_ButNeverThePrompt()
    {
        var p = AgentHook.ParsePayload(Payload("UserPromptSubmit", ",\"prompt\":\"secret plans\""))!;
        p.EventName.Should().Be("UserPromptSubmit");
        p.SessionId.Should().Be("abc-123");
        p.Cwd.Should().Be(@"C:\src\app");
        p.Should().NotBeNull();
        p.ToString().Should().NotContain("secret plans");
    }

    [Fact]
    public void ParsePayload_Notification_HasMessage()
    {
        var p = AgentHook.ParsePayload(Payload("Notification", ",\"message\":\"Claude needs your permission to use Bash\""))!;
        p.Message.Should().Be("Claude needs your permission to use Bash");
    }

    [Fact]
    public void ParsePayload_CodexNotify()
    {
        var p = AgentHook.ParsePayload("""{"type":"agent-turn-complete","thread-id":"t-1","turn-id":"9","cwd":"C:\\w","last-assistant-message":"done"}""")!;
        p.EventName.Should().Be("agent-turn-complete");
        p.SessionId.Should().Be("t-1");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData(null)]
    public void ParsePayload_Garbage_IsNull(string? json)
    {
        AgentHook.ParsePayload(json).Should().BeNull();
    }

    [Theory]
    [InlineData("SessionStart", PaneActivity.Idle)]
    [InlineData("UserPromptSubmit", PaneActivity.Working)]
    [InlineData("PreToolUse", PaneActivity.Working)]
    [InlineData("PostToolUse", PaneActivity.Working)]
    [InlineData("Notification", PaneActivity.NeedsInput)]
    [InlineData("Stop", PaneActivity.Idle)]
    [InlineData("SubagentStop", PaneActivity.Idle)]
    [InlineData("agent-turn-complete", PaneActivity.Idle)]
    public void TryMapEvent_KnownEvents(string evt, PaneActivity expected)
    {
        AgentHook.TryMapEvent(evt, out var state).Should().BeTrue();
        state.Should().Be(expected);
    }

    [Fact]
    public void TryMapEvent_SessionEnd_Clears()
    {
        AgentHook.TryMapEvent("SessionEnd", out var state).Should().BeTrue();
        state.Should().BeNull();
    }

    [Theory]
    [InlineData("PreCompact")]
    [InlineData(null)]
    public void TryMapEvent_Other_NoChange(string? evt)
    {
        AgentHook.TryMapEvent(evt, out _).Should().BeFalse();
    }

    [Fact]
    public void BuildPipeArgs_CarriesPaneIdsStateAndSession()
    {
        var args = AgentHook.BuildPipeArgs(Payload("PreToolUse", ",\"tool_input\":{\"command\":\"rm -rf\"}"), "claude", null, GetEnv)!;
        args["paneId"].Should().Be("pane-7");
        args["surfaceId"].Should().Be("surface-7");
        args["workspaceId"].Should().Be("ws-7");
        args["state"].Should().Be("working");
        args["event"].Should().Be("PreToolUse");
        args["sessionId"].Should().Be("abc-123");
        args["cwd"].Should().Be(@"C:\src\app");
        args["agent"].Should().Be("claude");
        string.Join(" ", args.Values).Should().NotContain("rm -rf").And.NotContain(".jsonl");
    }

    [Fact]
    public void BuildPipeArgs_Notification_CarriesMessage()
    {
        var args = AgentHook.BuildPipeArgs(Payload("Notification", ",\"message\":\"Need approval\""), null, null, GetEnv)!;
        args["state"].Should().Be("needs-input");
        args["message"].Should().Be("Need approval");
    }

    [Fact]
    public void BuildPipeArgs_StateOverride_ForUnknownPayload()
    {
        var args = AgentHook.BuildPipeArgs("garbage", "codex", "working", GetEnv)!;
        args["state"].Should().Be("working");
        args["agent"].Should().Be("codex");
        args.Should().NotContainKey("sessionId");
    }

    [Fact]
    public void BuildPipeArgs_NothingToReport_IsNull()
    {
        AgentHook.BuildPipeArgs("", null, null, GetEnv).Should().BeNull();
    }

    [Fact]
    public void BuildPipeArgs_OutsideShepherdTerm_IsNull()
    {
        AgentHook.BuildPipeArgs(Payload("Stop"), null, null, _ => null).Should().BeNull();
    }

    private static (PaneActivityTracker Tracker, PaneAgentSessionStore Store, AgentHookHandler Handler, List<AgentHookNotification> Notes) Handler(string? path = null)
    {
        var tracker = new PaneActivityTracker();
        var store = new PaneAgentSessionStore(path, TimeSpan.FromMilliseconds(10));
        var notes = new List<AgentHookNotification>();
        var handler = new AgentHookHandler(tracker, store, () => new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero))
        {
            Notify = notes.Add,
        };
        return (tracker, store, handler, notes);
    }

    [Fact]
    public void Handler_RecordsSession_AndReportsState()
    {
        var (tracker, store, handler, notes) = Handler();
        var reply = handler.Handle(AgentHook.BuildPipeArgs(Payload("UserPromptSubmit"), "claude", null, GetEnv)!);
        reply.Should().Contain("\"ok\":true");
        tracker.GetState("pane-7").Should().Be(PaneActivity.Working);
        store.Get("pane-7").Should().BeEquivalentTo(new AgentSessionInfo
        {
            Agent = "claude",
            SessionId = "abc-123",
            Cwd = @"C:\src\app",
            LastEvent = "UserPromptSubmit",
            UpdatedAt = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero),
        });
        notes.Should().BeEmpty();
    }

    [Fact]
    public void Handler_Notification_RaisesNotification_AndNeedsInput()
    {
        var (tracker, _, handler, notes) = Handler();
        handler.Handle(AgentHook.BuildPipeArgs(Payload("Notification", ",\"message\":\"Claude is waiting for your input\""), "claude", null, GetEnv)!);
        tracker.GetState("pane-7").Should().Be(PaneActivity.NeedsInput);
        notes.Should().ContainSingle().Which.Should().Be(new AgentHookNotification("pane-7", "surface-7", "ws-7", "Claude Code", "Claude is waiting for your input"));
    }

    [Fact]
    public void Handler_StopThenSessionEnd()
    {
        var (tracker, store, handler, _) = Handler();
        handler.Handle(AgentHook.BuildPipeArgs(Payload("Stop"), "claude", null, GetEnv)!);
        tracker.GetState("pane-7").Should().Be(PaneActivity.Idle);
        handler.Handle(AgentHook.BuildPipeArgs(Payload("SessionEnd"), "claude", null, GetEnv)!);
        store.Get("pane-7")!.LastEvent.Should().Be("SessionEnd");
    }

    [Fact]
    public void Handler_UnknownPane_IsRejected()
    {
        var (tracker, store, handler, _) = Handler();
        handler.PaneExists = _ => false;
        handler.Handle(AgentHook.BuildPipeArgs(Payload("Stop"), "claude", null, GetEnv)!).Should().Contain("error");
        store.Get("pane-7").Should().BeNull();
        tracker.KnownPanes.Should().BeEmpty();
    }

    [Fact]
    public void Store_PersistsAndReloads()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sterm-test-agents-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "pane-agents.json");
        try
        {
            var (_, store, handler, _) = Handler(path);
            handler.Handle(AgentHook.BuildPipeArgs(Payload("PreToolUse"), "claude", null, GetEnv)!);
            store.Flush();
            File.Exists(path).Should().BeTrue();
            File.ReadAllText(path).Should().Contain("abc-123").And.NotContain(".jsonl");

            var reloaded = new PaneAgentSessionStore(path);
            reloaded.Load();
            reloaded.Get("pane-7")!.SessionId.Should().Be("abc-123");
            reloaded.Get("pane-7")!.Cwd.Should().Be(@"C:\src\app");
            ((IPaneAgentSessionSource)reloaded).Get("pane-7")!.Agent.Should().Be("claude");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Store_SavesSoonAfterAChange_WithoutExplicitFlush()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sterm-test-agents-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "pane-agents.json");
        try
        {
            using var store = new PaneAgentSessionStore(path, TimeSpan.FromMilliseconds(20));
            store.Set("p", new AgentSessionInfo { Agent = "claude", SessionId = "s1", UpdatedAt = DateTimeOffset.UtcNow });
            var sw = Stopwatch.StartNew();
            while (!File.Exists(path) && sw.Elapsed < TimeSpan.FromSeconds(5))
                Thread.Sleep(10);
            File.Exists(path).Should().BeTrue("records are written shortly after a change, not only at exit");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Store_Merge_KeepsNewer_AndRemoveForgets()
    {
        var store = new PaneAgentSessionStore(null);
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        store.Set("p", new AgentSessionInfo { Agent = "claude", SessionId = "new", UpdatedAt = t.AddHours(1) });
        store.Merge("p", new AgentSessionInfo { Agent = "claude", SessionId = "old", UpdatedAt = t });
        store.Get("p")!.SessionId.Should().Be("new");
        store.Merge("q", new AgentSessionInfo { Agent = "codex", SessionId = "q1", UpdatedAt = t });
        store.Get("q")!.SessionId.Should().Be("q1");
        store.Remove("p");
        store.Get("p").Should().BeNull();
    }

    [Fact]
    public void SessionJson_PersistsAgentSessionOnPaneSnapshot()
    {
        var path = Path.Combine(Path.GetTempPath(), "sterm-test-session-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var surface = new Surface { Name = "T" };
            var paneId = surface.RootSplitNode.PaneId!;
            surface.PaneSnapshots[paneId] = new PaneStateSnapshot
            {
                WorkingDirectory = @"C:\src",
                AgentSession = new AgentSessionInfo { Agent = "claude", SessionId = "abc", Cwd = @"C:\src", LastEvent = "Stop", UpdatedAt = DateTimeOffset.UnixEpoch },
            };
            var workspace = new Workspace { Name = "W" };
            workspace.Surfaces.Add(surface);
            workspace.SelectedSurface = surface;
            var state = SessionPersistenceService.BuildState([workspace], 0, 0, 0, 800, 600, false, 280, true, false);
            SessionPersistenceService.Save(state, path);

            File.ReadAllText(path).Should().Contain("\"agentSession\"");
            var loaded = SessionPersistenceService.Load(path)!;
            loaded.Workspaces[0].Surfaces[0].PaneSnapshots[paneId].AgentSession!.SessionId.Should().Be("abc");
        }
        finally
        {
            File.Delete(path);
        }
    }
}

/// <summary>
/// `sterm state` and `sterm hook` end to end (Program.Main → pipe → in-process server → the Core
/// handlers the app uses). Random pipe tags; never the user's Shepherd Term.
/// </summary>
[Collection("Console")]
public class CliStateAndHookEndToEndIpcTests : IDisposable
{
    private readonly string _tag = "test-" + Guid.NewGuid().ToString("N");
    private readonly NamedPipeServer _server;
    private readonly PaneActivityTracker _tracker = new();
    private readonly PaneAgentSessionStore _store = new(null);
    private readonly AgentHookHandler _hooks;
    private readonly List<AgentHookNotification> _notes = [];
    private readonly string? _origTag = ShepherdTerm.Cli.Program.PipeTag;
    private readonly Func<TextReader?> _origInput = ShepherdTerm.Cli.Program.HookInput;
    private readonly Dictionary<string, string?> _savedEnv;

    public CliStateAndHookEndToEndIpcTests()
    {
        _hooks = new AgentHookHandler(_tracker, _store) { Notify = _notes.Add, PaneExists = p => p == "pane-7" };
        _server = new NamedPipeServer(_tag);
        // Mirrors MainViewModel.HandlePipeCommand → PaneActivityHub.
        _server.OnCommand = (command, args) => Task.FromResult(command switch
        {
            "PANE.STATE" => _tracker.HandleStateCommand(args, p => p == "pane-7"),
            AgentHook.PipeCommand => _hooks.Handle(args),
            _ => JsonSerializer.Serialize(new { error = $"Unknown command: {command}" }),
        });
        _server.Start();
        // sterm hook skips the pipe when it doesn't exist yet; wait for the first instance.
        var sw = Stopwatch.StartNew();
        while (!NamedPipeClient.PipeExists(_tag) && sw.Elapsed < TimeSpan.FromSeconds(5))
            Thread.Sleep(5);
        ShepherdTerm.Cli.Program.PipeTag = _tag;
        _savedEnv = new[] { "STERM_PANE_ID", "STERM_SURFACE_ID", "STERM_WORKSPACE_ID" }.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        Environment.SetEnvironmentVariable("STERM_PANE_ID", "pane-7");
        Environment.SetEnvironmentVariable("STERM_SURFACE_ID", "surface-7");
        Environment.SetEnvironmentVariable("STERM_WORKSPACE_ID", "ws-7");
    }

    public void Dispose()
    {
        foreach (var (name, value) in _savedEnv)
            Environment.SetEnvironmentVariable(name, value);
        ShepherdTerm.Cli.Program.PipeTag = _origTag;
        ShepherdTerm.Cli.Program.HookInput = _origInput;
        _server.Dispose();
    }

    private static (int Code, string Out, string Err) RunMain(params string[] args)
    {
        var origOut = Console.Out;
        var origErr = Console.Error;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var run = Task.Run(() => ShepherdTerm.Cli.Program.Main(args));
            run.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the CLI must not deadlock");
            return (run.Result, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(origOut);
            Console.SetError(origErr);
        }
    }

    [Fact]
    public void State_FromInsideAPane_ReachesTheTracker()
    {
        var (code, stdout, stderr) = RunMain("state", "needs-input");
        stderr.Should().BeEmpty();
        code.Should().Be(0);
        stdout.Should().Contain("\"ok\":true");
        _tracker.GetState("pane-7").Should().Be(PaneActivity.NeedsInput);

        RunMain("state", "working").Code.Should().Be(0);
        _tracker.GetState("pane-7").Should().Be(PaneActivity.Working);
    }

    [Fact]
    public void State_Clear_FallsBackToHeuristics()
    {
        RunMain("state", "working");
        RunMain("state", "clear").Code.Should().Be(0);
        _tracker.GetState("pane-7").Should().Be(PaneActivity.Idle);
    }

    [Fact]
    public void State_Unknown_IsUsageError()
    {
        var (code, _, stderr) = RunMain("state", "sleepy");
        code.Should().Be(1);
        stderr.Should().Contain("Usage: sterm state");
    }

    [Fact]
    public void State_OutsideShepherdTerm_IsError()
    {
        Environment.SetEnvironmentVariable("STERM_PANE_ID", null);
        var (code, _, stderr) = RunMain("state", "idle");
        code.Should().Be(1);
        stderr.Should().Contain("STERM_PANE_ID");
    }

    [Fact]
    public void BuildStateArgs_UsesPaneEnvironment()
    {
        var args = ShepherdTerm.Cli.Program.BuildStateArgs(["Needs_Input"], n => n switch
        {
            "STERM_PANE_ID" => " p1 ",
            "STERM_SURFACE_ID" => "s1",
            _ => null,
        }, out var error)!;
        error.Should().BeNull();
        args.Should().BeEquivalentTo(new Dictionary<string, string> { ["state"] = "needs-input", ["paneId"] = "p1", ["surfaceId"] = "s1" });
    }

    [Fact]
    public void Hook_ReadsStdin_IsSilent_AndRecordsSession()
    {
        ShepherdTerm.Cli.Program.HookInput = () => new StringReader(
            """{"session_id":"s-42","transcript_path":"C:\\t.jsonl","cwd":"C:\\src","hook_event_name":"PreToolUse","tool_input":{"command":"ls"}}""");
        var (code, stdout, stderr) = RunMain("hook", "--agent", "claude");
        code.Should().Be(0);
        stdout.Should().BeEmpty("hooks must not print: agents may read hook stdout");
        stderr.Should().BeEmpty();
        _tracker.GetState("pane-7").Should().Be(PaneActivity.Working);
        _store.Get("pane-7")!.SessionId.Should().Be("s-42");
        _store.Get("pane-7")!.Cwd.Should().Be(@"C:\src");
    }

    [Fact]
    public void Hook_Notification_RaisesNotification()
    {
        ShepherdTerm.Cli.Program.HookInput = () => new StringReader(
            """{"session_id":"s-42","cwd":"C:\\src","hook_event_name":"Notification","message":"Claude needs your permission to use Bash"}""");
        RunMain("hook").Code.Should().Be(0);
        _tracker.GetState("pane-7").Should().Be(PaneActivity.NeedsInput);
        _notes.Should().ContainSingle().Which.Body.Should().Be("Claude needs your permission to use Bash");
    }

    [Fact]
    public void Hook_NoPayload_WithStateFlag_IsAStatePing()
    {
        ShepherdTerm.Cli.Program.HookInput = () => null;
        RunMain("hook", "--state", "idle").Code.Should().Be(0);
        _tracker.GetState("pane-7").Should().Be(PaneActivity.Idle);
    }

    [Fact]
    public void Hook_CodexJsonArgument()
    {
        ShepherdTerm.Cli.Program.HookInput = () => null;
        RunMain("hook", "--agent", "codex", """{"type":"agent-turn-complete","thread-id":"t-9","cwd":"C:\\w"}""").Code.Should().Be(0);
        _tracker.GetState("pane-7").Should().Be(PaneActivity.Idle);
        _store.Get("pane-7")!.Agent.Should().Be("codex");
    }

    [Fact]
    public void Hook_WhenShepherdTermIsNotRunning_ExitsZeroQuietlyAndFast()
    {
        ShepherdTerm.Cli.Program.PipeTag = "test-none-" + Guid.NewGuid().ToString("N");
        ShepherdTerm.Cli.Program.HookInput = () => new StringReader("""{"session_id":"s","hook_event_name":"Stop"}""");
        RunMain("hook"); // warm up (JIT)
        var sw = Stopwatch.StartNew();
        var (code, stdout, stderr) = RunMain("hook");
        sw.Stop();
        code.Should().Be(0);
        stdout.Should().BeEmpty();
        stderr.Should().BeEmpty();
        sw.ElapsedMilliseconds.Should().BeLessThan(500, "no connect timeout when the pipe doesn't exist");
    }

    [Fact]
    public void Hook_GarbageInput_ExitsZero()
    {
        ShepherdTerm.Cli.Program.HookInput = () => new StringReader("{{{ not json");
        var (code, stdout, _) = RunMain("hook");
        code.Should().Be(0);
        stdout.Should().BeEmpty();
        _tracker.KnownPanes.Should().BeEmpty();
    }

    [Fact]
    public void PipeExists_TellsRunningFromMissing()
    {
        // The server creates its first pipe instance asynchronously after Start.
        var sw = Stopwatch.StartNew();
        while (!NamedPipeClient.PipeExists(_tag) && sw.Elapsed < TimeSpan.FromSeconds(5))
            Thread.Sleep(10);
        NamedPipeClient.PipeExists(_tag).Should().BeTrue();
        NamedPipeClient.PipeExists("test-none-" + Guid.NewGuid().ToString("N")).Should().BeFalse();
    }
}
