using System.Diagnostics;
using System.Text;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

// Pins scroll semantics now that the screen is stored as row arrays that scrolling rotates
// (and hands to / takes back from the scrollback) instead of copying cells.

namespace ShepherdTerm.Tests;

public class TerminalBufferRowScrollTests
{
    private const string Csi = Vt.CSI;

    private static TerminalSession Numbered(int cols, int rows)
    {
        var s = Vt.New(cols, rows);
        s.Out(string.Join("\r\n", Enumerable.Range(0, rows).Select(i => "r" + i)));
        return s;
    }

    private static string[] Lines(TerminalSession s) =>
        Enumerable.Range(0, s.Buffer.Rows).Select(s.Line).ToArray();

    private static string ScrollbackLine(TerminalBuffer b, int i) => Vt.ScrollbackText(b, i).TrimEnd();

    [Fact]
    public void LineFeed_AtBottomOfInnerRegion_ScrollsOnlyTheRegion_NothingToScrollback()
    {
        var s = Numbered(10, 6);
        s.Out(Csi + "2;5r" + Csi + "5;1H" + "\n" + "new");

        Lines(s).Should().Equal("r0", "r2", "r3", "r4", "new", "r5");
        s.Buffer.ScrollbackCount.Should().Be(0);
        s.Buffer.LinesEvicted.Should().Be(0);
    }

    [Fact]
    public void ScrollUpAndDown_InRegion_MoveRowsAndBlankTheFreedOnes()
    {
        var s = Numbered(10, 6);
        s.Out(Csi + "2;5r" + Csi + "2S");
        Lines(s).Should().Equal("r0", "r3", "r4", "", "", "r5");

        s.Out(Csi + "3T");
        Lines(s).Should().Equal("r0", "", "", "", "r3", "r5");
        s.Buffer.ScrollbackCount.Should().Be(0);
    }

    [Fact]
    public void InsertAndDeleteLines_InRegion_ShiftOnlyBelowCursorWithinRegion()
    {
        var s = Numbered(10, 7);
        s.Out(Csi + "2;6r" + Csi + "3;1H" + Csi + "2L");
        Lines(s).Should().Equal("r0", "r1", "", "", "r2", "r3", "r6");

        s.Out(Csi + "3M");
        Lines(s).Should().Equal("r0", "r1", "r3", "", "", "", "r6");
        s.Buffer.ScrollbackCount.Should().Be(0);
    }

    [Fact]
    public void ScrollUp_RegionAtTopOfMainScreen_SendsLinesToScrollback_KeepsRowsBelow()
    {
        var s = Numbered(10, 6);
        s.Out(Csi + "1;4r" + Csi + "2S");

        Lines(s).Should().Equal("r2", "r3", "", "", "r4", "r5");
        s.Buffer.ScrollbackCount.Should().Be(2);
        ScrollbackLine(s.Buffer, 0).Should().Be("r0");
        ScrollbackLine(s.Buffer, 1).Should().Be("r1");
    }

    [Fact]
    public void ScrolledInRows_UseCurrentBackground_AndAreIndependentRows()
    {
        var s = Numbered(6, 3);
        s.Out(Csi + "44m" + "\r\n" + "\r\n" + Csi + "0m");

        for (int c = 0; c < 6; c++)
            s.Buffer.CellAt(2, c).Attribute.Background.Should().Be(TerminalColor.FromIndex(4));

        // Writing one scrolled-in row must not show up in another (no shared row arrays).
        s.Out(Csi + "2;1H" + "XY");
        s.Line(1).Should().Be("XY");
        s.Line(2).Should().Be("");
    }

    [Fact]
    public void ManyLineFeeds_ScrollbackCapped_EvictionCountAndAbsoluteNumbersExact()
    {
        var b = new TerminalBuffer(12, 30, maxScrollback: 100);
        for (int i = 0; i < 1000; i++)
        {
            if (i > 0) b.NewLine();
            b.WriteString("line " + i);
        }

        // 1000 lines on 30 rows: 970 scrolled off, the oldest 870 of them evicted.
        b.ScrollbackCount.Should().Be(100);
        b.LinesEvicted.Should().Be(870);
        for (int i = 0; i < 100; i++)
            ScrollbackLine(b, i).Should().Be("line " + (b.LinesEvicted + i));
        b.GetLineText(0).TrimEnd().Should().Be("line " + (b.LinesEvicted + b.ScrollbackCount));
        b.GetLineText(29).TrimEnd().Should().Be("line 999");
    }

