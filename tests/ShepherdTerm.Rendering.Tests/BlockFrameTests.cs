using System.Text;
using FluentAssertions;
using ShepherdTerm.Core.Terminal;
using Xunit;

namespace ShepherdTerm.Rendering.Tests;

/// <summary>
/// Command blocks in the frame (port of the WPF CommandBlockUiTests pixel checks): gutter marks
/// (✓ blue / ✗ orange + exit code), collapse placeholders, sticky header, hover toolbar, and the
/// frame-path guarantees (CPU blitter = Skia drawAtlas, no steady-state allocation) with blocks on.
/// </summary>
public class BlockFrameTests
{
    private const string HideCursor = "\u001b[?25l";
    private static string Osc(string body) => $"\u001b]{body}\u0007";
    internal static string Prompt => Osc("133;A") + "PS> " + Osc("133;B");
    internal static string Run(string command, string output, int exit) =>
        Prompt + command + "\r\n" + Osc("133;C") + output + Osc($"133;D;{exit}");

    private static int Near(Pixels px, (int X0, int Y0, int X1, int Y1) rect, uint color, int tolerance)
    {
        int n = 0;
        foreach (var p in px.In(rect))
        {
            if (Math.Abs(Argb.R(p) - Argb.R(color)) <= tolerance && Math.Abs(Argb.G(p) - Argb.G(color)) <= tolerance
                && Math.Abs(Argb.B(p) - Argb.B(color)) <= tolerance)
                n++;
        }
        return n;
    }

    private static int Different(Pixels px, (int X0, int Y0, int X1, int Y1) rect, uint color) =>
        px.In(rect).Count(p => p != color);

    [Fact]
    public void Gutter_SuccessIsBlueCheck_FailureIsOrangeCrossWithExitCode()
    {
        using var h = new RenderHarness(cols: 40, rows: 8, blocks: BlockOptions.AllOn);
        h.Feed(HideCursor + Run("echo hi", "hi\r\n", 0) + Run("false", "oops\r\n", 1) + Prompt);
        var px = h.Render();

        h.GridLeft.Should().BeGreaterThan(0, "the gutter is on");
        h.Frame.GridLeft.Should().Be(h.GridLeft);
        var blocks = h.Session.Blocks.Blocks;
        blocks.Should().HaveCount(2);
        BlockLayout.GutterGlyph(blocks[0]).Should().Be("✓");
        BlockLayout.GutterGlyph(blocks[1]).Should().Be("✗");

        // Rows: 0 "PS> echo hi", 1 "hi", 2 "PS> false", 3 "oops", 4 "PS> "
        uint blue = FrameBuilder.BlockSuccessColor, orange = FrameBuilder.BlockFailureColor;
        Near(px, h.GutterRect(0), blue, 60).Should().BeGreaterThan(4, "✓ drawn in blue on the success prompt row");
        Near(px, h.GutterRect(0), orange, 60).Should().Be(0);
        Near(px, h.GutterRect(2), orange, 60).Should().BeGreaterThan(4, "✗ drawn in orange on the failure prompt row");
        Near(px, h.GutterRect(2), blue, 60).Should().Be(0);
        Near(px, h.GutterRect(3), orange, 90).Should().BeGreaterThan(2, "the exit code is drawn below the ✗ (never color alone)");
        h.Frame.Shapes.Take(h.Frame.ShapeCount).Should().Contain(s => s.Text == "1", "exit code label");

        // The text grid starts right of the gutter.
        Different(px, h.CellRect(0, 0, 3), RenderHarness.Bg).Should().BeGreaterThan(10, "'PS>' is drawn after the gutter");
    }

    [Fact]
    public void BlocksOff_NoGutter_NoBlockDecorations()
    {
        using var h = new RenderHarness(cols: 40, rows: 6);
        h.Feed(HideCursor + Run("echo hi", "hi\r\n", 0) + Prompt);
        var f = h.Build();
        f.GridLeft.Should().Be(0);
        f.ShapeCount.Should().Be(0);
        Enumerable.Range(0, f.GlyphCount).Should().NotContain(i => f.Glyphs[i].Col < 0);
    }

    [Fact]
    public void BlocksWithoutGutter_StillHighlightTheHoveredBlock_GridAtZero()
    {
        using var h = new RenderHarness(cols: 40, rows: 6, blocks: BlockOptions.AllOn with { Gutter = false });
        h.Feed(HideCursor + Run("echo hi", "hi\r\n", 0) + Prompt);
        h.Build();
        h.State.HoverBlock = h.Session.Blocks.Blocks[0];
        var f = h.Build();
        f.GridLeft.Should().Be(0);
        Enumerable.Range(0, f.BackgroundCount).Select(i => f.Backgrounds[i])
            .Should().Contain(r => r.Row == 0 && r.RowSpan == 2 && r.Span == 40, "the whole block (prompt + output) is highlighted");
    }

