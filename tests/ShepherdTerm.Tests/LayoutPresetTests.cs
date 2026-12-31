using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services.Layouts;
using ShepherdTerm.Core.Services.Resume;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>Layout presets: capture, store (temp folder only), recreate, startup command typing rules.</summary>
public class LayoutPresetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sterm-layouts-" + Guid.NewGuid().ToString("N"));
    private LayoutPresetStore Store => new(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Left pane | (top / bottom) with uneven ratios, names, cwd, shells and an agent.</summary>
    private static Workspace SampleWorkspace(out Surface surface, out string left, out string top, out string bottom)
    {
        var root = SplitNode.CreateLeaf();
        left = root.PaneId!;
        var right = root.Split(SplitDirection.Vertical);
        root.SplitRatio = 0.3;
        top = right.PaneId!;
        bottom = right.Split(SplitDirection.Horizontal).PaneId!;
        right.SplitRatio = 0.7;

        surface = new Surface { Name = "Main", RootSplitNode = root, FocusedPaneId = bottom };
        surface.PaneCustomNames[left] = "agent";
        var ws = new Workspace { Name = "proj" };
        ws.Surfaces.Add(surface);
        ws.Surfaces.Add(new Surface { Name = "Logs" });
        ws.SelectedSurface = surface;
        return ws;
    }

    private static LayoutPreset CaptureSample(out string left, out string top, out string bottom)
    {
        var ws = SampleWorkspace(out _, out left, out top, out bottom);
        string l = left, t = top, b = bottom;
        return LayoutPresetBuilder.Capture(ws, "My layout", (_, paneId) =>
            paneId == l ? new PaneCaptureInfo(@"C:\src\proj", null, "claude")
            : paneId == t ? new PaneCaptureInfo(@"C:\src\proj\web", "pwsh.exe", null)
            : paneId == b ? new PaneCaptureInfo(null, null, "codex")
            : new PaneCaptureInfo(null, null, null));
    }

    [Fact]
    public void Capture_RecordsTreeRatiosNamesDirectoriesShellsAndDetectedAgents()
    {
        var preset = CaptureSample(out _, out _, out _);

        preset.Name.Should().Be("My layout");
        preset.Surfaces.Should().HaveCount(2);
        var root = preset.Surfaces[0].Root!;
        root.Direction.Should().Be("Vertical");
        root.Ratio.Should().Be(0.3);
        root.Second!.Direction.Should().Be("Horizontal");
        root.Second.Ratio.Should().Be(0.7);
        preset.Surfaces[0].FocusedPaneIndex.Should().Be(2);

        var panes = preset.Surfaces[0].Root!.Leaves().Select(l => l.Pane!).ToList();
        panes[0].Name.Should().Be("agent");
        panes[0].WorkingDirectory.Should().Be(@"C:\src\proj");
        panes[0].StartupCommand.Should().Be("claude", "the detected agent is the default startup command");
        panes[0].RunOnOpen.Should().BeFalse("commands are pre-typed unless the user ticks run on open");
        panes[1].Shell.Should().Be("pwsh.exe");
        panes[1].StartupCommand.Should().BeNull();
        panes[2].StartupCommand.Should().Be("codex");
    }

    [Fact]
    public void SaveAndLoad_RoundTripsThePreset()
    {
        var preset = CaptureSample(out _, out _, out _);
        preset.Surfaces[0].Root!.Leaves().First().Pane!.RunOnOpen = true;

        Store.Save(preset);
        var loaded = Store.LoadUserPresets().Single();

        File.Exists(Path.Combine(_dir, "My layout.json")).Should().BeTrue();
        loaded.Name.Should().Be("My layout");
        loaded.Surfaces.Select(s => s.Name).Should().Equal("Main", "Logs");
        loaded.Surfaces[0].Root!.Ratio.Should().Be(0.3);
        loaded.Surfaces[0].Root!.Second!.Ratio.Should().Be(0.7);
        var first = loaded.Surfaces[0].Root!.Leaves().First().Pane!;
        first.StartupCommand.Should().Be("claude");
        first.RunOnOpen.Should().BeTrue();
        first.WorkingDirectory.Should().Be(@"C:\src\proj");
        loaded.PaneCount.Should().Be(4);
    }

    [Fact]
    public void Instantiate_RecreatesSplitsRatiosAndPaneSettings_WithFreshPaneIds()
    {
        var preset = CaptureSample(out var oldLeft, out _, out _);

        var ws = LayoutPresetBuilder.Instantiate(preset, "proj 2", out var startups);

        ws.Name.Should().Be("proj 2");
        ws.Surfaces.Should().HaveCount(2);
        ws.SelectedSurface.Should().BeSameAs(ws.Surfaces[0]);
        var surface = ws.Surfaces[0];
        var root = surface.RootSplitNode;
        root.IsLeaf.Should().BeFalse();
        root.Direction.Should().Be(SplitDirection.Vertical);
        root.SplitRatio.Should().Be(0.3);
        root.Second!.Direction.Should().Be(SplitDirection.Horizontal);
        root.Second.SplitRatio.Should().Be(0.7);

        var leaves = root.GetLeaves().Select(l => l.PaneId!).ToList();
        leaves.Should().HaveCount(3).And.NotContain(oldLeft, "panes get new ids");
        surface.FocusedPaneId.Should().Be(leaves[2]);
        surface.PaneCustomNames[leaves[0]].Should().Be("agent");
        surface.PaneSnapshots[leaves[0]].WorkingDirectory.Should().Be(@"C:\src\proj");
        surface.PaneSnapshots[leaves[1]].Shell.Should().Be("pwsh.exe");
        surface.PaneSnapshots.Should().NotContainKey(leaves[2], "no cwd or shell: the defaults apply");

        startups.Should().HaveCount(2);
        startups[0].Should().Be(new PendingStartupCommand(surface.Id, leaves[0], "claude", false));
        startups[1].Command.Should().Be("codex");
    }

    [Fact]
    public void Instantiate_SanitizesStartupCommands()
    {
        var preset = new LayoutPreset
        {
            Name = "x",
            Surfaces = [new LayoutPresetSurface { Root = LayoutPresetNode.Leaf(new LayoutPresetPane { StartupCommand = "claude\u001b[2J\r\n--resume\u0003" }) }],
        };

        LayoutPresetBuilder.Instantiate(preset, "x", out var startups);

        startups.Single().Command.Should().Be("claude[2J --resume", "control characters are stripped and newlines become spaces");
    }

    [Fact]
    public void BuiltIns_ThreeClaudeAgentsAndGrid()
    {
        var builtIns = LayoutPresetStore.BuiltIns();

        var claude = builtIns.Single(p => p.Name == LayoutPresetStore.ThreeClaudeAgents);
        claude.IsBuiltIn.Should().BeTrue();
        claude.AllPanes.Should().HaveCount(3).And.OnlyContain(p => p.StartupCommand == "claude" && !p.RunOnOpen);
        var ws = LayoutPresetBuilder.Instantiate(claude, "agents", out var startups);
        var root = ws.Surfaces[0].RootSplitNode;
        root.GetLeaves().Should().HaveCount(3);
        root.Direction.Should().Be(SplitDirection.Vertical);
        root.SplitRatio.Should().BeApproximately(2.0 / 3, 1e-9, "three equal columns");
        root.First!.Direction.Should().Be(SplitDirection.Vertical);
        root.First.SplitRatio.Should().Be(0.5);
        startups.Should().HaveCount(3).And.OnlyContain(s => s.Command == "claude" && !s.RunOnOpen);

        var grid = builtIns.Single(p => p.Name == LayoutPresetStore.Grid2x2);
        var gridWs = LayoutPresetBuilder.Instantiate(grid, "grid", out var none);
        gridWs.Surfaces[0].RootSplitNode.GetLeaves().Should().HaveCount(4);
        none.Should().BeEmpty();

        foreach (var p in builtIns)
            LayoutPresetStore.Validate(p, out _).Should().BeTrue();
    }

    [Fact]
    public void All_ListsUserPresetsThenBuiltIns_AndUserPresetsShadowBuiltIns()
    {
        Store.Save(new LayoutPreset { Name = LayoutPresetStore.Grid2x2, Surfaces = [new LayoutPresetSurface { Root = LayoutPresetNode.Leaf(new LayoutPresetPane()) }] });
        Store.Save(new LayoutPreset { Name = "Mine", Surfaces = [new LayoutPresetSurface { Root = LayoutPresetNode.Leaf(new LayoutPresetPane()) }] });

        var all = Store.All();

        all.Select(p => p.Name).Should().Equal(LayoutPresetStore.Grid2x2, "Mine", LayoutPresetStore.ThreeClaudeAgents);
        all[0].IsBuiltIn.Should().BeFalse();
        Store.Find("mine")!.Name.Should().Be("Mine", "lookup ignores case");
    }

    [Fact]
    public void Save_IsAtomic_NoTempFilesLeftAndExistingFileReplaced()
    {
        var preset = new LayoutPreset { Name = "Atomic", Surfaces = [new LayoutPresetSurface { Root = LayoutPresetNode.Leaf(new LayoutPresetPane { StartupCommand = "v1" }) }] };
        Store.Save(preset);
        preset.Surfaces[0].Root!.Pane!.StartupCommand = "v2";
        Store.Save(preset);

        Directory.GetFiles(_dir).Select(Path.GetFileName).Should().Equal("Atomic.json");
        Store.Find("Atomic")!.AllPanes.Single().StartupCommand.Should().Be("v2");
    }

    [Fact]
    [Trait("OS", "Windows")]
    public void Save_WhileTargetIsLockedForReading_FailsWithoutCorruptingIt()
    {
        if (!OperatingSystem.IsWindows()) return; // mandatory file locks (FileShare) are Windows semantics
        var preset = new LayoutPreset { Name = "Locked", Surfaces = [new LayoutPresetSurface { Root = LayoutPresetNode.Leaf(new LayoutPresetPane { StartupCommand = "v1" }) }] };
        Store.Save(preset);
        var path = Path.Combine(_dir, "Locked.json");
        var before = File.ReadAllText(path);

        preset.Surfaces[0].Root!.Pane!.StartupCommand = "v2";
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Store.Invoking(s => s.Save(preset)).Should().Throw<Exception>().Where(e => e is IOException || e is UnauthorizedAccessException);

        File.ReadAllText(path).Should().Be(before, "the old file is intact");
        Directory.GetFiles(_dir).Should().HaveCount(1, "the temp file is cleaned up");
    }

    [Fact]
    public void InvalidFiles_AreSkippedAndReported_NotDeleted()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "broken.json"), "{ not json");
        File.WriteAllText(Path.Combine(_dir, "empty.json"), "null");
        File.WriteAllText(Path.Combine(_dir, "nosurf.json"), """{"name":"x","surfaces":[]}""");
        File.WriteAllText(Path.Combine(_dir, "badsplit.json"), """{"name":"y","surfaces":[{"root":{"direction":"Vertical","first":{"pane":{}}}}]}""");
        File.WriteAllText(Path.Combine(_dir, "baddir.json"), """{"name":"z","surfaces":[{"root":{"direction":"Diagonal","first":{"pane":{}},"second":{"pane":{}}}}]}""");
        File.WriteAllText(Path.Combine(_dir, "future.json"), """{"version":99,"name":"f","surfaces":[{"root":{"pane":{}}}]}""");
        File.WriteAllText(Path.Combine(_dir, "good.json"), """{"name":"Good","surfaces":[{"root":{"direction":"Horizontal","ratio":5,"first":{"pane":{}},"second":{"pane":{}}}}]}""");

        var store = Store;
        var presets = store.LoadUserPresets();

        presets.Select(p => p.Name).Should().Equal("Good");
        presets[0].Surfaces[0].Root!.Ratio.Should().Be(SplitNode.MaxSplitRatio, "out-of-range ratios are clamped");
        store.LastErrors.Should().HaveCount(6);
        store.LastErrors.Should().Contain(e => e.StartsWith("broken.json: invalid JSON"));
        Directory.GetFiles(_dir).Should().HaveCount(7, "invalid files are left for the user to fix");
    }

    [Fact]
    public void Save_RejectsInvalidPresets()
    {
        Store.Invoking(s => s.Save(new LayoutPreset { Name = " ", Surfaces = [] })).Should().Throw<ArgumentException>();
        var tooMany = new LayoutPresetNode { Pane = new LayoutPresetPane() };
        for (int i = 0; i < LayoutPresetStore.MaxPanes; i++)
            tooMany = LayoutPresetNode.Split(SplitDirection.Vertical, 0.5, tooMany, LayoutPresetNode.Leaf(new LayoutPresetPane()));
        LayoutPresetStore.Validate(new LayoutPreset { Name = "x", Surfaces = [new LayoutPresetSurface { Root = tooMany }] }, out var error).Should().BeFalse();
        error.Should().NotBeNull();
    }

    [Fact]
    public void RenameAndDelete_WorkOnUserPresets()
    {
        Store.Save(new LayoutPreset { Name = "Old", Surfaces = [new LayoutPresetSurface { Root = LayoutPresetNode.Leaf(new LayoutPresetPane()) }] });

        Store.Rename("Old", "New").Should().BeTrue();
        Store.LoadUserPresets().Select(p => p.Name).Should().Equal("New");
        File.Exists(Path.Combine(_dir, "Old.json")).Should().BeFalse();

        Store.Delete("New").Should().BeTrue();
        Store.LoadUserPresets().Should().BeEmpty();
        Store.Delete("New").Should().BeFalse();
        Store.Rename(LayoutPresetStore.ThreeClaudeAgents, "x").Should().BeFalse("built-ins aren't files");
    }

    [Theory]
    [InlineData("a/b:c", "a_b_c")]
    [InlineData("CON", "_CON")]
    [InlineData("...", "layout")]
    public void SafeFileName_ProducesValidNames(string name, string expected) =>
        LayoutPresetStore.SafeFileName(name).Should().Be(expected);

    [Fact]
    public void DefaultDirectory_IsLayoutsUnderDataHome() =>
        LayoutPresetStore.DefaultDirectory.Should().Be(Path.Combine(ShepherdTerm.Core.Config.ShepherdPaths.Home, "layouts"));
}

