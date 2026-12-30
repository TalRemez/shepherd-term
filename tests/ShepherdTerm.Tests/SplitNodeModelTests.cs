using ShepherdTerm.Core.Models;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

public class SplitNodeModelTests
{
    /// <summary>Computes each leaf's (width, height) fraction of the root rectangle.</summary>
    private static Dictionary<string, (double W, double H)> LeafAreas(SplitNode root)
    {
        var result = new Dictionary<string, (double, double)>();
        void Walk(SplitNode n, double w, double h)
        {
            if (n.IsLeaf)
            {
                result[n.PaneId!] = (w, h);
                return;
            }
            if (n.Direction == SplitDirection.Vertical)
            {
                Walk(n.First!, w * n.SplitRatio, h);
                Walk(n.Second!, w * (1 - n.SplitRatio), h);
            }
            else
            {
                Walk(n.First!, w, h * n.SplitRatio);
                Walk(n.Second!, w, h * (1 - n.SplitRatio));
            }
        }
        Walk(root, 1.0, 1.0);
        return result;
    }

    private static void AssertTreeInvariants(SplitNode node)
    {
        if (node.IsLeaf)
        {
            node.PaneId.Should().NotBeNullOrEmpty("leaves must carry a pane id");
            node.First.Should().BeNull();
            node.Second.Should().BeNull();
            return;
        }
        node.PaneId.Should().BeNull("containers must not carry a pane id");
        node.First.Should().NotBeNull();
        node.Second.Should().NotBeNull();
        node.SplitRatio.Should().BeInRange(0.0, 1.0);
        AssertTreeInvariants(node.First!);
        AssertTreeInvariants(node.Second!);
    }

    [Fact]
    public void CreateLeaf_WithExplicitPaneId_UsesIt()
    {
        var leaf = SplitNode.CreateLeaf("pane-1");
        leaf.PaneId.Should().Be("pane-1");
        leaf.IsLeaf.Should().BeTrue();
    }

    [Fact]
    public void CreateLeaf_GeneratesUniqueIds()
    {
        var a = SplitNode.CreateLeaf();
        var b = SplitNode.CreateLeaf();
        a.PaneId.Should().NotBe(b.PaneId);
        a.Id.Should().NotBe(b.Id);
    }

    [Fact]
    public void Split_PreservesOriginalPaneIdOnFirstChild()
    {
        var root = SplitNode.CreateLeaf("orig");
        var created = root.Split(SplitDirection.Horizontal);

        root.First!.PaneId.Should().Be("orig");
        root.Second.Should().BeSameAs(created);
        created.PaneId.Should().NotBe("orig");
        root.Direction.Should().Be(SplitDirection.Horizontal);
        root.PaneId.Should().BeNull();
        AssertTreeInvariants(root);
    }

    [Fact]
    public void Split_ResetsRatioToHalf()
    {
        var root = SplitNode.CreateLeaf("a");
        root.SplitRatio = 0.8;
        root.Split(SplitDirection.Vertical);
        root.SplitRatio.Should().Be(0.5);
    }

    [Fact]
    public void Split_KeepsContainerNodeId()
    {
        var root = SplitNode.CreateLeaf("a");
        var id = root.Id;
        root.Split(SplitDirection.Vertical);
        root.Id.Should().Be(id);
        root.First!.Id.Should().NotBe(id);
    }

    [Fact]
    public void RepeatedSplits_ProduceDistinctPaneIds()
    {
        var root = SplitNode.CreateLeaf("a");
        var b = root.Split(SplitDirection.Vertical);
        var bId = b.PaneId; // b turns into a container when split in place
        var c = b.Split(SplitDirection.Horizontal);
        var d = root.FindNode("a")!.Split(SplitDirection.Horizontal);

        b.IsLeaf.Should().BeFalse();
        b.PaneId.Should().BeNull();
        var ids = root.GetLeaves().Select(l => l.PaneId).ToList();
        ids.Should().HaveCount(4).And.OnlyHaveUniqueItems();
        ids.Should().Contain(new[] { "a", bId, c.PaneId, d.PaneId });
        AssertTreeInvariants(root);
    }

    [Fact]
    public void GetLeaves_InOrderTraversal_LeftToRight()
    {
        var root = SplitNode.CreateLeaf("a");
        var b = root.Split(SplitDirection.Vertical);         // a | b
        root.FindNode("a")!.Split(SplitDirection.Horizontal); // (a / a2) | b
        var a2 = root.First!.Second!.PaneId;

        root.GetLeaves().Select(l => l.PaneId).Should().Equal("a", a2, b.PaneId);
    }

