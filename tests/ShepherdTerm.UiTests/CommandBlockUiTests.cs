using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>Command blocks: gutter marks, collapse placeholder, hover toolbar (TerminalControl.Blocks.cs).</summary>
public class CommandBlockUiTests
{
    private const string HideCursor = "\u001b[?25l";
    private static readonly Color Blue = TerminalControl.BlockSuccessColor;
    private static readonly Color Orange = TerminalControl.BlockFailureColor;

    private static string Osc(string body) => $"\u001b]{body}\u0007";
    private static string Prompt => Osc("133;A") + "PS> " + Osc("133;B");
    private static string Run(string command, string output, int exit) =>
        Prompt + command + "\r\n" + Osc("133;C") + output + Osc($"133;D;{exit}");

    private static Int32Rect GutterRect(TerminalHarness h, int row)
    {
        double ch = h.Control.CellHeight;
        int x0 = 4; // right of the thin status bar
        return new Int32Rect(x0, (int)Math.Ceiling(row * ch) + 1, Math.Max(1, (int)h.Control.GridLeft - x0 - 1), Math.Max(1, (int)ch - 2));
    }

    private static Point CellCenter(TerminalHarness h, int row, int col) =>
        new(h.Control.GridLeft + (col + 0.5) * h.Control.CellWidth, (row + 0.5) * h.Control.CellHeight);

    [Fact]
    public void Gutter_SuccessIsBlueCheck_FailureIsOrangeCrossWithExitCode() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(width: 600, height: 200, blocks: BlockOptions.AllOn);
        h.Feed(HideCursor + Run("echo hi", "hi\r\n", 0) + Run("false", "oops\r\n", 1) + Prompt);
        var px = h.Snapshot();

        h.Control.GridLeft.Should().BeGreaterThan(0, "the gutter is on");
        var blocks = h.Session.Blocks.Blocks;
        blocks.Should().HaveCount(2);
        TerminalControl.GutterGlyph(blocks[0]).Should().Be("✓");
        TerminalControl.GutterGlyph(blocks[1]).Should().Be("✗");

        // Rows: 0 "PS> echo hi", 1 "hi", 2 "PS> false", 3 "oops", 4 "PS> "
        px.CountNear(GutterRect(h, 0), Blue, 60).Should().BeGreaterThan(4, "✓ drawn in blue on the success prompt row");
        px.CountNear(GutterRect(h, 0), Orange, 60).Should().Be(0);
        px.CountNear(GutterRect(h, 2), Orange, 60).Should().BeGreaterThan(4, "✗ drawn in orange on the failure prompt row");
        px.CountNear(GutterRect(h, 2), Blue, 60).Should().Be(0);
        px.CountNear(GutterRect(h, 3), Orange, 90).Should().BeGreaterThan(2, "the exit code is drawn below the ✗");

