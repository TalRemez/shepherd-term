using System.Text.Json;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// BuildState / DeserializeSplitNode / JSON contract tests, plus Load/Save round-trips through the
/// path-taking overloads against a per-test temp directory (never the real %LOCALAPPDATA%\ShepherdTerm).
/// </summary>
public class SessionPersistenceServiceTests
{
    private static JsonSerializerOptions Options =>
        Priv.GetStaticField<JsonSerializerOptions>(typeof(SessionPersistenceService), "JsonOptions");

    private static Workspace MakeWorkspace(string name, int surfaces = 1)
    {
        var ws = new Workspace { Name = name, WorkingDirectory = @"C:\src\" + name };
        for (int i = 0; i < surfaces; i++)
            ws.Surfaces.Add(new Surface { Name = $"T{i}" });
        ws.SelectedSurface = ws.Surfaces.LastOrDefault();
        return ws;
    }

    private static SessionState Build(IReadOnlyList<Workspace> workspaces, int? selected = 0) =>
        SessionPersistenceService.BuildState(workspaces, selected, 10, 20, 1200, 800, true, 300, false, true);

    private static SessionState RoundTrip(SessionState state) =>
        JsonSerializer.Deserialize<SessionState>(JsonSerializer.Serialize(state, Options), Options)!;

    [Fact]
    public void BuildState_CapturesWindowGeometry()
    {
        var state = Build([MakeWorkspace("a")]);
        state.Version.Should().Be(1);
        state.Window!.X.Should().Be(10);
        state.Window.Y.Should().Be(20);
        state.Window.Width.Should().Be(1200);
        state.Window.Height.Should().Be(800);
        state.Window.IsMaximized.Should().BeTrue();
        state.Window.SidebarWidth.Should().Be(300);
        state.Window.SidebarVisible.Should().BeFalse();
        state.Window.CompactSidebar.Should().BeTrue();
    }

    [Fact]
    public void BuildState_CapturesWorkspacesAndSelectedSurfaceIndex()
    {
        var a = MakeWorkspace("a", 3);
        var b = MakeWorkspace("b", 1);
        var state = Build([a, b], selected: 1);

        state.SelectedWorkspaceIndex.Should().Be(1);
        state.Workspaces.Select(w => w.Name).Should().Equal("a", "b");
        state.Workspaces[0].Id.Should().Be(a.Id);
        state.Workspaces[0].Surfaces.Should().HaveCount(3);
        state.Workspaces[0].SelectedSurfaceIndex.Should().Be(2);
        state.Workspaces[0].WorkingDirectory.Should().Be(@"C:\src\a");
        state.Workspaces[0].AccentColor.Should().Be(a.AccentColor);
    }

    [Fact]
    public void BuildState_NoSelectedSurface_YieldsNegativeIndex()
    {
        var ws = MakeWorkspace("a", 2);
        ws.SelectedSurface = null;
        var state = Build([ws]);
        state.Workspaces[0].SelectedSurfaceIndex.Should().Be(-1);
    }

    [Fact]
    public void BuildState_EmptyWorkspaceList()
    {
        var state = Build([], selected: null);
        state.Workspaces.Should().BeEmpty();
        state.SelectedWorkspaceIndex.Should().BeNull();
    }

    [Fact]
    public void BuildState_SerializesSplitTree()
    {
        var ws = MakeWorkspace("a");
        var surface = ws.Surfaces[0];
        surface.RootSplitNode = SplitNode.CreateMainStack(2);
        surface.RootSplitNode.SplitRatio = 0.7;

        var root = Build([ws]).Workspaces[0].Surfaces[0].RootNode!;
        root.IsLeaf.Should().BeFalse();
        root.Direction.Should().Be("Vertical");
        root.SplitRatio.Should().Be(0.7);
        root.First!.IsLeaf.Should().BeTrue();
        root.Second!.Direction.Should().Be("Horizontal");
    }

    [Fact]
    public void BuildState_DeepCopiesSnapshotsAndCustomNames()
    {
        var ws = MakeWorkspace("a");
        var surface = ws.Surfaces[0];
        var paneId = surface.RootSplitNode.PaneId!;
        surface.PaneCustomNames[paneId] = "build";
        surface.PaneSnapshots[paneId] = new PaneStateSnapshot
        {
            WorkingDirectory = @"C:\x",
            CommandHistory = ["ls"],
            BufferSnapshot = new TerminalBufferSnapshot { Cols = 80, Rows = 24, ScreenLines = ["hello"] },
        };

        var state = Build([ws]);

        surface.PaneCustomNames[paneId] = "changed";
        surface.PaneSnapshots[paneId].CommandHistory.Add("rm");
        surface.PaneSnapshots[paneId].BufferSnapshot!.ScreenLines.Add("later");

        var s = state.Workspaces[0].Surfaces[0];
        s.PaneCustomNames[paneId].Should().Be("build");
        s.PaneSnapshots[paneId].CommandHistory.Should().Equal("ls");
        s.PaneSnapshots[paneId].BufferSnapshot!.ScreenLines.Should().Equal("hello");
        s.PaneSnapshots[paneId].BufferSnapshot!.Cols.Should().Be(80);
    }

    [Fact]
    public void JsonRoundTrip_PreservesLayoutAndMetadata()
    {
        var ws = MakeWorkspace("alpha", 2);
        ws.Surfaces[0].RootSplitNode = SplitNode.CreateGrid();
        ws.Surfaces[0].RootSplitNode.First!.SplitRatio = 0.33;
        var leaves = ws.Surfaces[0].RootSplitNode.GetLeaves().Select(l => l.PaneId).ToList();
        ws.Surfaces[0].FocusedPaneId = leaves[2];

        var restored = RoundTrip(Build([ws]));

        var surf = restored.Workspaces[0].Surfaces[0];
        surf.FocusedPaneId.Should().Be(leaves[2]);
        var tree = SessionPersistenceService.DeserializeSplitNode(surf.RootNode!);
        tree.GetLeaves().Select(l => l.PaneId).Should().Equal(leaves);
        tree.First!.SplitRatio.Should().Be(0.33);
        tree.Direction.Should().Be(SplitDirection.Horizontal);
        tree.First.Direction.Should().Be(SplitDirection.Vertical);
        restored.Window!.Width.Should().Be(1200);
    }

    [Fact]
    public void Json_UsesCamelCasePropertyNames()
    {
        var json = JsonSerializer.Serialize(Build([MakeWorkspace("a")]), Options);
        json.Should().Contain("\"workspaces\"").And.Contain("\"selectedWorkspaceIndex\"")
            .And.Contain("\"rootNode\"").And.Contain("\"isLeaf\"").And.Contain("\"sidebarWidth\"");
    }

    [Fact]
    public void Json_MissingFields_UseDefaults()
    {
        var state = JsonSerializer.Deserialize<SessionState>("{\"workspaces\":[{\"name\":\"x\",\"surfaces\":[{}]}],\"window\":{}}", Options)!;
        state.Version.Should().Be(1);
        state.Workspaces[0].Surfaces[0].PaneCustomNames.Should().BeEmpty();
        state.Workspaces[0].Surfaces[0].RootNode.Should().BeNull();
        state.Window!.SidebarWidth.Should().Be(280);
        state.Window.SidebarVisible.Should().BeTrue();
    }

    [Fact]
    public void Json_UnknownFields_AreIgnored()
    {
        var state = JsonSerializer.Deserialize<SessionState>("{\"version\":2,\"futureField\":[1,2],\"workspaces\":[]}", Options)!;
        state.Version.Should().Be(2);
    }

    [Fact]
    public void Json_Malformed_Throws_SoLoadReturnsNull()
    {
        var act = () => JsonSerializer.Deserialize<SessionState>("{\"workspaces\":[", Options);
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void DeserializeSplitNode_Leaf()
    {
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState { IsLeaf = true, PaneId = "p" });
        node.IsLeaf.Should().BeTrue();
        node.PaneId.Should().Be("p");
    }

    [Fact]
    public void DeserializeSplitNode_UnknownDirection_FallsBackToVertical()
    {
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = false, Direction = "Diagonal",
            First = new SplitNodeState { IsLeaf = true, PaneId = "a" },
            Second = new SplitNodeState { IsLeaf = true, PaneId = "b" },
        });
        node.Direction.Should().Be(SplitDirection.Vertical);
    }

    [Fact]
    public void DeserializeSplitNode_LowercaseDirection_IsRespected()
    {
        // Regression: Enum.TryParse is case-sensitive, so a hand-edited "horizontal" silently becomes Vertical.
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = false, Direction = "horizontal",
            First = new SplitNodeState { IsLeaf = true, PaneId = "a" },
            Second = new SplitNodeState { IsLeaf = true, PaneId = "b" },
        });
        node.Direction.Should().Be(SplitDirection.Horizontal);
    }

    [Fact]
    public void DeserializeSplitNode_NumericOutOfRangeDirection_IsRejected()
    {
        // Regression: Enum.TryParse accepts "7" and yields an undefined SplitDirection value.
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = false, Direction = "7",
            First = new SplitNodeState { IsLeaf = true, PaneId = "a" },
            Second = new SplitNodeState { IsLeaf = true, PaneId = "b" },
        });
        Enum.IsDefined(node.Direction).Should().BeTrue();
    }

    [Fact]
    public void DeserializeSplitNode_LeafWithoutPaneId_GetsAPaneId()
    {
        // Regression: no validation — a leaf with a missing paneId is restored with PaneId == null.
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState { IsLeaf = true, PaneId = null });
        node.PaneId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void DeserializeSplitNode_ContainerMissingChild_CollapsesToSurvivor()
    {
        // Regression: a container with one null child is restored as-is (non-leaf with Second == null), breaking tree invariants.
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = false,
            First = new SplitNodeState { IsLeaf = true, PaneId = "a" },
            Second = null,
        });
        node.IsLeaf.Should().BeTrue();
        node.PaneId.Should().Be("a");
    }

    [Fact]
    public void DeserializeSplitNode_OutOfRangeRatio_IsClamped()
    {
        // Regression: SplitRatio is copied verbatim; 1.7 / -0.2 from a corrupt file produce negative pane sizes.
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = false, SplitRatio = 1.7,
            First = new SplitNodeState { IsLeaf = true, PaneId = "a" },
            Second = new SplitNodeState { IsLeaf = true, PaneId = "b" },
        });
        node.SplitRatio.Should().BeInRange(0.1, 0.9);
    }

    [Fact]
    public void Persistence_DoesNotStorePerLeafWorkingDirectory()
    {
        // Documents that SplitNodeState.WorkingDirectory is never populated by BuildState
        // (per-pane cwd lives in PaneSnapshots instead).
        var ws = MakeWorkspace("a");
        var root = Build([ws]).Workspaces[0].Surfaces[0].RootNode!;
        root.WorkingDirectory.Should().BeNull();
    }

    [Fact]
    public void DeserializeSplitNode_NegativeRatio_IsClampedToMinimum()
    {
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = false, SplitRatio = -0.2,
            First = new SplitNodeState { IsLeaf = true, PaneId = "a" },
            Second = new SplitNodeState { IsLeaf = true, PaneId = "b" },
        });
        node.SplitRatio.Should().Be(SplitNode.MinSplitRatio);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void DeserializeSplitNode_NonFiniteRatio_BecomesHalf(double ratio)
    {
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = false, SplitRatio = ratio,
            First = new SplitNodeState { IsLeaf = true, PaneId = "a" },
            Second = new SplitNodeState { IsLeaf = true, PaneId = "b" },
        });
        node.SplitRatio.Should().Be(0.5);
    }

    [Theory]
    [InlineData("VERTICAL", SplitDirection.Vertical)]
    [InlineData(" Horizontal ", SplitDirection.Horizontal)]
    [InlineData("0", SplitDirection.Vertical)]
    [InlineData("-1", SplitDirection.Vertical)]
    [InlineData("", SplitDirection.Vertical)]
    [InlineData(null, SplitDirection.Vertical)]
    [InlineData("Horizontal,Vertical", SplitDirection.Vertical)]
    public void DeserializeSplitNode_DirectionParsing(string? raw, SplitDirection expected)
    {
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = false, Direction = raw!,
            First = new SplitNodeState { IsLeaf = true, PaneId = "a" },
            Second = new SplitNodeState { IsLeaf = true, PaneId = "b" },
        });
        node.Direction.Should().Be(expected);
        Enum.IsDefined(node.Direction).Should().BeTrue();
    }

    [Fact]
    public void DeserializeSplitNode_ContainerMissingFirstChild_CollapsesToSecondSubtree()
    {
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = false,
            First = null,
            Second = new SplitNodeState
            {
                IsLeaf = false, Direction = "Horizontal", SplitRatio = 0.3,
                First = new SplitNodeState { IsLeaf = true, PaneId = "x" },
                Second = new SplitNodeState { IsLeaf = true, PaneId = "y" },
            },
        });
        node.IsLeaf.Should().BeFalse();
        node.Direction.Should().Be(SplitDirection.Horizontal);
        node.SplitRatio.Should().Be(0.3);
        node.GetLeaves().Select(l => l.PaneId).Should().Equal("x", "y");
    }

    [Fact]
    public void DeserializeSplitNode_ContainerWithNoChildren_BecomesLeafWithPaneId()
    {
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState { IsLeaf = false });
        node.IsLeaf.Should().BeTrue();
        node.PaneId.Should().NotBeNullOrEmpty();
        node.First.Should().BeNull();
        node.Second.Should().BeNull();
    }

    [Fact]
    public void DeserializeSplitNode_LeafWithStrayChildren_DropsThem()
    {
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = true, PaneId = "p",
            First = new SplitNodeState { IsLeaf = true, PaneId = "q" },
        });
        node.IsLeaf.Should().BeTrue();
        node.PaneId.Should().Be("p");
        node.First.Should().BeNull();
    }

    [Fact]
    public void DeserializeSplitNode_DeepCorruptTree_SatisfiesInvariants()
    {
        var state = new SplitNodeState
        {
            IsLeaf = false, Direction = "horizontal", SplitRatio = 5,
            First = new SplitNodeState
            {
                IsLeaf = false, Direction = "9", SplitRatio = -3,
                First = new SplitNodeState { IsLeaf = true, PaneId = "" },
                Second = new SplitNodeState { IsLeaf = false, First = new SplitNodeState { IsLeaf = true, PaneId = "k" } },
            },
            Second = new SplitNodeState { IsLeaf = true },
        };

        var root = SessionPersistenceService.DeserializeSplitNode(state);

        void Check(SplitNode n)
        {
            if (n.IsLeaf)
            {
                n.PaneId.Should().NotBeNullOrEmpty();
                n.First.Should().BeNull();
                n.Second.Should().BeNull();
                return;
            }
            n.PaneId.Should().BeNull();
            n.First.Should().NotBeNull();
            n.Second.Should().NotBeNull();
            n.SplitRatio.Should().BeInRange(SplitNode.MinSplitRatio, SplitNode.MaxSplitRatio);
            Enum.IsDefined(n.Direction).Should().BeTrue();
            Check(n.First!);
            Check(n.Second!);
        }

        Check(root);
        root.GetLeaves().Should().HaveCount(3);
        root.GetLeaves().Select(l => l.PaneId).Should().Contain("k").And.OnlyHaveUniqueItems();
    }

    // ── Load / Save through the path overloads (temp directory only) ───

    [Fact]
    public void SaveThenLoad_RoundTripsFullState()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "nested", "session.json");

        var ws = MakeWorkspace("ünïcødé 日本 😀", 2);
        ws.Surfaces[0].RootSplitNode = SplitNode.CreateMainStack(3);
        var paneId = ws.Surfaces[0].RootSplitNode.GetLeaves().First().PaneId!;
        ws.Surfaces[0].PaneCustomNames[paneId] = "ビルド";
        ws.Surfaces[0].PaneSnapshots[paneId] = new PaneStateSnapshot
        {
            WorkingDirectory = @"C:\src\données",
            CommandHistory = ["echo héllo", "git status"],
            BufferSnapshot = new TerminalBufferSnapshot { Cols = 120, Rows = 30, ScreenLines = ["┌─┐ box", "😀"] },
        };

        SessionPersistenceService.Save(Build([ws], selected: 0), path);
        File.Exists(path).Should().BeTrue();
        Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp").Should().BeEmpty();

        var loaded = SessionPersistenceService.Load(path)!;
        loaded.Should().NotBeNull();
        loaded.Workspaces.Should().ContainSingle().Which.Name.Should().Be("ünïcødé 日本 😀");
        var surf = loaded.Workspaces[0].Surfaces[0];
        surf.PaneCustomNames[paneId].Should().Be("ビルド");
        surf.PaneSnapshots[paneId].CommandHistory.Should().Equal("echo héllo", "git status");
        surf.PaneSnapshots[paneId].BufferSnapshot!.ScreenLines.Should().Equal("┌─┐ box", "😀");
        SessionPersistenceService.DeserializeSplitNode(surf.RootNode!).GetLeaves().Select(l => l.PaneId)
            .Should().Equal(ws.Surfaces[0].RootSplitNode.GetLeaves().Select(l => l.PaneId));
        loaded.Window!.Width.Should().Be(1200);
    }

    [Fact]
    public void Save_OverwritesExistingFile()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "session.json");
        SessionPersistenceService.Save(Build([MakeWorkspace("one")]), path);
        SessionPersistenceService.Save(Build([MakeWorkspace("two"), MakeWorkspace("three")]), path);
        SessionPersistenceService.Load(path)!.Workspaces.Select(w => w.Name).Should().Equal("two", "three");
    }

    [Fact]
    public void Load_MissingFile_ReturnsNull()
    {
        using var tmp = new TempDir();
        SessionPersistenceService.Load(Path.Combine(tmp.Path, "nope.json")).Should().BeNull();
    }

    [Theory]
    [InlineData("{\"workspaces\":[")]
    [InlineData("not json at all")]
    [InlineData("null")]
    [InlineData("[1,2,3]")]
    public void Load_CorruptFile_ReturnsNull_AndKeepsBackup(string content)
    {
        using var tmp = new TempDir();
        var path = tmp.File("session.json", content);

        SessionPersistenceService.Load(path).Should().BeNull();

        var backups = Directory.GetFiles(tmp.Path, "session.json.corrupt-*");
        backups.Should().ContainSingle();
        File.ReadAllText(backups[0]).Should().Be(content);
    }

    [Fact]
    public void Load_EmptyFile_ReturnsNull()
    {
        using var tmp = new TempDir();
        SessionPersistenceService.Load(tmp.File("session.json", "")).Should().BeNull();
    }

    [Fact]
    public void Load_NullCollections_AreNormalizedToEmpty()
    {
        using var tmp = new TempDir();
        var path = tmp.File("session.json",
            "{\"workspaces\":[null,{\"name\":null,\"surfaces\":null},{\"surfaces\":[null,{\"paneCustomNames\":null,\"paneSnapshots\":null}]}]}");

        var state = SessionPersistenceService.Load(path)!;
        state.Workspaces.Should().HaveCount(2);
        state.Workspaces[0].Name.Should().BeEmpty();
        state.Workspaces[0].Surfaces.Should().BeEmpty();
        var surf = state.Workspaces[1].Surfaces.Should().ContainSingle().Subject;
        surf.PaneCustomNames.Should().NotBeNull();
        surf.PaneSnapshots.Should().NotBeNull();
    }

    [Fact]
    public void Load_NullWorkspacesProperty_BecomesEmptyList()
    {
        using var tmp = new TempDir();
        SessionPersistenceService.Load(tmp.File("session.json", "{\"workspaces\":null}"))!
            .Workspaces.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void ConcurrentSaves_LeaveAValidFile()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "session.json");

        Parallel.For(0, 40, i => SessionPersistenceService.Save(Build([MakeWorkspace("w" + i)]), path));

        var loaded = SessionPersistenceService.Load(path);
        loaded.Should().NotBeNull();
        loaded!.Workspaces.Should().ContainSingle().Which.Name.Should().StartWith("w");
        Directory.GetFiles(tmp.Path, "*.tmp").Should().BeEmpty();
        Directory.GetFiles(tmp.Path, "*.corrupt-*").Should().BeEmpty();
    }

    [Fact]
    public void Save_UnwritableTarget_DoesNotThrow()
    {
        using var tmp = new TempDir();
        // The target path is an existing directory, so the final move must fail.
        var path = Path.Combine(tmp.Path, "dir-not-file");
        Directory.CreateDirectory(path);
        var act = () => SessionPersistenceService.Save(Build([MakeWorkspace("a")]), path);
        act.Should().NotThrow();
        Directory.GetFiles(tmp.Path, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void DefaultStatePath_IsSessionJsonUnderDataHome()
    {
        SessionPersistenceService.DefaultStatePath.Should().Be(Path.Combine(ShepherdTerm.Core.Config.ShepherdPaths.Home, "session.json"));
    }
}
