using System.Text.Json;
using CliProgram = Cmux.Cli.Program;
using Cmux.Core.Services.Automation;
using Cmux.Core.Services.Layouts;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

/// <summary>
/// Automation commands: palette matching, the pipe handlers (with a fake host) and the CLI
/// argument builders (<c>workspace create --preset</c>, <c>palette</c>, <c>search-all</c>,
/// <c>focus</c>, <c>send</c>, <c>pane list</c>). Nothing here connects to a running cmux.
/// </summary>
public class AutomationCommandTests
{
    private static readonly string[] Titles =
    [
        "New Workspace", "Search", "Search all panes", "Agent dashboard", "Agent timeline (focused pane)",
        "Toggle away from cmux", "Toggle Agent Chat", "Save layout as preset…",
    ];

    // ── PaletteCommandMatcher ───────────────────────────────────

    [Fact]
    public void Match_ExactTitle_WinsOverLongerPrefixMatches()
    {
        PaletteCommandMatcher.Match(Titles, "Search").Title.Should().Be("Search");
    }

    [Fact]
    public void Match_ExactTitle_IsCaseInsensitive()
    {
        PaletteCommandMatcher.Match(Titles, "agent DASHBOARD").Title.Should().Be("Agent dashboard");
    }

    [Fact]
    public void Match_UniquePrefix_Runs()
    {
        PaletteCommandMatcher.Match(Titles, "toggle away").Title.Should().Be("Toggle away from cmux");
        PaletteCommandMatcher.Match(Titles, "Save layout as preset").Title.Should().Be("Save layout as preset…");
    }

    [Fact]
    public void Match_AmbiguousPrefix_ListsThePrefixMatches()
    {
        var match = PaletteCommandMatcher.Match(Titles, "Agent");
        match.Found.Should().BeFalse();
        match.Candidates.Should().BeEquivalentTo("Agent dashboard", "Agent timeline (focused pane)");
    }

    [Fact]
    public void Match_NoPrefix_ListsTitlesContainingTheQuery()
    {
        var match = PaletteCommandMatcher.Match(Titles, "panes");
        match.Found.Should().BeFalse();
        match.Candidates.Should().Equal("Search all panes");
    }

    [Fact]
    public void Match_NothingMatches_ListsEveryTitle()
    {
        var match = PaletteCommandMatcher.Match(Titles, "zzz");
        match.Found.Should().BeFalse();
        match.Candidates.Should().HaveCount(Titles.Length);
    }

    [Fact]
    public void Match_EmptyQuery_DoesNotRun()
    {
        PaletteCommandMatcher.Match(Titles, "  ").Found.Should().BeFalse();
    }

    // ── AutomationCommandHandler ────────────────────────────────

    private sealed class FakeHost : IAutomationHost
    {
        public List<string> Ran { get; } = [];
        public List<(string Pane, string Text)> Writes { get; } = [];
        public List<string> Log { get; } = [];
        public (string? Name, LayoutPreset? Preset)? Created { get; private set; }
        public string? SearchQuery { get; private set; }
        public HashSet<string> Panes { get; } = ["p1", "p2"];

        public IReadOnlyList<AutomationPaletteEntry> PaletteEntries() =>
            Titles.Select(t => new AutomationPaletteEntry(t, "View")).ToList();

        public bool RunPaletteEntry(string title)
        {
            Ran.Add(title);
            return true;
        }

        public AutomationWorkspace CreateWorkspace(string? name, LayoutPreset? preset)
        {
            Created = (name, preset);
            var count = preset?.PaneCount ?? 1;
            var panes = Enumerable.Range(1, count).Select(i => new AutomationPane($"pane-{i}", $"name {i}", "s1")).ToList();
            return new AutomationWorkspace("ws-1", name ?? "Workspace 2", panes);
        }

        public bool OpenSearchAll(string query)
        {
            SearchQuery = query;
            return true;
        }

        public AutomationFocusResult? FocusPane(string paneId) =>
            Panes.Contains(paneId) ? new AutomationFocusResult("ws-1", "demo", "s1", paneId) : null;

        public AutomationFocusResult? FocusWorkspace(string nameOrIndex) =>
            nameOrIndex is "demo" or "2" ? new AutomationFocusResult("ws-1", "demo", "s1", "p1") : null;

        public bool WriteToPane(string paneId, string text)
        {
            if (!Panes.Contains(paneId))
                return false;
            Writes.Add((paneId, text));
            Log.Add("write:" + text);
            return true;
        }
    }