    [Fact]
    public void CollapsedBlock_ShowsPlaceholderRow_LabelAndBuffer()
    {
        using var h = new RenderHarness(cols: 50, rows: 8, blocks: BlockOptions.AllOn);
        var output = new StringBuilder();
        for (int i = 1; i <= 30; i++)
            output.Append("line").Append(i).Append("\r\n");
        h.Feed(HideCursor + Run("seq", output.ToString(), 0) + Prompt + string.Concat(Enumerable.Repeat("x\r\n", 20)));
        h.Build();

        var block = h.Session.Blocks.Blocks.Single();
        h.Session.Blocks.SetCollapsed(block, true).Should().BeTrue("the output has scrolled into history");
        // Scroll the block's prompt to the top.
        int top = (int)(block.PromptLine - h.Session.Buffer.LinesEvicted) - h.Session.Buffer.ScrollbackCount;
        var px = h.Render(top);

        h.Blocks.IsPlaceholderRow(0).Should().BeFalse("row 0 is the command");
        h.Blocks.IsPlaceholderRow(1).Should().BeTrue();
        BlockLayout.PlaceholderLabel(h.Blocks.PlaceholderAt(1)!.Value).Should().Be("▸ 30 lines hidden · click to expand");
        Different(px, h.CellRect(1, 1, 10), RenderHarness.Bg).Should().BeGreaterThan(10, "the placeholder text is drawn");
        h.View.CellAt(2, 0).Character.Should().Be('P', "the next prompt follows the placeholder");
        h.Session.Blocks.GetOutputText(block)!.Split('\n').Should().HaveCount(30, "collapse is render-only");
    }

    [Fact]
    public void StickyHeader_PinsTheCommandWhileScrolledIntoItsOutput()
    {
        using var h = new RenderHarness(cols: 40, rows: 8, blocks: BlockOptions.AllOn);
        h.Feed(HideCursor + Run("build", string.Concat(Enumerable.Range(1, 40).Select(i => $"step {i}\r\n")), 0) + Prompt);
        h.Build();

        var px = h.Render(-15);
        h.Builder.StickyBlock.Should().BeSameAs(h.Session.Blocks.Blocks[0]);
        var f = h.Frame;
        var header = string.Concat(Enumerable.Range(0, f.TopGlyphCount).Select(i => f.TopGlyphs[i]).Where(g => g.Col >= 0).OrderBy(g => g.Col)
            .Select(g => char.ConvertFromUtf32(g.CodePoint)));
        header.Should().Be("❯build");
        Near(px, h.GutterRect(0), FrameBuilder.BlockSuccessColor, 60).Should().BeGreaterThan(4, "the ✓ is pinned too");

        h.Render(0);
        h.Builder.StickyBlock.Should().BeNull("not scrolled back");
        h.Frame.TopGlyphCount.Should().Be(0);
    }

    [Fact]
    public void Hover_ShowsToolbar_WithCaptionsAndEnabledStates()
    {
        using var h = new RenderHarness(cols: 80, rows: 6, blocks: BlockOptions.AllOn);
        h.Feed(HideCursor + Run("echo hi", "hi\r\n", 0) + Prompt);
        h.Build();
        h.State.HoverBlock = h.Session.Blocks.Blocks[0];
        h.State.AtPrompt = true;
        h.State.HoverButton = 1;
        var before = h.RenderFrame();
        var px = h.Render();

        var buttons = h.Builder.ToolbarButtons;
        buttons.Select(b => b.Caption).Should().Contain(["Copy command", "Copy output", "Copy command and output", "Type the command at the prompt (no Enter)"]);
        buttons.Single(b => b.Action == BlockAction.Rerun).Enabled.Should().BeTrue();
        buttons.Single(b => b.Action == BlockAction.ToggleCollapse).Enabled.Should().BeFalse("the output is still on the screen");
        buttons.Should().OnlyContain(b => b.X >= h.GridLeft && b.X + b.W <= h.State.Width);
        var f = h.Frame;
        Enumerable.Range(0, f.ShapeCount).Select(i => f.Shapes[i].Text).Should().Contain("Copy output", "the hovered button's caption");
        px.Raw.Should().NotEqual(before.Raw);

        h.State.AtPrompt = false;
        h.Build();
        h.Builder.ToolbarButtons.Single(b => b.Action == BlockAction.Rerun).Enabled.Should().BeFalse("never types into a busy shell");
    }