        // The text grid starts right of the gutter.
        px.CountDifferent(h.CellRect(0, 0, 3), TerminalHarness.Bg).Should().BeGreaterThan(10, "'PS>' is drawn after the gutter");
    });

    [Fact]
    public void BlocksOff_NoGutter_GridStartsAtZero() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(width: 600, height: 200);
        h.Feed(HideCursor + Run("echo hi", "hi\r\n", 0) + Prompt);
        h.Snapshot();
        h.Control.GridLeft.Should().Be(0);
    });

    [Fact]
    public void CollapsedBlock_ShowsPlaceholderRow_BufferAndCopyUnaffected() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(width: 600, height: 200, blocks: BlockOptions.AllOn);
        var output = new StringBuilder();
        for (int i = 1; i <= 30; i++)
            output.Append("line").Append(i).Append("\r\n");
        h.Feed(HideCursor + Run("seq", output.ToString(), 0) + Prompt + string.Concat(Enumerable.Repeat("x\r\n", 20)));
        h.Snapshot();

        var block = h.Session.Blocks.Blocks.Single();
        h.Control.SetBlockCollapsed(block, true).Should().BeTrue("the output has scrolled into history");
        h.Control.NavigateBlocks(-1).Should().BeTrue();
        var px = h.Snapshot();

        h.Control.IsPlaceholderRow(0).Should().BeFalse("row 0 is the command");
        h.Control.IsPlaceholderRow(1).Should().BeTrue();
        h.Control.PlaceholderText(1).Should().Be("▸ 30 lines hidden · click to expand");
        px.CountDifferent(h.CellRect(1, 0, 10), TerminalHarness.Bg).Should().BeGreaterThan(10, "the placeholder text is drawn");

        // Selection across the placeholder copies what is shown, the buffer keeps everything.
        h.Control.Selection.StartSelection(0, 0);
        h.Control.Selection.ExtendSelection(2, 5);
        h.Control.SelectedText.Should().Be("PS> seq\nPS> x".Replace("\n", Environment.NewLine));
        h.Session.Blocks.GetOutputText(block)!.Split('\n').Should().HaveCount(30);
        h.Session.Buffer.ExportPlainText().Should().Contain("line15");

        // Clicking the placeholder expands the block again.
        h.Control.Selection.ClearSelection();
        h.Control.HandleLeftButtonDown(CellCenter(h, 1, 3), ModifierKeys.None, 1);
        block.IsCollapsed.Should().BeFalse();
        h.Snapshot();
        h.Control.IsPlaceholderRow(1).Should().BeFalse();
    });

    [Fact]
    public void Hover_ShowsToolbar_CopyOutputAndRerun() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(width: 640, height: 200, blocks: BlockOptions.AllOn);
        h.Feed(HideCursor + Run("echo hi", "hi\r\n", 0) + Prompt);
        h.Snapshot();

        h.Control.HandleMouseMoveAt(CellCenter(h, 1, 1), ModifierKeys.None);
        h.Control.HoveredBlock.Should().BeSameAs(h.Session.Blocks.Blocks[0]);
        h.Snapshot();

        var buttons = h.Control.ToolbarButtons;
        buttons.Select(b => b.Caption).Should().Contain(["Copy command", "Copy output", "Copy command and output"]);
        var copyOutput = buttons.Single(b => b.Caption == "Copy output");
        h.Control.HandleLeftButtonDown(new Point(copyOutput.Bounds.X + copyOutput.Bounds.Width / 2, copyOutput.Bounds.Y + copyOutput.Bounds.Height / 2), ModifierKeys.None, 1);
        h.Copied.Should().Equal("hi");

        var rerun = h.Control.ToolbarButtons.Single(b => b.Caption.StartsWith("Type the command", StringComparison.Ordinal));
        rerun.Enabled.Should().BeTrue();
        h.Control.HandleLeftButtonDown(new Point(rerun.Bounds.X + 2, rerun.Bounds.Y + 2), ModifierKeys.None, 1);
        h.AllWrites.Should().Be("echo hi", "typed at the prompt without Enter");
    });

    [Fact]
    public void StickyHeader_PinsTheCommandWhileScrolledIntoItsOutput() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(width: 600, height: 200, blocks: BlockOptions.AllOn);
        h.Feed(HideCursor + Run("build", string.Concat(Enumerable.Range(1, 40).Select(i => $"step {i}\r\n")), 0) + Prompt);
        h.Snapshot();

        h.Control.ScrollByLines(-15);
        h.Snapshot();
        h.Control.StickyHeaderBlock.Should().BeSameAs(h.Session.Blocks.Blocks[0]);

        h.Control.ScrollByLines(15);
        h.Snapshot();
        h.Control.StickyHeaderBlock.Should().BeNull("not scrolled back");
    });

    [Fact]
    public void StickyHeader_FollowsThePaneHeaderColor() => Sta.Run(() =>
    {
        using var h = new TerminalHarness(width: 600, height: 200, blocks: BlockOptions.AllOn);
        h.Feed(HideCursor + Run("build", string.Concat(Enumerable.Range(1, 40).Select(i => $"step {i}\r\n")), 0) + Prompt);
        h.Snapshot();
        h.Control.ScrollByLines(-15);
        var probe = h.CellRect(0, 40, 5, inset: 2); // right of the command text

        var themed = h.Snapshot();
        var themedBg = Color.FromRgb((byte)(TerminalHarness.Bg.R + 18), (byte)(TerminalHarness.Bg.G + 18), (byte)(TerminalHarness.Bg.B + 22));
        themed.CountNear(probe, themedBg, 6).Should().Be(probe.Width * probe.Height, "default: derived from the terminal background as before");

        var custom = Color.FromRgb(0xFD, 0xE6, 0x8A);
        h.Control.StickyHeaderColors = new PaneHeaderOptions { Background = custom };
        var colored = h.Snapshot();
        colored.CountNear(probe, custom, 6).Should().Be(probe.Width * probe.Height);
        // Light background → dark command text.
        colored.CountNear(h.CellRect(0, 2, 5), Color.FromRgb(0x11, 0x18, 0x27), 90).Should().BeGreaterThan(5);
    });
}