    private static (AutomationCommandHandler Handler, FakeHost Host) NewHandler()
    {
        var host = new FakeHost();
        // A folder that doesn't exist: only the built-in presets, never %LOCALAPPDATA%\cmux\layouts.
        var store = new LayoutPresetStore(Path.Combine(Path.GetTempPath(), "cmux-automation-" + Guid.NewGuid().ToString("N")));
        var handler = new AutomationCommandHandler(host, store, d =>
        {
            host.Log.Add($"delay:{d.TotalMilliseconds}");
            return Task.CompletedTask;
        });
        return (handler, host);
    }

    private static JsonElement Run(AutomationCommandHandler handler, string command, Dictionary<string, string> args) =>
        JsonDocument.Parse(handler.HandleAsync(command, args).GetAwaiter().GetResult()).RootElement;

    [Fact]
    public void Handles_KnowsTheAutomationCommandsOnly()
    {
        AutomationCommandHandler.Handles("PALETTE.RUN").Should().BeTrue();
        AutomationCommandHandler.Handles("PANE.SEND").Should().BeTrue();
        AutomationCommandHandler.Handles("WORKSPACE.CREATE").Should().BeTrue();
        AutomationCommandHandler.Handles("NOTIFY").Should().BeFalse();
        AutomationCommandHandler.Handles("PANE.WRITE").Should().BeFalse();
    }

    [Fact]
    public void PaletteRun_UniquePrefix_RunsAndReportsTheTitle()
    {
        var (handler, host) = NewHandler();
        var reply = Run(handler, "PALETTE.RUN", new() { ["title"] = "agent dash" });
        reply.GetProperty("ok").GetBoolean().Should().BeTrue();
        reply.GetProperty("ran").GetString().Should().Be("Agent dashboard");
        host.Ran.Should().Equal("Agent dashboard");
    }

    [Fact]
    public void PaletteRun_Ambiguous_RunsNothingAndListsCandidates()
    {
        var (handler, host) = NewHandler();
        var reply = Run(handler, "PALETTE.RUN", new() { ["title"] = "Toggle" });
        reply.GetProperty("ok").GetBoolean().Should().BeFalse();
        reply.GetProperty("error").GetString().Should().Contain("Ambiguous");
        reply.GetProperty("candidates").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo("Toggle away from cmux", "Toggle Agent Chat");
        host.Ran.Should().BeEmpty();
    }

    [Fact]
    public void PaletteRun_MissingTitle_IsAnError()
    {
        var (handler, host) = NewHandler();
        Run(handler, "PALETTE.RUN", []).GetProperty("ok").GetBoolean().Should().BeFalse();
        host.Ran.Should().BeEmpty();
    }

    [Fact]
    public void PaletteList_ReturnsEveryTitle()
    {
        var (handler, _) = NewHandler();
        var reply = Run(handler, "PALETTE.LIST", []);
        reply.GetProperty("commands").EnumerateArray().Select(e => e.GetProperty("title").GetString())
            .Should().Equal(Titles);
    }

    [Fact]
    public void WorkspaceCreate_WithPreset_PassesThePresetAndReturnsPaneIds()
    {
        var (handler, host) = NewHandler();
        var reply = Run(handler, "WORKSPACE.CREATE", new() { ["name"] = "demo", ["preset"] = "3 claude AGENTS" });
        reply.GetProperty("ok").GetBoolean().Should().BeTrue();
        reply.GetProperty("id").GetString().Should().Be("ws-1");
        reply.GetProperty("name").GetString().Should().Be("demo");
        reply.GetProperty("preset").GetString().Should().Be(LayoutPresetStore.ThreeClaudeAgents);
        reply.GetProperty("paneIds").EnumerateArray().Select(e => e.GetString()).Should().Equal("pane-1", "pane-2", "pane-3");
        host.Created!.Value.Preset!.Name.Should().Be(LayoutPresetStore.ThreeClaudeAgents);
        host.Created!.Value.Name.Should().Be("demo");
    }

    [Fact]
    public void WorkspaceCreate_UnknownPreset_CreatesNothingAndListsPresets()
    {
        var (handler, host) = NewHandler();
        var reply = Run(handler, "WORKSPACE.CREATE", new() { ["preset"] = "nope" });
        reply.GetProperty("ok").GetBoolean().Should().BeFalse();
        reply.GetProperty("candidates").EnumerateArray().Select(e => e.GetString())
            .Should().Contain(LayoutPresetStore.Grid2x2);
        host.Created.Should().BeNull();
    }