    [Fact]
    public void RecycledScrollbackRows_DoNotAliasScreenOrHistory()
    {
        var b = new TerminalBuffer(8, 3, maxScrollback: 4);
        for (int i = 0; i < 50; i++)
        {
            if (i > 0) b.NewLine();
            b.WriteString("L" + i);
        }

        b.ScrollbackCount.Should().Be(4);
        var history = Enumerable.Range(0, 4).Select(i => ScrollbackLine(b, i)).ToArray();
        history.Should().Equal("L43", "L44", "L45", "L46");

        // Overwrite the whole screen: the history must not change.
        b.MoveCursorTo(0, 0);
        for (int r = 0; r < 3; r++)
        {
            b.MoveCursorTo(r, 0);
            b.WriteString("########");
        }
        Enumerable.Range(0, 4).Select(i => ScrollbackLine(b, i)).Should().Equal(history);

        // And scrolling one more line drops L43, keeps the rest, and blanks the new bottom row.
        b.MoveCursorTo(2, 0);
        b.LineFeed();
        Enumerable.Range(0, 4).Select(i => ScrollbackLine(b, i)).Should().Equal("L44", "L45", "L46", "########");
        b.GetLineText(2).TrimEnd().Should().BeEmpty();
        b.LinesEvicted.Should().Be(47 - 4 + 1);
    }

    [Fact]
    public void AlternateScreen_ScrollingNeverTouchesScrollbackOrEvictions()
    {
        var s = Numbered(10, 4);
        s.Out("\r\n\r\n"); // two lines into the scrollback
        long evicted = s.Buffer.LinesEvicted;
        int scrollback = s.Buffer.ScrollbackCount;

        s.Out(Csi + "?1049h" + string.Concat(Enumerable.Range(0, 50).Select(i => "alt" + i + "\r\n")));
        s.Buffer.ScrollbackCount.Should().Be(0);

        s.Out(Csi + "?1049l");
        s.Buffer.ScrollbackCount.Should().Be(scrollback);
        s.Buffer.LinesEvicted.Should().Be(evicted);
        ScrollbackLine(s.Buffer, 0).Should().Be("r0");
        s.Line(0).Should().Be("r2");
    }

    [Fact]
    public void Resize_ShrinkRows_PushesTopRowsToScrollback_ThenScrollingStillWorks()
    {
        var s = Numbered(10, 6);
        s.Resize(10, 3);

        s.Buffer.ScrollbackCount.Should().Be(3);
        ScrollbackLine(s.Buffer, 2).Should().Be("r2");
        Lines(s).Should().Equal("r3", "r4", "r5");

        s.Out("\r\nx");
        Lines(s).Should().Equal("r4", "r5", "x");
        ScrollbackLine(s.Buffer, 3).Should().Be("r3");
    }

    [Fact]
    public void ScrollUp_MoreLinesThanRegion_ClearsRegionOnly()
    {
        var s = Numbered(10, 5);
        s.Out(Csi + "2;4r" + Csi + "99S");
        Lines(s).Should().Equal("r0", "", "", "", "r4");
    }
}

