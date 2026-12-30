using System.Text;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>Command blocks recorded from OSC 133 / 633 marks (see CommandBlockTracker).</summary>
public class CommandBlockTests
{
    private static string Osc(string body) => $"\u001b]{body}\u0007";

    // oh-my-posh style: D (previous) then A, prompt text, B; Enter; C; output; D;exit.
    private static string Prompt => Osc("133;A") + "PS> " + Osc("133;B");

    private static string Run(string command, string output, int? exit) =>
        Prompt + command + "\r\n" + Osc("133;C") + output + Osc(exit is { } e ? $"133;D;{e}" : "133;D");

    private static TerminalSession New(int cols = 40, int rows = 10) => new("blocks", cols, rows);

    private static void Out(TerminalSession s, string text) => s.FeedOutput(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void PromptCommandOutputExit_RecordsBlock()
    {
        using var s = New();
        Out(s, Run("echo hi", "hi\r\n", 0) + Prompt);

        s.Blocks.Blocks.Should().ContainSingle();
        var b = s.Blocks.Blocks[0];
        b.Command.Should().Be("echo hi");
        b.ExitCode.Should().Be(0);
        b.Succeeded.Should().BeTrue();
        b.State.Should().Be(CommandBlockState.Finished);
        (b.PromptLine, b.CommandLine, b.OutputStartLine, b.OutputEndLine).Should().Be((0L, 0L, 1L, 1L));
        s.Blocks.GetOutputText(b).Should().Be("hi");
        s.Blocks.IsAtPrompt.Should().BeTrue();
    }

    [Fact]
    public void NonZeroExit_IsFailure()
    {
        using var s = New();
        Out(s, Run("false", "", 1) + Prompt);

        var b = s.Blocks.Blocks.Single();
        b.Failed.Should().BeTrue();
        b.ExitCode.Should().Be(1);
        b.HasOutput.Should().BeFalse("nothing was printed between C and D");
    }

    [Fact]
    public void StartAndFinishTimes_ComeFromTheClock()
    {
        using var s = New();
        var t0 = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
        var now = t0;
        s.Blocks.Clock = () => now;

        Out(s, Prompt + "sleep 2\r\n" + Osc("133;C"));
        now = t0.AddSeconds(2.5);
        Out(s, Osc("133;D;0"));

        var b = s.Blocks.Blocks.Single();
        b.StartedAt.Should().Be(t0);
        b.FinishedAt.Should().Be(t0.AddSeconds(2.5));
        b.Duration.Should().Be(TimeSpan.FromSeconds(2.5));
    }

    [Fact]
    public void RunningCommand_IsNotAtPrompt_UntilFinished()
    {
        using var s = New();
        Out(s, Prompt + "build\r\n" + Osc("133;C") + "compiling\r\n");

        var b = s.Blocks.Blocks.Single();
        b.State.Should().Be(CommandBlockState.Running);
        s.Blocks.IsAtPrompt.Should().BeFalse();
        s.Blocks.GetOutputText(b).Should().Be("compiling", "output so far");
    }

    [Fact]
    public void MissingD_NextPromptFinishesBlockWithoutExitCode()
    {
        using var s = New();
        Out(s, Prompt + "cmd\r\n" + Osc("133;C") + "out\r\n" + Prompt);

        var b = s.Blocks.Blocks.Single();
        b.IsFinished.Should().BeTrue();
        b.ExitCode.Should().BeNull();
        s.Blocks.GetOutputText(b).Should().Be("out");
    }

    [Fact]
    public void EmptyEnter_RecordsNoBlock()
    {
        using var s = New();
        Out(s, Prompt + "\r\n" + Osc("133;C") + Osc("133;D;0") + Prompt);
        s.Blocks.Blocks.Should().BeEmpty();
    }

    [Fact]
    public void Osc633E_ReportedCommandLine_WinsOverScreenText()
    {
        using var s = New();
        Out(s, Prompt + "echo a;b\r\n" + Osc("633;E;echo a\\x3bb \\\\x;nonce123") + Osc("133;C") + Osc("133;D;0"));
        s.Blocks.Blocks.Single().Command.Should().Be("echo a;b \\x");
    }

    [Fact]
    public void RightPrompt_IsNotPartOfTheCommand()
    {
        using var s = New(cols: 40);
        // oh-my-posh draws the right prompt at the line end, then puts the cursor back after "PS> ".
        Out(s, Osc("133;A") + "PS> " + "\u001b[33G" + "12:00:01" + "\u001b[5G" + Osc("133;B") + "git status" + "\r\n" + Osc("133;C") + Osc("133;D;0"));
        s.Blocks.Blocks.Single().Command.Should().Be("git status");
    }

    [Fact]
    public void WrappedCommand_IsJoinedWithoutNewline()
    {
        using var s = New(cols: 20);
        var command = "echo abcdefghijklmnopqrstuvwxyz";
        Out(s, Prompt + command + "\r\n" + Osc("133;C") + Osc("133;D;0"));
        s.Blocks.Blocks.Single().Command.Should().Be(command);
    }

    [Fact]
    public void AlternateScreen_MarksAreIgnored()
    {
        using var s = New();
        Out(s, "\u001b[?1049h" + Run("inner", "x\r\n", 0) + "\u001b[?1049l");
        s.Blocks.Blocks.Should().BeEmpty();
    }

    [Fact]
    public void CommandThatUsesTheAlternateScreen_IsOneMainScreenBlock()
    {
        using var s = New();
        Out(s, Prompt + "vim\r\n" + Osc("133;C") + "\u001b[?1049h" + "editing" + Osc("133;A") + "\u001b[?1049l" + Osc("133;D;0") + Prompt);

        var b = s.Blocks.Blocks.Single();
        b.Command.Should().Be("vim");
        b.ExitCode.Should().Be(0);
        b.Succeeded.Should().BeTrue();
    }

    [Fact]
    public void Scrolling_KeepsAbsoluteLines_AndOutputText()
    {
        using var s = New(rows: 5);
        var output = string.Concat(Enumerable.Range(1, 20).Select(i => $"line{i}\r\n"));
        Out(s, Run("seq", output, 0) + Prompt);

        var b = s.Blocks.Blocks.Single();
        (b.OutputStartLine, b.OutputEndLine).Should().Be((1L, 20L));
        s.Buffer.ScrollbackCount.Should().BeGreaterThan(15, "most of the output scrolled into history");
        var text = s.Blocks.GetOutputText(b)!;
        text.Split('\n').Should().HaveCount(20);
        text.Should().StartWith("line1\n").And.EndWith("line20");
    }

    [Fact]
    public void Resize_KeepsAbsoluteLines()
    {
        using var s = New(rows: 10);
        Out(s, Run("ls", "a\r\nb\r\nc\r\n", 0) + Prompt);
        s.Resize(40, 3);

        var b = s.Blocks.Blocks.Single();
        s.Blocks.GetOutputText(b).Should().Be("a\nb\nc");
        s.Blocks.FindAt(b.PromptLine).Should().BeSameAs(b);
    }

    [Fact]
    public void ScrollbackTrimming_DropsEvictedBlocks_AndClampsPartlyEvictedOutput()
    {
        // The default scrollback holds 10,000 lines.
        using var s = New(cols: 20, rows: 5);
        const int n = 10_050;
        var output = new StringBuilder();
        for (int i = 1; i <= n; i++)
            output.Append(i).Append("\r\n");
        Out(s, Run("echo first", "first\r\n", 0) + Run("seq", output.ToString(), 0) + Prompt);

        s.Buffer.LinesEvicted.Should().BeGreaterThan(0);
        s.Blocks.Prune();

        var b = s.Blocks.Blocks.Should().ContainSingle("the first block's lines were evicted").Subject;
        b.Command.Should().Be("seq");
        var lines = s.Blocks.GetOutputText(b)!.Split('\n');
        lines[^1].Should().Be(n.ToString());
        lines[0].Should().Be((s.Buffer.LinesEvicted - b.OutputStartLine + 1).ToString(), "evicted lines are skipped");
        lines.Should().HaveCountLessThan(n);
    }

    [Fact]
    public void ClearScrollback_DropsBlocksInHistory()
    {
        using var s = New(rows: 4);
        Out(s, Run("seq", "1\r\n2\r\n3\r\n4\r\n5\r\n6\r\n", 0) + Prompt + "\r\n\r\n\r\n\r\n");
        Out(s, "\u001b[3J");
        s.Blocks.Prune();
        s.Blocks.Blocks.Should().BeEmpty();
    }

    [Fact]
    public void ClearScreen_NewPromptReplacesOverwrittenBlocks()
    {
        using var s = New();
        Out(s, Run("echo hi", "hi\r\n", 0) + Prompt + "cls\r\n" + Osc("133;C") + "\u001b[H\u001b[2J" + Osc("133;D;0") + Prompt);
        s.Blocks.Blocks.Should().BeEmpty("the new prompt at the top overwrote both blocks");
    }

    [Fact]
    public void CopyTexts_CommandOutputAndBoth()
    {
        using var s = New();
        Out(s, Run("ls", "a.txt   \r\n日本語\r\n\r\n", 0) + Prompt);

        var b = s.Blocks.Blocks.Single();
        s.Blocks.GetOutputText(b).Should().Be("a.txt\n日本語", "trailing spaces and blank lines are trimmed, wide chars kept");
        s.Blocks.GetCommandAndOutputText(b).Should().Be("ls\na.txt\n日本語");
        s.Blocks.GetLastOutputText().Should().Be("a.txt\n日本語");
    }

    [Fact]
    public void LastOutput_IsTheMostRecentFinishedCommand()
    {
        using var s = New();
        Out(s, Run("one", "1\r\n", 0) + Run("two", "2\r\n", 3) + Prompt + "three\r\n" + Osc("133;C") + "running");
        s.Blocks.GetLastOutputText().Should().Be("2");
    }

    [Fact]
    public void Collapse_OnlyOnceOutputIsInTheScrollback()
    {
        using var s = New(rows: 5);
        Out(s, Run("ls", "a\r\nb\r\n", 0) + Prompt);
        var b = s.Blocks.Blocks.Single();

        s.Blocks.CanCollapse(b).Should().BeFalse("the output is on the live screen");
        s.Blocks.SetCollapsed(b, true).Should().BeFalse();

        Out(s, string.Concat(Enumerable.Repeat("more\r\n", 10)));
        s.Blocks.CanCollapse(b).Should().BeTrue();
        s.Blocks.SetCollapsed(b, true).Should().BeTrue();
        b.IsCollapsed.Should().BeTrue();
        s.Blocks.GetOutputText(b).Should().Be("a\nb", "collapse is render-only");
    }

    [Fact]
    public void Navigation_FindsPreviousAndNextBlocks()
    {
        using var s = New(rows: 20);
        Out(s, Run("one", "1\r\n", 0) + Run("two", "2\r\n", 0) + Run("three", "3\r\n", 0) + Prompt);
        var blocks = s.Blocks.Blocks;

        s.Blocks.PreviousBefore(blocks[2].PromptLine).Should().BeSameAs(blocks[1]);
        s.Blocks.PreviousBefore(blocks[0].PromptLine).Should().BeNull();
        s.Blocks.NextAfter(blocks[0].PromptLine).Should().BeSameAs(blocks[1]);
        s.Blocks.FindAt(blocks[1].OutputStartLine).Should().BeSameAs(blocks[1]);
    }

    [Fact]
    public void LinesEvicted_CountsTrimmedAndClearedLines_NotAltScreenSwitches()
    {
        var buffer = new TerminalBuffer(10, 3, maxScrollback: 5);
        for (int i = 0; i < 12; i++)
            buffer.LineFeed();
        buffer.ScrollbackCount.Should().Be(5);
        long evicted = buffer.LinesEvicted;
        evicted.Should().Be(12 - 2 - 5, "12 line feeds from row 0 scroll 10 lines; 5 fit");

        buffer.SwitchToAlternateScreen();
        buffer.SwitchToMainScreen();
        buffer.LinesEvicted.Should().Be(evicted);

        buffer.EraseInDisplay(3);
        buffer.LinesEvicted.Should().Be(evicted + 5);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("0", 0)]
    [InlineData("127", 127)]
    [InlineData("-1", -1)]
    [InlineData("2;aid=7", 2)]
    [InlineData("x", null)]
    public void ParseExitCode(string? payload, int? expected) =>
        CommandBlockTracker.ParseExitCode(payload).Should().Be(expected);

    [Fact]
    public void SanitizeForRetype_DropsControlCharacters_AndLineBreaks()
    {
        CommandBlockTracker.SanitizeForRetype("echo \"a  b\"\u001b[31m\r\nrm -rf /\u0003").Should().Be("echo \"a  b\"[31m  rm -rf /");
    }
}

/// <summary>Row mapping when collapsed blocks hide lines (render-only collapse).</summary>
public class BlockViewMapTests
{
    private static readonly HiddenRange[] Hidden = [new(10, 19), new(30, 30)];