    [Fact]
    public void GetLeaves_ContainerWithNullChildren_YieldsNothing()
    {
        var broken = new SplitNode { IsLeaf = false };
        broken.GetLeaves().Should().BeEmpty();
    }

    [Fact]
    public void FindNode_UnknownPane_ReturnsNull()
    {
        var root = SplitNode.CreateGrid();
        root.FindNode("nope").Should().BeNull();
    }

    [Fact]
    public void FindParent_ReturnsDirectContainer()
    {
        var root = SplitNode.CreateGrid();
        var leaf = root.Second!.First!;
        root.FindParent(leaf.Id).Should().BeSameAs(root.Second);
        root.FindParent(root.First!.Id).Should().BeSameAs(root);
    }

    [Fact]
    public void FindParent_OfRoot_ReturnsNull()
    {
        var root = SplitNode.CreateGrid();
        root.FindParent(root.Id).Should().BeNull();
    }

    [Fact]
    public void Remove_RootLeaf_ReturnsFalse()
    {
        var root = SplitNode.CreateLeaf("only");
        root.Remove("only").Should().BeFalse();
        root.IsLeaf.Should().BeTrue();
        root.PaneId.Should().Be("only");
    }

    [Fact]
    public void Remove_UnknownPane_ReturnsFalseAndLeavesTreeIntact()
    {
        var root = SplitNode.CreateGrid();
        var before = root.GetLeaves().Select(l => l.PaneId).ToList();
        root.Remove("nope").Should().BeFalse();
        root.GetLeaves().Select(l => l.PaneId).Should().Equal(before);
    }

    [Fact]
    public void Remove_FirstChild_SurvivorSecondTakesOver()
    {
        var root = SplitNode.CreateLeaf("a");
        var b = root.Split(SplitDirection.Vertical);
        root.Remove("a").Should().BeTrue();
        root.IsLeaf.Should().BeTrue();
        root.PaneId.Should().Be(b.PaneId);
        root.First.Should().BeNull();
        root.Second.Should().BeNull();
    }

    [Fact]
    public void Remove_SurvivorIsContainer_HoistsSubtreeWithItsRatioAndDirection()
    {
        var root = SplitNode.CreateLeaf("a");
        var b = root.Split(SplitDirection.Vertical);
        var bId = b.PaneId;
        var c = b.Split(SplitDirection.Horizontal);
        root.Second!.SplitRatio = 0.3;

        root.Remove("a").Should().BeTrue();

        root.IsLeaf.Should().BeFalse();
        root.Direction.Should().Be(SplitDirection.Horizontal);
        root.SplitRatio.Should().Be(0.3);
        root.GetLeaves().Select(l => l.PaneId).Should().Equal(bId, c.PaneId);
        AssertTreeInvariants(root);
    }

    [Fact]
    public void Remove_DeepLeaf_CollapsesOnlyItsParent()
    {
        var root = SplitNode.CreateGrid();
        var leaves = root.GetLeaves().Select(l => l.PaneId!).ToList();
        root.Remove(leaves[3]).Should().BeTrue();

        root.GetLeaves().Select(l => l.PaneId).Should().Equal(leaves[0], leaves[1], leaves[2]);
        root.Second!.IsLeaf.Should().BeTrue();
        root.First!.IsLeaf.Should().BeFalse();
        AssertTreeInvariants(root);
    }

    [Fact]
    public void Remove_AllButOne_EndsAsSingleLeaf()
    {
        var root = SplitNode.CreateColumns(5);
        var ids = root.GetLeaves().Select(l => l.PaneId!).ToList();
        foreach (var id in ids.Skip(1))
            root.Remove(id).Should().BeTrue();

        root.IsLeaf.Should().BeTrue();
        root.PaneId.Should().Be(ids[0]);
    }

    [Fact]
    public void GetPreviousLeaf_WrapsToLast()
    {
        var root = SplitNode.CreateColumns(3);
        var ids = root.GetLeaves().Select(l => l.PaneId!).ToList();
        root.GetPreviousLeaf(ids[0])!.PaneId.Should().Be(ids[2]);
        root.GetPreviousLeaf(ids[2])!.PaneId.Should().Be(ids[1]);
    }