public class TerminalSessionSlicedParseTests
{
    private static byte[] ManyLines(int n, int width = 40)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < n; i++)
            sb.Append("\u001b[3").Append(i % 8).Append('m').Append(i.ToString().PadRight(width, '.')).Append("\u001b[0m\r\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    [Fact]
    public void LargeChunk_ParsedInSlices_SameResultAsSmallChunks()
    {
        var data = ManyLines(3000);
        data.Length.Should().BeGreaterThan(64 * 1024);

        var whole = Vt.New(80, 24);
        whole.Out(data);
        var small = Vt.New(80, 24);
        small.FeedChunked(data, 7);

        whole.Buffer.CopyText().Lines.Should().Equal(small.Buffer.CopyText().Lines);
        whole.Buffer.LinesEvicted.Should().Be(small.Buffer.LinesEvicted);
        whole.Buffer.CursorRow.Should().Be(small.Buffer.CursorRow);
        whole.Buffer.CursorCol.Should().Be(small.Buffer.CursorCol);
    }

    [Fact]
    public void EventsFromALargeChunk_RaisedOnceEachAfterTheParse_InOrder()
    {
        var s = Vt.New(80, 24);
        var titles = new List<string>();
        s.TitleChanged += t =>
        {
            Monitor.IsEntered(s.SyncRoot).Should().BeFalse("events are raised outside the lock");
            titles.Add(t);
        };

        var sb = new StringBuilder();
        for (int i = 0; i < 40; i++)
            sb.Append("\u001b]0;t").Append(i).Append('\u0007').Append(new string('x', 3000)).Append("\r\n");
        s.Out(sb.ToString());

        titles.Should().Equal(Enumerable.Range(0, 40).Select(i => "t" + i));
    }

    [Fact]
    public void ProcessReadChunk_RawOutputBeforeParse_OutputReceivedAfter()
    {
        var s = Vt.New(20, 4);
        string? atRaw = null, atOutput = null;
        s.RawOutputReceived += _ => atRaw = s.Line(0);
        s.OutputReceived += () => atOutput = s.Line(0);

        s.ProcessReadChunk(Encoding.UTF8.GetBytes("hello"));

        atRaw.Should().Be("");
        atOutput.Should().Be("hello");
    }
}

/// <summary>Wall-clock tests of the lock hand-off while output streams.</summary>
[Collection("RealTimeTimers")]
public class TerminalSessionLockFairnessTests
{
    [Fact]
    public void LockForRead_WhileStreamingBigChunks_ReaderGetsInQuickly()
    {
        using var s = Vt.New(200, 50);
        var chunk = new StringBuilder();
        for (int i = 0; chunk.Length < 64 * 1024; i++)
            chunk.Append("\u001b[3").Append(i % 8).Append("mline ").Append(i).Append(" with some text\u001b[0m\r\n");
        var bytes = Encoding.UTF8.GetBytes(chunk.ToString());

        using var stop = new CancellationTokenSource();
        var feeder = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
                s.FeedOutput(bytes);
        }) { IsBackground = true };
        feeder.Start();
        Thread.Sleep(100);

        var waits = new List<double>();
        for (int i = 0; i < 20; i++)
        {
            var sw = Stopwatch.StartNew();
            using (s.LockForRead())
                waits.Add(sw.Elapsed.TotalMilliseconds);
            Thread.Sleep(5);
        }
        stop.Cancel();
        feeder.Join();

        waits.Sort();
        // Generous bound for loaded machines: whole-chunk holds took 100+ ms before slicing.
        waits[waits.Count / 2].Should().BeLessThan(30);
    }

    [Fact]
    public void CreateBufferSnapshot_WhileStreaming_NeverSeesAHalfParsedChunk()
    {
        const int cols = 20, rows = 5;
        using var s = Vt.New(cols, rows);

        // Each 64 KB chunk paints the rows with one letter, top to bottom, spread over the whole
        // chunk (each row repainted many times). Between chunks the screen shows one letter;
        // inside a chunk, rows already painted show the new letter and the others the old one.
        byte[] Chunk(char letter)
        {
            var sb = new StringBuilder();
            var row = new string(letter, cols);
            for (int r = 0; r < rows; r++)
            {
                var paint = "\u001b[" + (r + 1) + ";1H" + row;
                for (int i = 0; i < 64 * 1024 / rows / paint.Length; i++)
                    sb.Append(paint);
            }
            return Encoding.ASCII.GetBytes(sb.ToString());
        }
        var chunks = "ABCDEFGH".Select(Chunk).ToArray();

        using var stop = new CancellationTokenSource();
        var feeder = new Thread(() =>
        {
            for (int i = 0; !stop.IsCancellationRequested; i++)
                s.FeedOutput(chunks[i % chunks.Length]);
        }) { IsBackground = true };
        feeder.Start();
        Thread.Sleep(50);

        try
        {
            for (int i = 0; i < 30; i++)
            {
                var snap = s.CreateBufferSnapshot(0);
                snap.ScreenLines.Distinct().Should().HaveCount(1, "a snapshot is taken between chunks");
                Thread.Sleep(3);
            }
        }
        finally
        {
            stop.Cancel();
            feeder.Join();
        }
    }
}
