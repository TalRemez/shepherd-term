using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using FluentAssertions;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.Rendering;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>
/// A <see cref="TerminalView"/> in a headless window over a process-less session: writes and
/// clipboard copies are captured (never the real clipboard), the mouse is driven through
/// HandleMouseMoveAt / HandleLeftButtonDown, frames are built with BuildFrame.
/// </summary>
internal sealed class ViewHarness : IDisposable
{
    public const string HideCursor = "\u001b[?25l";
    private static string Osc(string body) => $"\u001b]{body}\u0007";
    public static string Prompt => Osc("133;A") + "PS> " + Osc("133;B");
    public static string Run(string command, string output, int exit) =>
        Prompt + command + "\r\n" + Osc("133;C") + output + Osc($"133;D;{exit}");

    public Window Window { get; }
    public TerminalView View { get; }
    public TerminalSession Session { get; }
    public List<string> Copied { get; } = [];
    private readonly StringBuilder _writes = new();
    public string Writes => _writes.ToString();

    public ViewHarness(BlockOptions blocks, double width = 700, double height = 240)
    {
        View = new TerminalView { BlockFeatures = blocks };
        View.ClipboardWriter = text =>
        {
            Copied.Add(text);
            return Task.CompletedTask;
        };
        Window = new Window { Width = width, Height = height, Content = View };
        Window.Show();
        Session = new TerminalSession("view-test", 80, 10)
        {
            DaemonWrite = bytes =>
            {
                _writes.Append(Encoding.UTF8.GetString(bytes));
                return Task.CompletedTask;
            },
            DaemonResize = (_, _) => Task.CompletedTask,
        };
        View.AttachSession(Session);
    }

    public void Feed(string vt) => Session.FeedOutput(Encoding.UTF8.GetBytes(vt));

    /// <summary>Builds a frame (as the pane does before drawing) and recycles it.</summary>
    public TerminalFrame Frame()
    {
        var frame = View.BuildFrame();
        View.RecycleFrame(frame);
        return frame;
    }

    public Point CellCenter(int row, int col) =>
        new(View.GridLeft + (col + 0.5) * View.CellWidth, (row + 0.5) * View.CellHeight);

    public void Dispose()
    {
        Window.Close();
        Session.Dispose();
    }
}

public class BlocksViewTests
{
    [AvaloniaFact]
    public void Gutter_OffsetsTheGrid_AndCellFromPointAccountsForIt()
    {
        using var h = new ViewHarness(BlockOptions.AllOn);
        h.View.GridLeft.Should().BeApproximately(2 * h.View.CellWidth, 0.001);
        h.View.CellFromPoint(h.CellCenter(1, 0)).Should().Be((1, 0));
        h.View.CellFromPoint(new Point(1, 1)).Should().Be((0, 0), "the gutter clamps to column 0");
        int colsWithGutter = h.View.Columns;

        h.View.BlockFeatures = BlockOptions.Off;
        h.View.GridLeft.Should().Be(0);
        h.View.Columns.Should().Be(colsWithGutter + 2, "the gutter's cells go back to the grid");
    }

    [AvaloniaFact]
    public void Hover_ShowsToolbar_CopyOutputAndRerun()
    {
        using var h = new ViewHarness(BlockOptions.AllOn);
        h.Feed(ViewHarness.HideCursor + ViewHarness.Run("echo hi", "hi\r\n", 0) + ViewHarness.Prompt);
        h.Frame();

        h.View.HandleMouseMoveAt(h.CellCenter(1, 1));
        h.View.HoveredBlock.Should().BeSameAs(h.Session.Blocks.Blocks[0]);
        h.Frame();

        var buttons = h.View.ToolbarButtons;
        buttons.Select(b => b.Caption).Should().Contain(["Copy command", "Copy output", "Copy command and output"]);
        var copyOutput = buttons.Single(b => b.Caption == "Copy output");
        h.View.HandleLeftButtonDown(new Point(copyOutput.X + copyOutput.W / 2, copyOutput.Y + copyOutput.H / 2), 1);
        h.Copied.Should().Equal("hi");
        h.View.LastToast.Should().Be("Copied output");

        h.Frame();
        var rerun = h.View.ToolbarButtons.Single(b => b.Action == BlockAction.Rerun);
        rerun.Enabled.Should().BeTrue();
        h.View.HandleLeftButtonDown(new Point(rerun.X + 2, rerun.Y + 2), 1);
        h.Writes.Should().Be("echo hi", "typed at the prompt without Enter");
    }

    [AvaloniaFact]
    public void Rerun_WhileTheShellIsBusy_TypesNothing()
    {
        using var h = new ViewHarness(BlockOptions.AllOn);
        h.Feed(ViewHarness.HideCursor + ViewHarness.Run("echo hi", "hi\r\n", 0) + ViewHarness.Prompt + "sleep 10\r\n\u001b]133;C\u0007");
        var block = h.Session.Blocks.Blocks[0];
        h.View.RerunBlock(block).Should().BeFalse();
        h.Writes.Should().BeEmpty();
        h.View.LastToast.Should().Contain("busy");
    }

