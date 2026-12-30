using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

public class ScrollbackBufferModelTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(1, 1)]
    [InlineData(100, 100)]
    public void Constructor_ClampsCapacityToAtLeastOne(int requested, int expected)
    {
        new ScrollbackBuffer<int>(requested).Capacity.Should().Be(expected);
    }

    [Fact]
    public void NewBuffer_IsEmpty()
    {
        var buf = new ScrollbackBuffer<string>(4);
        buf.Count.Should().Be(0);
        buf.ToList().Should().BeEmpty();
    }

    [Fact]
    public void Add_BelowCapacity_PreservesOrder()
    {
        var buf = new ScrollbackBuffer<int>(5);
        buf.AddRange(new[] { 1, 2, 3 });
        buf.Count.Should().Be(3);
        buf[0].Should().Be(1);
        buf[2].Should().Be(3);
        buf.ToList().Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Add_AtCapacity_OverwritesOldest()
    {
        var buf = new ScrollbackBuffer<int>(3);
        buf.AddRange(new[] { 1, 2, 3, 4, 5 });
        buf.Count.Should().Be(3);
        buf.ToList().Should().Equal(3, 4, 5);
        buf[0].Should().Be(3);
        buf[2].Should().Be(5);
    }

    [Fact]
    public void Add_ManyWraps_IndexingStaysConsistentWithToList()
    {
        var buf = new ScrollbackBuffer<int>(7);
        for (int i = 0; i < 1000; i++)
            buf.Add(i);

        var list = buf.ToList();
        list.Should().Equal(Enumerable.Range(993, 7));
        for (int i = 0; i < buf.Count; i++)
            buf[i].Should().Be(list[i]);
    }

    [Fact]
    public void CapacityOne_KeepsOnlyLatest()
    {
        var buf = new ScrollbackBuffer<string>(1);
        buf.Add("a");
        buf.Add("b");
        buf.Count.Should().Be(1);
        buf[0].Should().Be("b");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(100)]
    public void Indexer_OutOfRange_Throws(int index)
    {
        var buf = new ScrollbackBuffer<int>(5);
        buf.AddRange(new[] { 1, 2, 3 });
        var act = () => buf[index];
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Indexer_OnFullWrappedBuffer_IndexEqualCountThrows()
    {
        var buf = new ScrollbackBuffer<int>(3);
        buf.AddRange(new[] { 1, 2, 3, 4 });
        var act = () => buf[3];
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Clear_ResetsCountAndAllowsReuse()
    {
        var buf = new ScrollbackBuffer<int>(3);
        buf.AddRange(new[] { 1, 2, 3, 4 });
        buf.Clear();
        buf.Count.Should().Be(0);
        buf.Capacity.Should().Be(3);
        buf.ToList().Should().BeEmpty();

        buf.Add(9);
        buf[0].Should().Be(9);
        buf.ToList().Should().Equal(9);
    }

    [Fact]
    public void Clear_ReleasesReferences()
    {
        var buf = new ScrollbackBuffer<object>(2);
        var weak = AddAndGetWeak(buf);
        buf.Clear();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        weak.IsAlive.Should().BeFalse();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference AddAndGetWeak(ScrollbackBuffer<object> buf)
    {
        var o = new object();
        buf.Add(o);
        return new WeakReference(o);
    }

    [Fact]
    public void AddRange_Empty_IsNoOp()
    {
        var buf = new ScrollbackBuffer<int>(3);
        buf.AddRange(Array.Empty<int>());
        buf.Count.Should().Be(0);
    }

    [Fact]
    public void ToList_ReturnsIndependentCopy()
    {
        var buf = new ScrollbackBuffer<int>(3);
        buf.AddRange(new[] { 1, 2 });
        var copy = buf.ToList();
        buf.Add(3);
        copy.Should().Equal(1, 2);
    }
}
