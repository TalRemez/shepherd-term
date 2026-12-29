using System.Text.Json;
using Cmux.Core.Models;
using Cmux.Core.Services;
using Cmux.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

/// <summary>
/// SessionPersistenceService.Load/Save are hard-wired to %LOCALAPPDATA%\cmux\session.json
/// (static readonly) so they are NOT exercised here. We test BuildState / DeserializeSplitNode
/// and the JSON contract using the service's own serializer options.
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
    [Trait("Status", "KnownBug")]
    public void DeserializeSplitNode_LowercaseDirection_IsRespected()
    {
        // BUG: Enum.TryParse is case-sensitive, so a hand-edited "horizontal" silently becomes Vertical.
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = false, Direction = "horizontal",
            First = new SplitNodeState { IsLeaf = true, PaneId = "a" },
            Second = new SplitNodeState { IsLeaf = true, PaneId = "b" },
        });
        node.Direction.Should().Be(SplitDirection.Horizontal);
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void DeserializeSplitNode_NumericOutOfRangeDirection_IsRejected()
    {
        // BUG: Enum.TryParse accepts "7" and yields an undefined SplitDirection value.
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState
        {
            IsLeaf = false, Direction = "7",
            First = new SplitNodeState { IsLeaf = true, PaneId = "a" },
            Second = new SplitNodeState { IsLeaf = true, PaneId = "b" },
        });
        Enum.IsDefined(node.Direction).Should().BeTrue();
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void DeserializeSplitNode_LeafWithoutPaneId_GetsAPaneId()
    {
        // BUG: no validation — a leaf with a missing paneId is restored with PaneId == null.
        var node = SessionPersistenceService.DeserializeSplitNode(new SplitNodeState { IsLeaf = true, PaneId = null });
        node.PaneId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void DeserializeSplitNode_ContainerMissingChild_CollapsesToSurvivor()
    {
        // BUG: a container with one null child is restored as-is (non-leaf with Second == null), breaking tree invariants.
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
    [Trait("Status", "KnownBug")]
    public void DeserializeSplitNode_OutOfRangeRatio_IsClamped()
    {
        // BUG: SplitRatio is copied verbatim; 1.7 / -0.2 from a corrupt file produce negative pane sizes.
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
}