/// <summary>Startup commands: pre-typed after the prompt, Enter only for "run on open".</summary>
public class LayoutStartupTyperTests
{
    private sealed class FakePane : IStartupPane
    {
        public string PaneId => "p";
        public long PromptCount { get; set; }
        public bool HasOutput { get; set; }
        public List<string> Writes { get; } = [];
        public event Action? OutputReceived;
        public void Type(string text) => Writes.Add(text);
        public void PressEnter() => Writes.Add("<enter>");
        public bool ShowNotice(string text) => true;
        public void Output() => OutputReceived?.Invoke();
    }

    private static ResumeTimings Fast(Func<long> now) => new()
    {
        SilenceFallback = TimeSpan.FromMilliseconds(50),
        SettleQuiet = TimeSpan.FromMilliseconds(10),
        SettleMax = TimeSpan.FromMilliseconds(50),
        MaxWait = TimeSpan.FromSeconds(5),
        Poll = TimeSpan.FromMilliseconds(5),
        NowMs = now,
    };

    private static ResumeTimings RealFast() => Fast(static () => Environment.TickCount64);

    [Fact]
    public async Task WithoutRunOnOpen_TypesTheCommandButNoEnter()
    {
        var pane = new FakePane { HasOutput = true, PromptCount = 1 };

        var outcome = await LayoutStartupTyper.RunAsync(pane, "claude", runOnOpen: false, RealFast(), TimeSpan.FromMilliseconds(1));

        outcome.Should().Be(StartupTypeOutcome.PreTyped);
        pane.Writes.Should().Equal("claude");
    }