    [Fact]
    public void Build_ShowsOnePlaceholderRowPerHiddenRange()
    {
        var lines = new int[5];
        var ph = new int[5];
        BlockViewMap.Build(8, 5, 100, Hidden, lines, ph).Should().Be(5);
        lines.Should().Equal(8, 9, 10, 20, 21);
        ph.Should().Equal(-1, -1, 0, -1, -1);
    }

    [Fact]
    public void Build_StartInsideRange_ShowsItsPlaceholderFirst()
    {
        var lines = new int[2];
        var ph = new int[2];
        BlockViewMap.Build(15, 2, 100, Hidden, lines, ph);
        lines.Should().Equal(10, 20);
        ph.Should().Equal(0, -1);
    }

    [Fact]
    public void Build_PastTheEnd_FillsNoLine()
    {
        var lines = new int[4];
        var ph = new int[4];
        BlockViewMap.Build(28, 4, 32, Hidden, lines, ph).Should().Be(4);
        BlockViewMap.Build(30, 4, 32, Hidden, lines, ph).Should().Be(2);
        lines.Should().Equal(30, 31, BlockViewMap.NoLine, BlockViewMap.NoLine);
    }

    [Fact]
    public void Step_CountsAHiddenRangeAsOneRow()
    {
        BlockViewMap.Step(20, -1, 100, Hidden).Should().Be(10, "the row above line 20 is the placeholder");
        BlockViewMap.Step(10, -1, 100, Hidden).Should().Be(9);
        BlockViewMap.Step(9, 1, 100, Hidden).Should().Be(10);
        BlockViewMap.Step(10, 1, 100, Hidden).Should().Be(20);
        BlockViewMap.Step(15, 1, 100, Hidden).Should().Be(20, "a start inside a range snaps to its placeholder");
        BlockViewMap.Step(95, 10, 100, Hidden).Should().Be(100);
        BlockViewMap.Step(2, -10, 100, Hidden).Should().Be(0);
    }
}