    [Fact]
    public void GetNextLeaf_UnknownPane_ReturnsFirst()
    {
        var root = SplitNode.CreateColumns(3);
        root.GetNextLeaf("nope")!.PaneId.Should().Be(root.GetLeaves().First().PaneId);
    }

    [Fact]
    public void GetNextLeaf_SingleLeaf_ReturnsItself()
    {
        var root = SplitNode.CreateLeaf("x");
        root.GetNextLeaf("x").Should().BeSameAs(root);
        root.GetPreviousLeaf("x").Should().BeSameAs(root);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    public void CreateColumns_ProducesRequestedPaneCount(int count, int expected)
    {
        var root = SplitNode.CreateColumns(count);
        root.GetLeaves().Should().HaveCount(expected);
        AssertTreeInvariants(root);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void CreateColumns_PanesHaveEqualWidth(int count)
    {
        var areas = LeafAreas(SplitNode.CreateColumns(count));
        foreach (var (w, h) in areas.Values)
        {
            w.Should().BeApproximately(1.0 / count, 1e-9);
            h.Should().Be(1.0);
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void CreateRows_PanesHaveEqualHeight(int count)
    {
        var root = SplitNode.CreateRows(count);
        root.Direction.Should().Be(SplitDirection.Horizontal);
        foreach (var (w, h) in LeafAreas(root).Values)
        {
            h.Should().BeApproximately(1.0 / count, 1e-9);
            w.Should().Be(1.0);
        }
    }

    [Fact]
    public void CreateGrid_FourEqualQuadrants()
    {
        var areas = LeafAreas(SplitNode.CreateGrid());
        areas.Should().HaveCount(4);
        areas.Values.Should().AllSatisfy(a => (a.W * a.H).Should().BeApproximately(0.25, 1e-9));
    }

    [Fact]
    public void CreateMainStack_MainPaneIs60Percent_StackEqual()
    {
        var root = SplitNode.CreateMainStack(3);
        var ids = root.GetLeaves().Select(l => l.PaneId!).ToList();
        ids.Should().HaveCount(4);
        var areas = LeafAreas(root);
        areas[ids[0]].W.Should().BeApproximately(0.6, 1e-9);
        foreach (var id in ids.Skip(1))
            areas[id].H.Should().BeApproximately(1.0 / 3, 1e-9);
    }

    [Fact]
    public void Equalize_TwoPanes_SetsHalf()
    {
        var root = SplitNode.CreateLeaf("a");
        root.Split(SplitDirection.Vertical);
        root.SplitRatio = 0.85;
        root.Equalize();
        root.SplitRatio.Should().Be(0.5);
    }

    [Fact]
    public void Equalize_ThreeColumns_GivesEqualWidths()
    {
        // Regression: Equalize blindly sets every ratio to 0.5, so 3 columns become 25%/25%/50% instead of thirds.
        var root = SplitNode.CreateColumns(3);
        root.SplitRatio = 0.9;
        root.Equalize();
        foreach (var (w, _) in LeafAreas(root).Values)
            w.Should().BeApproximately(1.0 / 3, 1e-9);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(7)]
    public void Equalize_NRows_GivesEqualHeights(int n)
    {
        var root = SplitNode.CreateRows(n);
        foreach (var node in AllContainers(root)) node.SplitRatio = 0.8;
        root.Equalize();
        foreach (var (w, h) in LeafAreas(root).Values)
        {
            h.Should().BeApproximately(1.0 / n, 1e-9);
            w.Should().Be(1.0);
        }
    }

    [Fact]
    public void Equalize_RepeatedSplitsOfLastPane_GivesEqualWidths()
    {
        // a | (b | (c | d)) — built by splitting the newest pane each time.
        var root = SplitNode.CreateLeaf("a");
        var b = root.Split(SplitDirection.Vertical);
        var c = root.FindNode(b.PaneId!)!.Split(SplitDirection.Vertical);
        root.FindNode(c.PaneId!)!.Split(SplitDirection.Vertical);

        root.Equalize();

        var areas = LeafAreas(root);
        areas.Should().HaveCount(4);
        foreach (var (w, _) in areas.Values)
            w.Should().BeApproximately(0.25, 1e-9);
    }

    [Fact]
    public void Equalize_Grid_StaysHalfAndHalf()
    {
        var root = SplitNode.CreateGrid();
        root.SplitRatio = 0.2;
        root.First!.SplitRatio = 0.7;
        root.Equalize();
        foreach (var (w, h) in LeafAreas(root).Values)
        {
            w.Should().BeApproximately(0.5, 1e-9);
            h.Should().BeApproximately(0.5, 1e-9);
        }
    }

    [Fact]
    public void Equalize_MixedDirections_CountsOnlySameDirectionPanes()
    {
        // Vertical root: left leaf | right horizontal stack of 3. Two columns => 0.5; stack rows => thirds.
        var root = SplitNode.CreateMainStack(3);
        root.Equalize();
        root.SplitRatio.Should().BeApproximately(0.5, 1e-9);
        var areas = LeafAreas(root).Values.ToList();
        areas.Count(a => Math.Abs(a.H - 1.0 / 3) < 1e-9).Should().Be(3);
    }

    [Fact]
    public void Equalize_KeepsTreeInvariantsAndRatiosInOpenUnitInterval()
    {
        var root = SplitNode.CreateColumns(5);
        root.Equalize();
        AssertTreeInvariants(root);
        foreach (var node in AllContainers(root))
            node.SplitRatio.Should().BeGreaterThan(0).And.BeLessThan(1);
    }

    private static IEnumerable<SplitNode> AllContainers(SplitNode node)
    {
        if (node.IsLeaf) yield break;
        yield return node;
        foreach (var c in AllContainers(node.First!)) yield return c;
        foreach (var c in AllContainers(node.Second!)) yield return c;
    }

    [Fact]
    public void ResizePane_FirstChildGrowsWithPositiveDelta()
    {
        var root = SplitNode.CreateLeaf("a");
        var b = root.Split(SplitDirection.Vertical);
        root.ResizePane("a", 0.1).Should().BeTrue();
        root.SplitRatio.Should().BeApproximately(0.6, 1e-9);
        root.ResizePane(b.PaneId!, 0.1).Should().BeTrue();
        root.SplitRatio.Should().BeApproximately(0.5, 1e-9);
    }

    [Fact]
    public void ResizePane_ClampsToBounds()
    {
        var root = SplitNode.CreateLeaf("a");
        root.Split(SplitDirection.Vertical);
        root.ResizePane("a", 5).Should().BeTrue();
        root.SplitRatio.Should().Be(0.9);
        root.ResizePane("a", -5).Should().BeTrue();
        root.SplitRatio.Should().Be(0.1);
    }

    [Fact]
    public void ResizePane_NestedPane_AdjustsNearestAncestorOnly()
    {
        var root = SplitNode.CreateGrid();
        var target = root.Second!.Second!.PaneId!;
        root.ResizePane(target, 0.2).Should().BeTrue();
        root.SplitRatio.Should().Be(0.5);
        root.First!.SplitRatio.Should().Be(0.5);
        root.Second!.SplitRatio.Should().BeApproximately(0.3, 1e-9);
    }

    [Fact]
    public void ResizePane_UnknownPane_ReturnsFalse()
    {
        var root = SplitNode.CreateGrid();
        root.ResizePane("nope", 0.1).Should().BeFalse();
        SplitNode.CreateLeaf("x").ResizePane("x", 0.1).Should().BeFalse();
    }

    [Fact]
    public void SwapPanes_ExchangesPositions()
    {
        var root = SplitNode.CreateColumns(3);
        var ids = root.GetLeaves().Select(l => l.PaneId!).ToList();
        root.SwapPanes(ids[0], ids[2]).Should().BeTrue();
        root.GetLeaves().Select(l => l.PaneId).Should().Equal(ids[2], ids[1], ids[0]);
    }

    [Fact]
    public void SwapPanes_UnknownPane_ReturnsFalse()
    {
        var root = SplitNode.CreateColumns(2);
        var id = root.GetLeaves().First().PaneId!;
        root.SwapPanes(id, "nope").Should().BeFalse();
        root.GetLeaves().First().PaneId.Should().Be(id);
    }

    [Fact]
    public void SwapPanes_SamePane_IsNoOp()
    {
        var root = SplitNode.CreateColumns(2);
        var ids = root.GetLeaves().Select(l => l.PaneId!).ToList();
        root.SwapPanes(ids[0], ids[0]).Should().BeTrue();
        root.GetLeaves().Select(l => l.PaneId).Should().Equal(ids);
    }
}