    [Fact]
    public void FilePathHover_SolidCyanWhenFound_DashedGrayWhenMissing()
    {
        using var h = new RenderHarness(cols: 40, rows: 4);
        h.Feed(HideCursor + "see src/foo.cs here");
        h.State.HoveredPath = (0, 4, 13, true);
        var f = h.Build();
        Enumerable.Range(0, f.DecorationCount).Select(i => f.Decorations[i])
            .Should().ContainSingle(r => r.Kind == RectKind.Underline && r.Col == 4 && r.Span == 10 && r.Argb == FrameBuilder.FileLinkColor);

        h.State.HoveredPath = (0, 4, 13, false);
        f = h.Build();
        Enumerable.Range(0, f.DecorationCount).Select(i => f.Decorations[i])
            .Should().ContainSingle(r => r.Kind == RectKind.DashedUnderline && r.Argb == FrameBuilder.BlockNeutralColor, "a missing file is dashed and gray: not color alone");
        var px = h.RenderFrame();
        var lineRow = (h.CellRect(0, 4, 10, 0).X0, h.Metrics.CellHeightPx - 1, h.CellRect(0, 4, 10, 0).X1, h.Metrics.CellHeightPx);
        int lit = px.In(lineRow).Count(p => p != RenderHarness.Bg);
        lit.Should().BeInRange(10 * h.Metrics.CellWidthPx / 3, 10 * h.Metrics.CellWidthPx * 2 / 3, "about half of the line is drawn");
    }

    [Fact]
    public void ToastAndLinkCaption_AreOverlayPanels()
    {
        using var h = new RenderHarness(cols: 60, rows: 6);
        h.State.Toast = "Copied output";
        h.State.LinkCaption = "C:\\x\\foo.cs:12  (Ctrl+click to open)";
        h.State.LinkCaptionAt = (0, 3);
        var f = h.Build();
        Enumerable.Range(0, f.ShapeCount).Select(i => f.Shapes[i].Text).Should().Contain(["Copied output", "C:\\x\\foo.cs:12  (Ctrl+click to open)"]);
        var px = h.RenderFrame();
        Different(px, (0, h.HeightPx / 2, h.WidthPx, h.HeightPx), RenderHarness.Bg).Should().BeGreaterThan(50, "the toast is drawn at the bottom");
    }

    [Fact]
    public void CpuBlitter_MatchesSkiaDrawAtlas_WithBlocksOn()
    {
        using var h = new RenderHarness(cols: 50, rows: 8, blocks: BlockOptions.AllOn);
        h.Feed(HideCursor + Run("echo hi", "hi ✓ 日本\r\n", 0) + Run("false", "oops\r\n", 2) + Prompt);
        h.Build();
        h.State.HoverBlock = h.Session.Blocks.Blocks[1];
        h.State.HoveredPath = (3, 0, 3, false);
        h.Build();
        // Shapes (toolbar, exit code) are plain Skia draws on both paths; compare the quads only.
        h.Frame.ShapeCount = 0;
        var blit = h.RenderFrame().Raw;
        var skia = h.RenderFrame(skiaAtlas: true).Raw;
        int worst = 0;
        for (int i = 0; i < blit.Length; i++)
            worst = Math.Max(worst, Math.Abs(blit[i] - skia[i]));
        worst.Should().BeLessThanOrEqualTo(2, "the CPU fallback must look like the GPU path (rounding only)");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // Settings → Appearance → Pane header colors the sticky header
    public void Build_SteadyState_WithBlocksOn_DoesNotAllocate(bool customHeader)
    {
        using var h = new RenderHarness(cols: 120, rows: 30, blocks: BlockOptions.AllOn);
        if (customHeader)
            h.Builder.HeaderColors = new Core.Config.PaneHeaderColors(new TerminalColor(0xFD, 0xE6, 0x8A), null);
        var output = new StringBuilder();
        for (int i = 0; i < 40; i++)
            output.Append($"\u001b[3{i % 7 + 1}mline {i} \u001b[41m bg \u001b[0m 日本 é\r\n");
        h.Feed(Run("build", output.ToString(), 0) + Run("false", "oops\r\n", 1) + Run("sleep", "", 0) + Prompt + string.Concat(Enumerable.Repeat("x\r\n", 40)));
        h.Session.Blocks.SetCollapsed(h.Session.Blocks.Blocks[0], true).Should().BeTrue();

        // Scrolled back over the collapsed block (rows remapped, sticky header), then live.
        foreach (var scroll in new[] { -60, 0 })
        {
            h.Build(scroll);
            h.State.HoverBlock = h.Session.Blocks.Blocks[^1];
            h.State.HoverButton = 2;
            h.State.AtPrompt = true;
            h.Build(scroll);
            h.Build(scroll);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10; i++)
                h.Build(scroll);
            (GC.GetAllocatedBytesForCurrentThread() - before).Should().Be(0, $"no allocation per frame (scroll {scroll})");
        }
        h.Blocks.RowMapActive.Should().BeFalse("live view: never remapped");
    }
}