/// <summary>Ctrl+hover / Ctrl+click on file paths (TerminalControl.FileLinks.cs).</summary>
public class FileLinkUiTests
{
    private const string HideCursor = "\u001b[?25l";
    private static readonly Color LinkCyan = Color.FromRgb(0x22, 0xD3, 0xEE);
    private static readonly BlockOptions LinksOnly = new(false, false, false, false, true);

    private sealed class FakeOpener : IFileLinkOpener
    {
        public List<FileLinkTarget> Opened { get; } = [];
        public string? Open(FileLinkTarget target)
        {
            Opened.Add(target);
            return null;
        }
    }

    private static Point CellCenter(TerminalHarness h, int row, int col) =>
        new(h.Control.GridLeft + (col + 0.5) * h.Control.CellWidth, (row + 0.5) * h.Control.CellHeight);

    private static void WithTempRepo(Action<string> body)
    {
        var dir = Directory.CreateTempSubdirectory("sterm-filelink-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "src"));
            File.WriteAllText(Path.Combine(dir, "src", "foo.cs"), "class Foo {}");
            body(dir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CtrlHover_UnderlinesThePath_AndResolvesIt() => Sta.Run(() => WithTempRepo(dir =>
    {
        using var h = new TerminalHarness(width: 600, height: 200, blocks: LinksOnly);
        h.Session.WorkingDirectory = dir;
        h.Feed(HideCursor + "error src/foo.cs:12:5 here");
        h.Snapshot();

        h.Control.HandleMouseMoveAt(CellCenter(h, 0, 9), ModifierKeys.None);
        h.Control.HoveredFileLink.Should().BeNull("only with Ctrl held");

        h.Control.HandleMouseMoveAt(CellCenter(h, 0, 9), ModifierKeys.Control);
        var hover = h.Control.HoveredFileLink!;
        hover.Target!.FullPath.Should().Be(Path.Combine(dir, "src", "foo.cs"));
        hover.Target.Exists.Should().BeTrue();
        (hover.Target.Line, hover.Target.Column).Should().Be((12, 5));

        var px = h.Snapshot();
        int underlineY = (int)Math.Floor(h.Control.CellHeight - 1);
        var underline = new Int32Rect((int)Math.Ceiling(h.Control.GridLeft + 6 * h.Control.CellWidth), underlineY, (int)(14 * h.Control.CellWidth), 1);
        px.CountNear(underline, LinkCyan, 60).Should().BeGreaterThan(20, "the path (with :12:5) is underlined");
    }));

    [Fact]
    public void CtrlClick_OpensWithFileLineAndColumn() => Sta.Run(() => WithTempRepo(dir =>
    {
        using var h = new TerminalHarness(width: 600, height: 200, blocks: LinksOnly);
        var opener = new FakeOpener();
        h.Control.FileLinkOpener = opener;
        h.Session.WorkingDirectory = dir;
        h.Feed(HideCursor + @"Foo.cs(3,7): error in src\foo.cs:12:5");
        h.Snapshot();

        var pt = CellCenter(h, 0, 25);
        h.Control.HandleMouseMoveAt(pt, ModifierKeys.Control);
        h.Control.HandleLeftButtonDown(pt, ModifierKeys.Control, 1);

        opener.Opened.Should().ContainSingle();
        opener.Opened[0].FullPath.Should().Be(Path.Combine(dir, "src", "foo.cs"));
        (opener.Opened[0].Line, opener.Opened[0].Column).Should().Be((12, 5));
        h.Writes.Should().BeEmpty("the click is not forwarded to the shell");
    }));

    [Fact]
    public void CtrlClick_MissingFile_ShowsToast_DoesNotOpen() => Sta.Run(() => WithTempRepo(dir =>
    {
        using var h = new TerminalHarness(width: 600, height: 200, blocks: LinksOnly);
        var opener = new FakeOpener();
        h.Control.FileLinkOpener = opener;
        h.Session.WorkingDirectory = dir;
        h.Feed(HideCursor + "see src/missing.cs");
        h.Snapshot();

        var pt = CellCenter(h, 0, 8);
        h.Control.HandleMouseMoveAt(pt, ModifierKeys.Control);
        h.Control.HoveredFileLink!.Target!.Exists.Should().BeFalse();
        h.Control.HandleLeftButtonDown(pt, ModifierKeys.Control, 1);

        opener.Opened.Should().BeEmpty();
        h.Control.LastToast.Should().Be("File not found: " + Path.Combine(dir, "src", "missing.cs"));
    }));
}