    [Fact]
    public async Task WithRunOnOpen_TypesThenPressesEnterSeparately()
    {
        var pane = new FakePane { HasOutput = true, PromptCount = 1 };

        var outcome = await LayoutStartupTyper.RunAsync(pane, "claude --model x", runOnOpen: true, RealFast(), TimeSpan.FromMilliseconds(1));

        outcome.Should().Be(StartupTypeOutcome.Ran);
        pane.Writes.Should().Equal("claude --model x", "<enter>");
    }

    [Fact]
    public async Task Command_IsSanitized_SoItCannotSmuggleEnterOrEscapes()
    {
        var pane = new FakePane { HasOutput = true, PromptCount = 1 };

        await LayoutStartupTyper.RunAsync(pane, "echo hi\r\nrm -rf x\u001b[A", runOnOpen: false, RealFast(), TimeSpan.Zero);

        pane.Writes.Should().Equal("echo hi rm -rf x[A");
    }

    [Fact]
    public async Task EmptyCommand_TypesNothing()
    {
        var pane = new FakePane { HasOutput = true };

        (await LayoutStartupTyper.RunAsync(pane, " \r\n ", runOnOpen: true, RealFast(), TimeSpan.Zero))
            .Should().Be(StartupTypeOutcome.NothingToType);
        pane.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task WaitsForTheShellsFirstOutputBeforeTyping()
    {
        long now = 0;
        var pane = new FakePane();
        var run = LayoutStartupTyper.RunAsync(pane, "claude", runOnOpen: false, Fast(() => Interlocked.Read(ref now)), TimeSpan.Zero);

        // Lots of (virtual) silence before the shell says anything: still nothing typed.
        Interlocked.Add(ref now, 1000);
        await Task.Delay(50);
        pane.Writes.Should().BeEmpty("silence before the shell started doesn't mean it's ready");

        pane.HasOutput = true;
        pane.PromptCount = 1;
        pane.Output();
        for (int i = 0; i < 100 && !run.IsCompleted; i++)
        {
            Interlocked.Add(ref now, 20);
            await Task.Delay(5);
        }

        (await run.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(StartupTypeOutcome.PreTyped);
        pane.Writes.Should().Equal("claude");
    }

    [Fact]
    public async Task ShellThatNeverStarts_TypesNothing()
    {
        long now = 0;
        var pane = new FakePane();
        var run = LayoutStartupTyper.RunAsync(pane, "claude", runOnOpen: true, Fast(() => Interlocked.Read(ref now)), TimeSpan.Zero);

        Interlocked.Add(ref now, 10_000);
        (await run.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(StartupTypeOutcome.ShellNotReady);
        pane.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancelled_TypesNothing()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var pane = new FakePane();

        (await LayoutStartupTyper.RunAsync(pane, "claude", runOnOpen: true, RealFast(), TimeSpan.Zero, cts.Token))
            .Should().Be(StartupTypeOutcome.Cancelled);
        pane.Writes.Should().BeEmpty();
    }
}
