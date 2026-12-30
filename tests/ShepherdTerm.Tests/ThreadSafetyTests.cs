using System.Collections.Concurrent;
using System.Text;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// The output thread mutates TerminalBuffer while the UI thread renders it. Readers take
/// TerminalSession.SyncRoot (directly or via CopyViewport) and must always see a consistent buffer.
/// </summary>
public class ThreadSafetyTests
{
    private static string RandomVt(Random rng)
    {
        var sb = new StringBuilder();
        int ops = rng.Next(1, 12);
        for (int i = 0; i < ops; i++)
        {
            switch (rng.Next(16))
            {
                case 0: sb.Append("hello world ").Append(rng.Next(100000)); break;
                case 1: sb.Append("\r\n"); break;
                case 2: sb.Append(Vt.CSI).Append(rng.Next(1, 6)).Append('S'); break;
                case 3: sb.Append(Vt.CSI).Append(rng.Next(1, 6)).Append('T'); break;
                case 4: sb.Append(Vt.CSI).Append(rng.Next(2) == 0 ? "?1049h" : "?1049l"); break;
                case 5: sb.Append(Vt.CSI).Append(rng.Next(4)).Append('J'); break;
                case 6: sb.Append(Vt.CSI).Append(rng.Next(3)).Append('K'); break;
                case 7: sb.Append(Vt.CSI).Append(rng.Next(1, 40)).Append(';').Append(rng.Next(1, 130)).Append('H'); break;
                case 8: sb.Append(Vt.CSI).Append(rng.Next(1, 5)).Append(rng.Next(2) == 0 ? 'L' : 'M'); break;
                case 9: sb.Append(Vt.CSI).Append(rng.Next(1, 8)).Append(rng.Next(2) == 0 ? '@' : 'P'); break;
                case 10: sb.Append(Vt.CSI).Append(rng.Next(1, 10)).Append(';').Append(rng.Next(5, 40)).Append('r'); break;
                case 11: sb.Append(Vt.CSI).Append(30 + rng.Next(8)).Append(';').Append(100 + rng.Next(8)).Append("m\u4e2d\u6587\U0001F600e\u0301"); break;
                case 12: sb.Append(Vt.CSI).Append("38;5;").Append(rng.Next(256)).Append(";48;2;1;2;3mX").Append(Vt.CSI).Append('m'); break;
                case 13: sb.Append(Vt.ESC).Append("]0;title ").Append(rng.Next(100)).Append(Vt.BEL); break;
                case 14: sb.Append(new string('x', rng.Next(1, 300))); break;
                default: sb.Append(Vt.CSI).Append(rng.Next(1, 200)).Append('b').Append(Vt.ESC).Append('M').Append('\a'); break;
            }
        }
        return sb.ToString();
    }

    [Fact]
    public void ConcurrentOutputResizeAndViewportCopies_AreConsistent()
    {
        var session = new TerminalSession("stress", 80, 24);
        var errors = new ConcurrentQueue<string>();
        using var done = new CancellationTokenSource();
        long copies = 0, fed = 0;

        var feeder = new Thread(() =>
        {
            var rng = new Random(1234);
            try
            {
                for (int i = 0; i < 6000; i++)
                {
                    session.FeedOutput(Encoding.UTF8.GetBytes(RandomVt(rng)));
                    fed++;
                }
            }
            catch (Exception ex) { errors.Enqueue("feeder: " + ex); }
            finally { done.Cancel(); }
        });

        var resizer = new Thread(() =>
        {
            var rng = new Random(99);
            try
            {
                while (!done.IsCancellationRequested)
                {
                    session.Resize(rng.Next(1, 140), rng.Next(1, 50));
                    Thread.Sleep(1);
                }
            }
            catch (Exception ex) { errors.Enqueue("resizer: " + ex); }
        });

        var reader = new Thread(() =>
        {
            var rng = new Random(7);
            var view = new TerminalViewport();
            try
            {
                while (!done.IsCancellationRequested)
                {
                    int viewRows = rng.Next(1, 50), viewCols = rng.Next(1, 140);
                    int offset = -rng.Next(0, 200);
                    session.CopyViewport(view, offset, viewRows, viewCols);
                    copies++;

                    if (view.ViewRows != viewRows || view.ViewCols != viewCols)
                        errors.Enqueue($"viewport size {view.ViewRows}x{view.ViewCols} != {viewRows}x{viewCols}");
                    if (view.ScrollOffset > 0 || view.ScrollOffset < -view.ScrollbackCount)
                        errors.Enqueue($"scroll offset {view.ScrollOffset} outside [-{view.ScrollbackCount}, 0]");
                    if (view.CursorRow < 0 || view.CursorRow >= view.BufferRows || view.CursorCol < 0 || view.CursorCol >= view.BufferCols)
                        errors.Enqueue($"cursor {view.CursorRow},{view.CursorCol} outside {view.BufferRows}x{view.BufferCols}");
                    for (int r = 0; r < view.ViewRows; r++)
                    {
                        if (view.Lines[r].Length < view.ViewCols)
                            errors.Enqueue($"row {r} has {view.Lines[r].Length} cells < {view.ViewCols}");
                    }

                    // Direct reads under the lock: every row matches Cols at that moment.
                    lock (session.SyncRoot)
                    {
                        var buffer = session.Buffer;
                        int rows = buffer.Rows, cols = buffer.Cols;
                        for (int r = 0; r < rows; r++)
                        {
                            int len = buffer.GetLine(r).Length;
                            if (len != cols)
                                errors.Enqueue($"torn read: row {r} has {len} cells, Cols={cols}");
                        }
                        _ = buffer.GetLineText(rng.Next(rows));
                        if (buffer.ScrollbackCount > 0)
                            _ = buffer.GetScrollbackLine(rng.Next(buffer.ScrollbackCount));
                    }

                    if (copies % 50 == 0)
                    {
                        _ = session.Buffer.ExportPlainText(200);
                        _ = session.CreateBufferSnapshot(200);
                    }
                }
            }
            catch (Exception ex) { errors.Enqueue("reader: " + ex); }
        });

        feeder.Start();
        resizer.Start();
        reader.Start();

        feeder.Join(TimeSpan.FromSeconds(120)).Should().BeTrue("feeder must not deadlock");
        resizer.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
        reader.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();

        errors.Take(10).Should().BeEmpty();
        fed.Should().Be(6000);
        copies.Should().BeGreaterThan(0);
    }