    [Fact]
    public void WorkspaceCreate_WithoutPreset_CreatesAPlainWorkspace()
    {
        var (handler, host) = NewHandler();
        var reply = Run(handler, "WORKSPACE.CREATE", new() { ["name"] = "plain" });
        reply.GetProperty("ok").GetBoolean().Should().BeTrue();
        host.Created!.Value.Preset.Should().BeNull();
        reply.GetProperty("paneIds").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public void SearchAll_PassesTheQueryOnOneLine()
    {
        var (handler, host) = NewHandler();
        Run(handler, "SEARCHALL.OPEN", new() { ["query"] = "redis\ncache" }).GetProperty("ok").GetBoolean().Should().BeTrue();
        host.SearchQuery.Should().Be("redis cache");
    }

    [Fact]
    public void Focus_Pane_FocusesIt()
    {
        var (handler, _) = NewHandler();
        var reply = Run(handler, "FOCUS", new() { ["paneId"] = "p2" });
        reply.GetProperty("ok").GetBoolean().Should().BeTrue();
        reply.GetProperty("paneId").GetString().Should().Be("p2");
    }

    [Fact]
    public void Focus_UnknownPane_IsAnError()
    {
        var (handler, _) = NewHandler();
        Run(handler, "FOCUS", new() { ["paneId"] = "nope" }).GetProperty("error").GetString().Should().Contain("nope");
    }

    [Fact]
    public void Focus_Workspace_ByNameOrIndex()
    {
        var (handler, _) = NewHandler();
        Run(handler, "FOCUS", new() { ["workspace"] = "2" }).GetProperty("workspaceName").GetString().Should().Be("demo");
        Run(handler, "FOCUS", new() { ["workspace"] = "other" }).GetProperty("ok").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void Focus_NoTarget_IsAnError()
    {
        var (handler, _) = NewHandler();
        Run(handler, "FOCUS", []).GetProperty("ok").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void Send_TextAndEnter_EnterIsASeparateWriteAfterTheDelay()
    {
        var (handler, host) = NewHandler();
        var reply = Run(handler, "PANE.SEND", new() { ["paneId"] = "p1", ["text"] = "yes", ["enter"] = "true" });
        reply.GetProperty("ok").GetBoolean().Should().BeTrue();
        host.Log.Should().Equal("write:yes", $"delay:{AutomationCommandHandler.DefaultEnterDelay.TotalMilliseconds}", "write:\r");
    }

    [Fact]
    public void Send_StripsControlCharactersAndNewlines()
    {
        var (handler, host) = NewHandler();
        Run(handler, "PANE.SEND", new() { ["paneId"] = "p1", ["text"] = "rm\u001b[2J -x\r\nnext\u0003" });
        host.Writes.Should().ContainSingle().Which.Text.Should().Be("rm[2J -x next");
    }

    [Fact]
    public void Send_EnterOnly_PressesEnterWithoutDelay()
    {
        var (handler, host) = NewHandler();
        Run(handler, "PANE.SEND", new() { ["paneId"] = "p1", ["enter"] = "true" }).GetProperty("ok").GetBoolean().Should().BeTrue();
        host.Log.Should().Equal("write:\r");
    }

    [Fact]
    public void Send_NothingToSend_IsAnError()
    {
        var (handler, host) = NewHandler();
        Run(handler, "PANE.SEND", new() { ["paneId"] = "p1", ["text"] = "\u001b\u0007" }).GetProperty("ok").GetBoolean().Should().BeFalse();
        host.Writes.Should().BeEmpty();
    }

    [Fact]
    public void Send_UnknownPane_IsAnError()
    {
        var (handler, _) = NewHandler();
        Run(handler, "PANE.SEND", new() { ["paneId"] = "zz", ["text"] = "hi" }).GetProperty("error").GetString().Should().Contain("zz");
    }

    [Fact]
    public void Send_LongText_IsCapped()
    {
        AutomationCommandHandler.SanitizeSendText(new string('a', 10_000)).Length.Should().Be(AutomationCommandHandler.MaxSendLength);
    }

    // ── Demo kit presets (demo/layouts) ─────────────────────────

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Cmux.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Cmux.sln not found above the test output folder.");
    }

    [Theory]
    [InlineData("cmux-demo.json", "cmux demo", 3)]
    [InlineData("cmux-demo-2.json", "cmux demo 2", 2)]
    public void DemoLayouts_AreValidPresetsWithRunOnOpenStartupCommands(string file, string name, int panes)
    {
        // {repo} sits inside JSON strings, so the recorder substitutes after parsing; here a JSON-escaped path.
        var json = File.ReadAllText(Path.Combine(RepoRoot(), "demo", "layouts", file)).Replace("{repo}", @"C:\\src\\cmux");
        var preset = LayoutPresetStore.Parse(json, out var error);
        error.Should().BeNull();
        preset!.Name.Should().Be(name);
        preset.PaneCount.Should().Be(panes);
        preset.AllPanes.Should().OnlyContain(p => p.RunOnOpen && p.StartupCommand!.Contains(@"C:\src\cmux\demo\"));
    }

    // ── CLI argument builders ───────────────────────────────────

    [Fact]
    public void Cli_WorkspaceCreate_NameAndPreset()
    {
        var req = CliProgram.BuildWorkspaceCreateRequest(["--name", "demo", "--preset", "cmux demo"]);
        req.Command.Should().Be("WORKSPACE.CREATE");
        req.Args.Should().Equal(new Dictionary<string, string> { ["name"] = "demo", ["preset"] = "cmux demo" });
    }

    [Fact]
    public void Cli_WorkspaceCreate_NoArgs_SendsNoName()
    {
        CliProgram.BuildWorkspaceCreateRequest([]).Args.Should().BeEmpty();
    }

    [Fact]
    public void Cli_PaletteList()
    {
        CliProgram.BuildPaletteRequest(["list"], out var error)!.Command.Should().Be("PALETTE.LIST");
        error.Should().BeNull();
    }

    [Fact]
    public void Cli_PaletteRun_JoinsUnquotedWords()
    {
        var req = CliProgram.BuildPaletteRequest(["run", "Agent", "dashboard"], out _)!;
        req.Command.Should().Be("PALETTE.RUN");
        req.Args["title"].Should().Be("Agent dashboard");
    }

    [Theory]
    [InlineData]
    [InlineData("run")]
    [InlineData("explode")]
    public void Cli_Palette_BadArgs_AreUsageErrors(params string[] args)
    {
        CliProgram.BuildPaletteRequest(args, out var error).Should().BeNull();
        error.Should().StartWith("Usage");
    }

    [Fact]
    public void Cli_SearchAll_PositionalQuery()
    {
        var req = CliProgram.BuildSearchAllRequest(["redis", "cache"]);
        req.Command.Should().Be("SEARCHALL.OPEN");
        req.Args["query"].Should().Be("redis cache");
    }

    [Fact]
    public void Cli_Focus_PaneOrWorkspace()
    {
        CliProgram.BuildFocusRequest(["--pane", "abc"], out _)!.Args.Should().Equal(new Dictionary<string, string> { ["paneId"] = "abc" });
        CliProgram.BuildFocusRequest(["--workspace", "2"], out _)!.Args.Should().Equal(new Dictionary<string, string> { ["workspace"] = "2" });
    }

    [Theory]
    [InlineData]
    [InlineData("--pane", "a", "--workspace", "b")]
    [InlineData("--pane")]
    public void Cli_Focus_NeedsExactlyOneTarget(params string[] args)
    {
        CliProgram.BuildFocusRequest(args, out var error).Should().BeNull();
        error.Should().StartWith("Usage");
    }

    [Fact]
    public void Cli_Send_TextAndEnter()
    {
        var req = CliProgram.BuildSendRequest(["--pane", "p1", "--text", "npm install redis", "--enter"], out _)!;
        req.Command.Should().Be("PANE.SEND");
        req.Args.Should().Equal(new Dictionary<string, string> { ["paneId"] = "p1", ["text"] = "npm install redis", ["enter"] = "true" });
    }

    [Fact]
    public void Cli_Send_EnterOnly()
    {
        var req = CliProgram.BuildSendRequest(["--pane", "p1", "--enter"], out _)!;
        req.Args["text"].Should().BeEmpty();
        req.Args["enter"].Should().Be("true");
    }

    [Theory]
    [InlineData("--text", "hi")]
    [InlineData("--pane", "p1")]
    public void Cli_Send_MissingPaneOrText_IsAUsageError(params string[] args)
    {
        CliProgram.BuildSendRequest(args, out var error).Should().BeNull();
        error.Should().StartWith("Usage");
    }

    [Fact]
    public void Cli_PaneList_WorkspaceNameIndexOrId()
    {
        CliProgram.BuildPaneRequest(["list", "--workspace", "cmux demo"], out _)!.Args
            .Should().Equal(new Dictionary<string, string> { ["workspaceName"] = "cmux demo" });
        CliProgram.BuildPaneRequest(["list", "--workspace", "2"], out _)!.Args
            .Should().Equal(new Dictionary<string, string> { ["workspaceIndex"] = "2" });
        CliProgram.BuildPaneRequest(["list", "--workspace-id", "ws-9"], out _)!.Args
            .Should().Equal(new Dictionary<string, string> { ["workspaceId"] = "ws-9" });
        CliProgram.BuildPaneRequest(["bogus"], out var error).Should().BeNull();
        error.Should().StartWith("Usage");
    }

    [Theory]
    [InlineData("{\"ok\":false,\"error\":\"x\"}", true)]
    [InlineData("{\"error\":\"x\"}", true)]
    [InlineData("{\"ok\":true,\"ran\":\"x\"}", false)]
    [InlineData("[1,2]", false)]
    [InlineData("not json", false)]
    public void Cli_IsErrorReply(string reply, bool expected) => CliProgram.IsErrorReply(reply).Should().Be(expected);
}