    [AvaloniaFact]
    public void CollapsedBlock_ShowsPlaceholderRow_CopyAndClickToExpand()
    {
        using var h = new ViewHarness(BlockOptions.AllOn);
        var output = new StringBuilder();
        for (int i = 1; i <= 30; i++)
            output.Append("line").Append(i).Append("\r\n");
        h.Feed(ViewHarness.HideCursor + ViewHarness.Run("seq", output.ToString(), 0) + ViewHarness.Prompt + string.Concat(Enumerable.Repeat("x\r\n", 20)));
        h.Frame();

        var block = h.Session.Blocks.Blocks.Single();
        h.View.SetBlockCollapsed(block, true).Should().BeTrue("the output has scrolled into history");
        h.View.NavigateBlocks(-1).Should().BeTrue();
        h.Frame();

        h.View.IsPlaceholderRow(0).Should().BeFalse("row 0 is the command");
        h.View.IsPlaceholderRow(1).Should().BeTrue();
        h.View.PlaceholderText(1).Should().Be("▸ 30 lines hidden · click to expand");

        // Selection across the placeholder copies what is shown; the buffer keeps everything.
        h.View.Selection.StartSelection(0, 0);
        h.View.Selection.ExtendSelection(2, 5);
        h.View.SelectedText.Should().Be("PS> seq\nPS> x".Replace("\n", Environment.NewLine));
        h.Session.Blocks.GetOutputText(block)!.Split('\n').Should().HaveCount(30);

        // Clicking the placeholder expands the block again.
        h.View.Selection.ClearSelection();
        h.View.HandleLeftButtonDown(h.CellCenter(1, 3), 1);
        block.IsCollapsed.Should().BeFalse();
        h.Frame();
        h.View.IsPlaceholderRow(1).Should().BeFalse();
    }

    [AvaloniaFact]
    public void CollapsedBlock_WheelCountsThePlaceholderAsOneRow()
    {
        using var h = new ViewHarness(BlockOptions.AllOn);
        h.Feed(ViewHarness.HideCursor + ViewHarness.Run("seq", string.Concat(Enumerable.Range(1, 30).Select(i => $"l{i}\r\n")), 0)
            + ViewHarness.Prompt + string.Concat(Enumerable.Repeat("x\r\n", 20)));
        h.Frame();
        var block = h.Session.Blocks.Blocks.Single();
        h.View.SetBlockCollapsed(block, true).Should().BeTrue();
        h.View.NavigateBlocks(-1);
        h.Frame();
        int top = h.View.ScrollOffset;

        // One row down from the prompt passes over the whole hidden output (placeholder = one row).
        h.View.ScrollByLines(2);
        h.Frame();
        h.View.ScrollOffset.Should().Be(top + 1 + 30, "prompt row + 30 hidden lines");
    }

    [AvaloniaFact]
    public void StickyHeader_PinsTheCommand_AndClickJumpsToIt()
    {
        using var h = new ViewHarness(BlockOptions.AllOn);
        h.Feed(ViewHarness.HideCursor + ViewHarness.Run("build", string.Concat(Enumerable.Range(1, 40).Select(i => $"step {i}\r\n")), 0) + ViewHarness.Prompt);
        h.Frame();

        h.View.ScrollByLines(-15);
        h.Frame();
        h.View.StickyHeaderBlock.Should().BeSameAs(h.Session.Blocks.Blocks[0]);

        h.View.HandleLeftButtonDown(h.CellCenter(0, 5), 1);
        h.Frame();
        h.View.StickyHeaderBlock.Should().BeNull("the click scrolled to the command itself");

        h.View.ScrollByLines(1000);
        h.Frame();
        h.View.StickyHeaderBlock.Should().BeNull("not scrolled back");
    }

    [AvaloniaFact]
    public void PrimaryShiftUpDown_NavigatesBlocks()
    {
        using var h = new ViewHarness(BlockOptions.AllOn);
        var sb = new StringBuilder(ViewHarness.HideCursor);
        for (int b = 0; b < 4; b++)
            sb.Append(ViewHarness.Run($"cmd{b}", string.Concat(Enumerable.Range(1, 8).Select(i => $"out {b}.{i}\r\n")), b % 2));
        sb.Append(ViewHarness.Prompt);
        h.Feed(sb.ToString());
        h.Frame();

        var mods = Shortcuts.Primary | KeyModifiers.Shift;
        h.View.HandleKey(Key.Up, mods).Should().BeTrue();
        h.View.ScrollOffset.Should().BeLessThan(0);
        h.View.HandleKey(Key.Up, mods).Should().BeTrue();
        int older = h.View.ScrollOffset;
        h.View.HandleKey(Key.Down, mods).Should().BeTrue();
        h.View.ScrollOffset.Should().BeGreaterThan(older);
        h.Writes.Should().BeEmpty("navigation never reaches the shell");
    }

    [AvaloniaFact]
    public void BlocksOff_NoToolbarNoGutter_ShiftUpGoesToTheWindow()
    {
        using var h = new ViewHarness(BlockOptions.Off);
        h.Feed(ViewHarness.HideCursor + ViewHarness.Run("echo hi", "hi\r\n", 0) + ViewHarness.Prompt);
        h.Frame();
        h.View.HandleMouseMoveAt(h.CellCenter(1, 1));
        h.View.HoveredBlock.Should().BeNull();
        h.View.HandleKey(Key.Up, Shortcuts.Primary | KeyModifiers.Shift).Should().BeFalse();
    }

    [AvaloniaFact]
    public void Frame_WithBlocksOn_HasGutterMarks()
    {
        using var h = new ViewHarness(BlockOptions.AllOn);
        h.Feed(ViewHarness.HideCursor + ViewHarness.Run("echo hi", "hi\r\n", 0) + ViewHarness.Run("false", "x\r\n", 1) + ViewHarness.Prompt);
        var f = h.Frame();
        f.GridLeft.Should().Be(h.View.GridLeft);
        var marks = Enumerable.Range(0, f.GlyphCount).Select(i => f.Glyphs[i]).Where(g => g.Col < 0).ToList();
        marks.Select(g => g.CodePoint).Should().Equal('✓', '✗');
        marks[0].Argb.Should().Be(FrameBuilder.BlockSuccessColor);
        marks[1].Argb.Should().Be(FrameBuilder.BlockFailureColor);
    }
}