    [Fact]
    public void CopyViewport_ScrolledBack_ReturnsHistoryRowsPaddedToViewWidth()
    {
        var s = Vt.New(10, 3);
        s.Out("a1\r\na2\r\na3\r\na4\r\na5");
        var view = new TerminalViewport();

        s.CopyViewport(view, 0, 3, 12);
        Text(view, 0).Should().Be("a3");
        Text(view, 2).Should().Be("a5");
        view.Lines[0][11].Character.Should().Be(' ');
        view.CursorRow.Should().Be(2);

        s.CopyViewport(view, -2, 3, 10);
        view.ScrollOffset.Should().Be(-2);
        Text(view, 0).Should().Be("a1");
        Text(view, 2).Should().Be("a3");

        s.CopyViewport(view, -100, 3, 10);
        view.ScrollOffset.Should().Be(-2, "offset is clamped to the available scrollback");
    }

    private static string Text(TerminalViewport view, int row) =>
        new string(Enumerable.Range(0, view.ViewCols).Select(c => view.CellAt(row, c).Character).ToArray()).TrimEnd();

    [Fact]
    public void ParserEvents_AreRaisedOutsideTheLock()
    {
        var s = Vt.New();
        var held = new List<string>();
        void Check(string name)
        {
            if (Monitor.IsEntered(s.SyncRoot))
                held.Add(name);
        }

        s.TitleChanged += _ => Check("TitleChanged");
        s.WorkingDirectoryChanged += _ => Check("WorkingDirectoryChanged");
        s.BellReceived += () => Check("BellReceived");
        s.NotificationReceived += (_, _, _) => Check("NotificationReceived");
        s.ShellPromptMarker += (_, _) => Check("ShellPromptMarker");
        s.OutputReceived += () => Check("OutputReceived");
        s.Redraw += () => Check("Redraw");

        int titles = 0;
        s.TitleChanged += _ => titles++;

        s.Out(Vt.ESC + "]0;hello" + Vt.BEL + "\a" + Vt.ESC + "]7;file:///C:/tmp" + Vt.BEL +
              Vt.ESC + "]9;note" + Vt.BEL + Vt.ESC + "]133;A" + Vt.BEL);
        s.Resize(30, 6);

        titles.Should().Be(1, "events are still raised synchronously, after the lock is released");
        s.Title.Should().Be("hello");
        held.Should().BeEmpty();
    }

    [Fact]
    public void EventHandler_ThatWaitsForAnotherLockReader_DoesNotDeadlock()
    {
        // Models a handler doing Dispatcher.Invoke while the UI thread is rendering (taking the lock).
        var s = Vt.New();
        bool acquired = false;
        s.TitleChanged += _ =>
        {
            var other = Task.Run(() => { lock (s.SyncRoot) { } });
            acquired = other.Wait(TimeSpan.FromSeconds(5));
        };

        s.Out(Vt.ESC + "]0;t" + Vt.BEL);
        acquired.Should().BeTrue();
    }
}
