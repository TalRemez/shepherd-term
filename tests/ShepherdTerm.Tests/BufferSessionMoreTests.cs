using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

// Realistic redraw scenarios (PSReadLine, oh-my-posh, full-screen apps) plus coverage for
// the buffer/session features: BCE, margins, origin mode, tab stops, charsets, REP,
// combining marks, resize behaviour, resets and snapshots.

namespace ShepherdTerm.Tests;

public class PromptRedrawScenarioTests
{
    private const string Esc = Vt.ESC;
    private const string Csi = Vt.CSI;

    [Fact]
    public void RightPrompt_ViaCha_EndingAtLastColumn_ThenCrLf_NoBlankLine()
    {
        var s = Vt.New(30, 4);
        s.Out("> " + Csi + "26G" + "12:00" + "\r\n" + "output");

        s.Line(0).Should().Be("> " + new string(' ', 23) + "12:00");
        s.Line(1).Should().Be("output");
        s.Line(2).Should().Be("");
        s.Buffer.CursorRow.Should().Be(1);
    }

    [Fact]
    public void RightPrompt_ViaCuf_SavedAndRestored_TypingGoesToInput()
    {
        var s = Vt.New(30, 3);
        s.Out("> " + Esc + "7" + Csi + "23C" + "12:00" + Esc + "8" + "ls");

        s.Line(0).Should().Be("> ls" + new string(' ', 21) + "12:00");
        s.Buffer.CursorRow.Should().Be(0);
        s.Buffer.CursorCol.Should().Be(4);
    }

    [Fact]
    public void RightPrompt_ColoredSegmentAtLastColumn_KeepsColorsAndNextLineIsClean()
    {
        var s = Vt.New(30, 3);
        s.Out("> " + Csi + "26G" + Csi + "44;97m 9ms " + Csi + "m" + "\r\nX");

        s.Buffer.CellAt(0, 29).Attribute.Background.Should().Be(TerminalColor.FromIndex(4));
        s.Buffer.CellAt(1, 0).Character.Should().Be('X');
        s.Buffer.CellAt(1, 0).Attribute.Background.IsDefault.Should().BeTrue();
        s.Buffer.CellAt(1, 1).Attribute.Background.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void RightPrompt_ViaCupFromPromptStart_ThenRestoreInputColumn()
    {
        var s = Vt.New(40, 3);
        s.Out("PS C:\\> " + Csi + "1;33H" + "main ✔" + Csi + "1;9H" + "git");

        s.Line(0).Should().Be("PS C:\\> git" + new string(' ', 21) + "main ✔");
        s.Buffer.CursorCol.Should().Be(11);
    }

    [Fact]
    public void Backspace_AtEndOfInput_CubAndEl()
    {
        var s = Vt.New();
        s.Out("PS> abc" + Csi + "D" + Csi + "K");

        s.Line(0).Should().Be("PS> ab");
        s.Buffer.CursorCol.Should().Be(6);
    }

    [Fact]
    public void Backspace_InMiddleOfInput_RedrawsTailAndRepositions()
    {
        var s = Vt.New();
        s.Out("PS> abcd" + Csi + "2D");
        // Delete 'b': move left, repaint the tail, erase the leftover char, move back.
        s.Out(Csi + "1D" + "cd" + Csi + "K" + Csi + "2D");

        s.Line(0).Should().Be("PS> acd");
        s.Buffer.CursorCol.Should().Be(5);
    }

    [Fact]
    public void HistoryRecall_LongerCommand_ReplacesInput()
    {
        var s = Vt.New(40, 3);
        s.Out("PS> ls");
        s.Out(Csi + "?25l" + Csi + "5G" + Csi + "93mGet-ChildItem" + Csi + "m" + Csi + "K" + Csi + "?25h");

        s.Line(0).Should().Be("PS> Get-ChildItem");
        s.Buffer.CursorCol.Should().Be(17);
        s.Buffer.CellAt(0, 4).Attribute.Foreground.Should().Be(TerminalColor.FromIndex(11));
    }

    [Fact]
    public void HistoryRecall_ShorterCommand_ErasesTail()
    {
        var s = Vt.New(40, 3);
        s.Out("PS> Get-ChildItem -Recurse");
        s.Out(Csi + "5G" + "ls" + Csi + "K");

        s.Line(0).Should().Be("PS> ls");
        s.Buffer.CursorCol.Should().Be(6);
    }

    [Fact]
    public void HistoryRecall_MultiLineToSingleLine_ClearsContinuationLines()
    {
        var s = Vt.New(30, 4);
        s.Out("PS> if ($x) {\r\n>>   echo 1\r\n>> }");
        s.Out(Csi + "1;5H" + "dir" + Csi + "J");

        s.Screen().Should().Be("PS> dir\n\n\n");
        s.Buffer.CursorRow.Should().Be(0);
        s.Buffer.CursorCol.Should().Be(7);
    }

    [Fact]
    public void HistoryRecall_WrapsOntoSecondLine()
    {
        var s = Vt.New(20, 3);
        s.Out("PS> ");
        s.Out(Csi + "5G" + "Get-Process -Name pwsh" + Csi + "K");

        s.Line(0).Should().Be("PS> Get-Process -Nam");
        s.Line(1).Should().Be("e pwsh");
        s.Buffer.CursorRow.Should().Be(1);
        s.Buffer.CursorCol.Should().Be(6);
    }

    [Fact]
    public void PredictionGhostText_CursorStaysAfterTypedText()
    {
        var s = Vt.New(40, 3);
        s.Out("PS> g" + Csi + "90mit status" + Csi + "m" + Csi + "9D");

        s.Line(0).Should().Be("PS> git status");
        s.Buffer.CursorCol.Should().Be(5);
        s.Buffer.CellAt(0, 5).Attribute.Foreground.Should().Be(TerminalColor.FromIndex(8));

        // Accepting the suggestion repaints it in normal colors.
        s.Out(Csi + "5G" + "git status" + Csi + "K");
        s.Buffer.CellAt(0, 5).Attribute.Foreground.IsDefault.Should().BeTrue();
        s.Buffer.CursorCol.Should().Be(14);
    }

    [Fact]
    public void ClearHost_ClearsScreenAndScrollback()
    {
        var s = Vt.New(20, 3);
        for (int i = 0; i < 6; i++)
            s.Out($"line{i}\r\n");
        s.Buffer.ScrollbackCount.Should().BeGreaterThan(0);

        s.Out(Csi + "2J" + Csi + "3J" + Csi + "H" + "PS> ");

        s.Buffer.ScrollbackCount.Should().Be(0);
        s.Screen().Should().Be("PS>\n\n");
        s.Buffer.CursorCol.Should().Be(4);
    }

    [Fact]
    public void Ed3Alone_KeepsVisibleScreen()
    {
        var s = Vt.New(20, 2);
        s.Out("a\r\nb\r\nc");
        s.Out(Csi + "3J");

        s.Screen().Should().Be("b\nc");
        s.Buffer.ScrollbackCount.Should().Be(0);
    }

    [Fact]
    public void TwoLinePrompt_TransientRepaint_WithCpl()
    {
        var s = Vt.New(30, 5);
        s.Out(" C:\\src \uE0B0 main\r\n❯ git status");
        s.Out(Csi + "1F" + Csi + "J" + "❯ git status\r\n" + "On branch main");

        s.Line(0).Should().Be("❯ git status");
        s.Line(1).Should().Be("On branch main");
        s.Line(2).Should().Be("");
    }

    [Fact]
    public void PromptAtBottom_ScrollsEarlierOutputIntoScrollback()
    {
        var s = Vt.New(20, 3);
        s.Out("PS> dir\r\na.txt\r\nb.txt\r\nc.txt\r\nPS> ");

        s.Screen().Should().Be("b.txt\nc.txt\nPS>");
        s.Buffer.ScrollbackCount.Should().Be(2);
        Vt.ScrollbackText(s.Buffer, 0).Should().Be("PS> dir");
        Vt.ScrollbackText(s.Buffer, 1).Should().Be("a.txt");
    }

    [Fact]
    public void PowerlineSegmentFill_ElUsesSegmentBackground()
    {
        var s = Vt.New(30, 2);
        s.Out(Csi + "48;2;0;95;135m C:\\src " + Csi + "K");

        s.Buffer.CellAt(0, 29).Attribute.Background.Should().Be(TerminalColor.FromRgb(0, 95, 135));
        s.Line(0).Should().Be(" C:\\src");
    }

    [Fact]
    public void ResetBeforeEl_ErasesWithDefaultBackground()
    {
        var s = Vt.New(30, 2);
        s.Out(Csi + "44mseg" + Csi + "m" + Csi + "K");

        s.Buffer.CellAt(0, 3).Attribute.Background.IsDefault.Should().BeTrue();
        s.Buffer.CellAt(0, 29).Attribute.Background.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void ErasedCells_DoNotInheritUnderlineOrInverse()
    {
        var s = Vt.New(10, 2);
        s.Out(Csi + "4;7;41m" + Csi + "K");

        var attr = s.Buffer.CellAt(0, 5).Attribute;
        attr.Flags.Should().Be(CellFlags.None);
        attr.Background.Should().Be(TerminalColor.FromIndex(1));
    }

    [Fact]
    public void DchWithBackground_FillsVacatedCells()
    {
        var s = Vt.New(10, 2);
        s.Out("abcdefghij" + Csi + "1;3H" + Csi + "41m" + Csi + "2P");

        s.Line(0).Should().Be("abefghij");
        s.Buffer.CellAt(0, 9).Attribute.Background.Should().Be(TerminalColor.FromIndex(1));
        s.Buffer.CellAt(0, 0).Attribute.Background.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void UnknownPrefixedSequences_MidPrompt_AreIgnored()
    {
        var s = Vt.New(30, 2);
        s.Out("PS> " + Csi + ">4;2m" + Csi + "=1;1u" + Csi + "?u" + Csi + ">0q" + Csi + "?2026$p" + "ls");

        s.Line(0).Should().Be("PS> ls");
        s.Buffer.CellAt(0, 4).Attribute.Flags.Should().Be(CellFlags.None);
        s.Buffer.CursorCol.Should().Be(6);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("2", 2)]
    [InlineData("5", 5)]
    [InlineData("6", 6)]
    public void Decscusr_SetsCursorStyle_WithoutSideEffects(string ps, int style)
    {
        var s = Vt.New();
        s.Out("ab" + Csi + ps + " q" + "c");

        s.Buffer.CursorStyle.Should().Be(style);
        s.Line(0).Should().Be("abc");
    }
}

public class ResizeScenarioTests
{
    private const string Csi = Vt.CSI;

    [Fact]
    public void ShrinkRows_PromptAtBottom_StaysVisible()
    {
        var s = Vt.New(20, 6);
        s.Out("o1\r\no2\r\no3\r\no4\r\no5\r\nPS> ab");
        s.Resize(20, 3);

        s.Screen().Should().Be("o4\no5\nPS> ab");
        s.Buffer.CursorRow.Should().Be(2);
        s.Buffer.CursorCol.Should().Be(6);
        s.Buffer.ScrollbackCount.Should().Be(3);
        Vt.ScrollbackText(s.Buffer, 0).Should().Be("o1");
    }

    [Fact]
    public void ShrinkRows_CursorNearTop_DropsBlankBottomWithoutScrollback()
    {
        var s = Vt.New(20, 6);
        s.Out("PS> x");
        s.Resize(20, 3);

        s.Buffer.ScrollbackCount.Should().Be(0);
        s.Line(0).Should().Be("PS> x");
        s.Buffer.CursorRow.Should().Be(0);
    }

    [Fact]
    public void GrowRows_KeepsContentAndCursor()
    {
        var s = Vt.New(20, 3);
        s.Out("a\r\nb\r\nPS> ");
        s.Resize(20, 6);

        s.Screen().Should().Be("a\nb\nPS>\n\n\n");
        s.Buffer.CursorRow.Should().Be(2);
        s.Buffer.CursorCol.Should().Be(4);
    }

    [Fact]
    public void ResizeMidPrompt_ThenPsReadLineRepaintAtNewPosition()
    {
        var s = Vt.New(30, 5);
        s.Out("x\r\ny\r\nz\r\nw\r\nPS> gi");
        s.Resize(20, 3);
        // After the resize ConPTY reports the prompt on the last row and PSReadLine repaints it.
        s.Out(Csi + "3;1H" + "PS> git" + Csi + "K");

        s.Line(2).Should().Be("PS> git");
        s.Buffer.CursorRow.Should().Be(2);
        s.Buffer.CursorCol.Should().Be(7);
    }

    [Fact]
    public void ShrinkThenWrite_DoesNotThrowAndWraps()
    {
        var s = Vt.New(20, 4);
        s.Out("PS> 0123456789");
        s.Resize(8, 4);
        s.Out(Csi + "1;1H" + "PS> 0123456789");

        s.Line(0).Should().Be("PS> 0123");
        s.Line(1).Should().Be("456789");
    }

    [Fact]
    public void ShrinkRowsInAltScreen_MainScreenPromptStillVisibleAfterExit()
    {
        var s = Vt.New(20, 5);
        s.Out("m0\r\nm1\r\nm2\r\nm3\r\nPS> vim");
        s.Out(Csi + "?1049h" + "editor");
        s.Resize(20, 3);
        s.Out(Csi + "?1049l");

        s.Buffer.IsAlternateScreen.Should().BeFalse();
        s.Screen().Should().Be("m2\nm3\nPS> vim");
        s.Buffer.CursorRow.Should().Be(2);
        s.Buffer.ScrollbackCount.Should().Be(2);
        Vt.ScrollbackText(s.Buffer, 0).Should().Be("m0");
    }

    [Fact]
    public void ResizeCols_KeepsCustomTabStopsAndAddsDefaults()
    {
        var s = Vt.New(10, 2);
        s.Out(Csi + "3g" + Csi + "4G" + Vt.ESC + "H");
        s.Resize(20, 2);
        s.Out("\r\t" + "a\t" + "b");

        s.Buffer.CellAt(0, 3).Character.Should().Be('a');
        s.Buffer.CellAt(0, 16).Character.Should().Be('b');
    }

    [Fact]
    public void ExportPlainText_AfterShrink_ContainsEachLineOnce()
    {
        var s = Vt.New(10, 4);
        s.Out("a\r\nb\r\nc\r\nd");
        s.Resize(10, 2);

        s.Buffer.ExportPlainText().Should().Be(string.Join(Environment.NewLine, "a", "b", "c", "d"));
    }
}

public class FullScreenAppScenarioTests
{
    private const string Csi = Vt.CSI;
    private const string Esc = Vt.ESC;

    private static TerminalSession VimLike()
    {
        var s = Vt.New(20, 6);
        s.Out("PS> vim");
        s.Out(Csi + "?1049h" + Csi + "H" + Csi + "2J" + Csi + "1;5r");
        for (int i = 1; i <= 5; i++)
            s.Out(Csi + i + ";1H" + "line" + i);
        s.Out(Csi + "6;1H" + Csi + "7m" + "-- NORMAL --" + Csi + "m");
        return s;
    }

    [Fact]
    public void Vim_ScrollWithinRegion_KeepsStatusLineAndNoScrollback()
    {
        var s = VimLike();
        s.Out(Csi + "5;1H" + "\n" + "line6");

        s.Screen().Should().Be("line2\nline3\nline4\nline5\nline6\n-- NORMAL --");
        s.Buffer.ScrollbackCount.Should().Be(0);
        s.Buffer.CellAt(5, 0).Attribute.Flags.Should().Be(CellFlags.Inverse);
    }

    [Fact]
    public void Vim_DeleteLine_ShiftsRegionOnly()
    {
        var s = VimLike();
        s.Out(Csi + "2;3H" + Csi + "M");

        s.Screen().Should().Be("line1\nline3\nline4\nline5\n\n-- NORMAL --");
        s.Buffer.CursorCol.Should().Be(0);
    }

    [Fact]
    public void Vim_InsertLine_ShiftsRegionOnly()
    {
        var s = VimLike();
        s.Out(Csi + "2;1H" + Csi + "L" + "new");

        s.Screen().Should().Be("line1\nnew\nline2\nline3\nline4\n-- NORMAL --");
    }

    [Fact]
    public void Vim_IlOnStatusLine_OutsideRegion_IsIgnored()
    {
        var s = VimLike();
        s.Out(Csi + "6;1H" + Csi + "2L");

        s.Screen().Should().Be("line1\nline2\nline3\nline4\nline5\n-- NORMAL --");
    }

    [Fact]
    public void Vim_ScrollUpAndDownCommands_StayInRegion()
    {
        var s = VimLike();
        s.Out(Csi + "2S");
        s.Screen().Should().Be("line3\nline4\nline5\n\n\n-- NORMAL --");

        s.Out(Csi + "T");
        s.Screen().Should().Be("\nline3\nline4\nline5\n\n-- NORMAL --");
    }

    [Fact]
    public void Vim_Exit_RestoresMainScreenCursorAndPrompt()
    {
        var s = VimLike();
        s.Out(Csi + "r" + Csi + "?1049l");

        s.Buffer.IsAlternateScreen.Should().BeFalse();
        s.Line(0).Should().Be("PS> vim");
        s.Buffer.CursorRow.Should().Be(0);
        s.Buffer.CursorCol.Should().Be(7);
        s.Buffer.ScrollTop.Should().Be(0);
        s.Buffer.ScrollBottom.Should().Be(5);
    }

    [Fact]
    public void Less_ReverseIndexAtTop_ScrollsBack()
    {
        var s = Vt.New(20, 4);
        s.Out(Csi + "?1049h" + Csi + "H" + "b\r\nc\r\nd\r\n:");
        s.Out(Csi + "1;3r" + Csi + "1;1H" + Esc + "M" + "a");

        s.Screen().Should().Be("a\nb\nc\n:");
        s.Buffer.ScrollbackCount.Should().Be(0);
    }

    [Fact]
    public void Htop_ClearWithBackground_FillsEntireScreen()
    {
        var s = Vt.New(10, 3);
        s.Out(Csi + "?1049h" + Csi + "44m" + Csi + "2J");

        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 10; c++)
                s.Buffer.CellAt(r, c).Attribute.Background.Should().Be(TerminalColor.FromIndex(4));
    }

    [Fact]
    public void AltScreen_ManyLines_NeverTouchesMainScrollback()
    {
        var s = Vt.New(10, 3);
        s.Out("a\r\nb\r\nc\r\nd");
        int before = s.Buffer.ScrollbackCount;
        s.Out(Csi + "?1049h");
        for (int i = 0; i < 20; i++)
            s.Out($"x{i}\r\n");
        s.Buffer.ScrollbackCount.Should().Be(0);
        s.Out(Csi + "?1049l");

        s.Buffer.ScrollbackCount.Should().Be(before);
        s.Line(2).Should().Be("d");
    }

    [Fact]
    public void OriginMode_AppDrawsRelativeToRegion()
    {
        var s = Vt.New(20, 6);
        s.Out(Csi + "2;5r" + Csi + "?6h" + Csi + "1;1H" + "top" + Csi + "4;1H" + "bot" + Csi + "9;1H" + "clamp");

        s.Line(1).Should().Be("top");
        s.Line(4).Should().Be("clamp");
        s.Line(5).Should().Be("");
    }

    [Fact]
    public void OriginMode_ResetHomesToScreenOrigin()
    {
        var s = Vt.New(20, 6);
        s.Out(Csi + "2;5r" + Csi + "?6h" + Csi + "3;3H" + Csi + "?6l");

        s.Buffer.OriginMode.Should().BeFalse();
        s.Buffer.CursorRow.Should().Be(0);
        s.Buffer.CursorCol.Should().Be(0);
    }

    [Fact]
    public void OriginMode_CprIsRelativeToRegion()
    {
        var s = Vt.New(20, 6);
        using var cap = new ReplyCapture(s);
        s.Out(Csi + "3;5r" + Csi + "?6h" + Csi + "2;4H" + Csi + "6n");

        cap.Text.Should().Be("\u001b[2;4R");
        s.Buffer.CursorRow.Should().Be(3);
    }

    [Fact]
    public void InvalidDecstbm_DoesNotMoveCursorOrRegion()
    {
        var s = Vt.New(20, 6);
        s.Out(Csi + "2;5r" + Csi + "4;3H" + Csi + "5;5r");

        s.Buffer.ScrollTop.Should().Be(1);
        s.Buffer.ScrollBottom.Should().Be(4);
        s.Buffer.CursorRow.Should().Be(3);
        s.Buffer.CursorCol.Should().Be(2);
    }

    [Fact]
    public void Cuu_FromBelowRegion_StopsAtTopMargin()
    {
        var s = Vt.New(20, 8);
        s.Out(Csi + "2;4r" + Csi + "7;1H" + Csi + "10A");

        s.Buffer.CursorRow.Should().Be(1);
    }

    [Fact]
    public void Mode1049_SavesCursorAttributesAcrossAltScreen()
    {
        var s = Vt.New(20, 4);
        s.Out("PS> " + Csi + "32m");
        s.Out(Csi + "?1049h" + Csi + "3;3H" + Csi + "31mX" + Csi + "?1049l" + "Y");

        s.Line(0).Should().Be("PS> Y");
        s.Buffer.CellAt(0, 4).Attribute.Foreground.Should().Be(TerminalColor.FromIndex(2));
    }
}

public class TabAndCharsetTests
{
    private const string Csi = Vt.CSI;
    private const string Esc = Vt.ESC;

    [Fact]
    public void CustomTabStops_AlignColumns()
    {
        var s = Vt.New(30, 3);
        s.Out(Csi + "3g" + Csi + "6G" + Esc + "H" + Csi + "13G" + Esc + "H" + "\r");
        s.Out("a\tb\tc\r\nxx\tyy\tzz");

        s.Line(0).Should().Be("a    b      c");
        s.Line(1).Should().Be("xx   yy     zz");
    }

    [Fact]
    public void Tbc0_ClearsOnlyStopAtCursor()
    {
        var s = Vt.New(30, 2);
        s.Out(Csi + "9G" + Csi + "g" + "\r\tX");

        s.Buffer.CellAt(0, 16).Character.Should().Be('X');
    }

    [Fact]
    public void Cbt_MovesToPreviousStops()
    {
        var s = Vt.New(30, 2);
        s.Out(Csi + "20G" + Csi + "2Z" + "X");

        s.Buffer.CellAt(0, 8).Character.Should().Be('X');
    }

    [Fact]
    public void Tab_PastLastStop_GoesToLastColumn()
    {
        var s = Vt.New(12, 2);
        s.Out("\t\t\tX");

        s.Buffer.CellAt(0, 11).Character.Should().Be('X');
    }

    [Fact]
    public void Ris_RestoresDefaultTabStops()
    {
        var s = Vt.New(20, 2);
        s.Out(Csi + "3g" + Esc + "c" + "\tX");

        s.Buffer.CellAt(0, 8).Character.Should().Be('X');
    }

    [Fact]
    public void DecSpecialGraphics_DrawsBox()
    {
        var s = Vt.New(10, 4);
        s.Out(Esc + "(0" + "lqqk\r\nx  x\r\nmqqj" + Esc + "(B" + " ok");

        s.Line(0).Should().Be("┌──┐");
        s.Line(1).Should().Be("│  │");
        s.Line(2).Should().Be("└──┘ ok");
    }

    [Fact]
    public void ShiftOut_UsesG1Graphics_ShiftInRestores()
    {
        var s = Vt.New(10, 2);
        s.Out(Esc + ")0" + "q\u000Eq\u000Fq");

        s.Line(0).Should().Be("q─q");
    }

    [Fact]
    public void DecSpecialGraphics_UppercaseAndDigitsUnchanged()
    {
        var s = Vt.New(20, 2);
        s.Out(Esc + "(0" + "AZ09 n" + Esc + "(B");

        s.Line(0).Should().Be("AZ09 ┼");
    }

    [Fact]
    public void Decsc_SavesCharsetState()
    {
        var s = Vt.New(10, 2);
        s.Out(Esc + "(0" + Esc + "7" + Esc + "(B" + Esc + "8" + "q");

        s.Line(0).Should().Be("─");
    }

    [Fact]
    public void Rep_RepeatsDashForSeparatorLine()
    {
        var s = Vt.New(20, 2);
        s.Out("-" + Csi + "9b");

        s.Line(0).Should().Be(new string('-', 10));
        s.Buffer.CursorCol.Should().Be(10);
    }

    [Fact]
    public void Rep_RepeatsWideChar()
    {
        var s = Vt.New(20, 2);
        s.Out("中" + Csi + "2b");

        s.Line(0).Should().Be("中中中");
        Vt.AssertWideInvariant(s.Buffer);
    }

    [Fact]
    public void Rep_WithoutPrecedingChar_DoesNothing()
    {
        var s = Vt.New(20, 2);
        s.Out(Csi + "5b" + "x");

        s.Line(0).Should().Be("x");
    }

    [Fact]
    public void Decaln_ResetsMarginsAndHomesCursor()
    {
        var s = Vt.New(3, 3);
        s.Out(Csi + "2;3r" + Csi + "3;3H" + Esc + "#8");

        s.Screen().Should().Be("EEE\nEEE\nEEE");
        s.Buffer.CursorRow.Should().Be(0);
        s.Buffer.CursorCol.Should().Be(0);
        s.Buffer.ScrollTop.Should().Be(0);
        s.Buffer.ScrollBottom.Should().Be(2);
    }

    [Fact]
    public void HpaHprVpr_MoveAndClamp()
    {
        var s = Vt.New(10, 4);
        s.Out(Csi + "99`");
        s.Buffer.CursorCol.Should().Be(9);
        s.Out(Csi + "1`" + Csi + "2a");
        s.Buffer.CursorCol.Should().Be(2);
        s.Out(Csi + "99e");
        s.Buffer.CursorRow.Should().Be(3);
    }
}

public class CombiningAndSnapshotTests
{
    private const string Csi = Vt.CSI;

    [Fact]
    public void Combining_AfterWideChar_AttachesToLeadCell()
    {
        var s = Vt.New();
        s.Out("中\u0301x");

        s.Line(0).Should().Be("中\u0301x");
        s.Buffer.CellAt(0, 0).Combining.Should().Be("\u0301");
        s.Buffer.CellAt(0, 2).Character.Should().Be('x');
    }

    [Fact]
    public void Combining_AtLastColumnWithWrapPending_AttachesToLastCell()
    {
        var s = Vt.New(5, 2);
        s.Out("abcde\u0301X");

        s.Line(0).Should().Be("abcde\u0301");
        s.Line(1).Should().Be("X");
    }

    [Fact]
    public void Combining_AtColumnZero_IsIgnoredSafely()
    {
        var s = Vt.New();
        s.Out("\u0301ab");

        s.Line(0).Should().Be("ab");
    }

    [Fact]
    public void HeartWithVs16_TextPreserved_CursorAdvancesOnce()
    {
        var s = Vt.New();
        s.Out("❤\uFE0F ok");

        s.Line(0).Should().Be("❤\uFE0F ok");
        s.Buffer.CellAt(0, 2).Character.Should().Be('o');
    }

    [Fact]
    public void OverwritingCellWithCombining_DropsOldMark()
    {
        var s = Vt.New();
        s.Out("e\u0301" + Csi + "1G" + "a");

        s.Line(0).Should().Be("a");
        s.Buffer.CellAt(0, 0).Combining.Should().BeNull();
    }

    [Fact]
    public void Snapshot_RoundTripsWideEmojiAndCombining()
    {
        var s = Vt.New(20, 3);
        s.Out("中\U0001F680e\u0301\uE0B0x\r\nnext");
        var snap = s.CreateBufferSnapshot();

        snap.ScreenLines[0].Should().Be("中\U0001F680e\u0301\uE0B0x");

        var t = Vt.New(20, 3);
        t.RestoreBufferSnapshot(snap);

        t.Screen().Should().Be(s.Screen());
        t.Buffer.CellAt(0, 2).Width.Should().Be(2);
        t.Buffer.CellAt(0, 2).LowSurrogate.Should().NotBe('\0');
        Vt.AssertWideInvariant(t.Buffer);
    }

    [Fact]
    public void RestoreSnapshot_WideCharThatDoesNotFit_IsDropped()
    {
        var t = Vt.New(3, 1);
        t.RestoreBufferSnapshot(new TerminalBufferSnapshot
        {
            Cols = 3, Rows = 1, ScreenLines = ["ab中"], ScrollbackLines = [],
        });

        t.Line(0).Should().Be("ab");
        Vt.AssertWideInvariant(t.Buffer);
    }

    [Fact]
    public void RestoreSnapshot_ScrollbackLinesKeepSurrogates()
    {
        var t = Vt.New(10, 2);
        t.RestoreBufferSnapshot(new TerminalBufferSnapshot
        {
            Cols = 10, Rows = 2, ScreenLines = ["", ""], ScrollbackLines = ["\U000F0001 dir"],
        });

        Vt.ScrollbackText(t.Buffer, 0).Should().Be("\U000F0001 dir");
    }
}

public class ResetAndReplyTests
{
    private const string Csi = Vt.CSI;
    private const string Esc = Vt.ESC;

    [Fact]
    public void Ris_ResetsInputModesAndMouse()
    {
        var s = Vt.New();
        s.Out(Csi + "?1h" + Csi + "?2004h" + Csi + "?1000;1002;1003;1006h" + Csi + "5 q" + Esc + "c");

        s.Buffer.ApplicationCursorKeys.Should().BeFalse();
        s.Buffer.BracketedPasteMode.Should().BeFalse();
        s.Buffer.MouseEnabled.Should().BeFalse();
        s.Buffer.MouseSgrExtended.Should().BeFalse();
        s.Buffer.CursorStyle.Should().Be(0);
    }

    [Fact]
    public void Ris_FromAltScreen_ClearsAndKeepsMainScrollback()
    {
        var s = Vt.New(10, 2);
        s.Out("a\r\nb\r\nc");
        s.Out(Csi + "?1049h" + "alt" + Esc + "c");

        s.Buffer.IsAlternateScreen.Should().BeFalse();
        s.Screen().Should().Be("\n");
        s.Buffer.ScrollbackCount.Should().Be(1);
    }

    [Fact]
    public void Decstr_KeepsScreenAndCursor_ResetsMargins()
    {
        var s = Vt.New(10, 4);
        s.Out("abc" + Csi + "2;3r" + Csi + "2;5H" + Csi + "?7l" + Csi + "!p");

        s.Line(0).Should().Be("abc");
        s.Buffer.CursorRow.Should().Be(1);
        s.Buffer.CursorCol.Should().Be(4);
        s.Buffer.ScrollTop.Should().Be(0);
        s.Buffer.ScrollBottom.Should().Be(3);
        s.Buffer.AutoWrapMode.Should().BeTrue();
    }

    [Fact]
    public void Decstr_ResetsSavedCursor()
    {
        var s = Vt.New(10, 4);
        s.Out(Csi + "3;3H" + Esc + "7" + Csi + "!p" + Esc + "8");

        s.Buffer.CursorRow.Should().Be(0);
        s.Buffer.CursorCol.Should().Be(0);
    }

    [Fact]
    public void Da2_ReplyHasSecondaryFormat()
    {
        var s = Vt.New();
        using var cap = new ReplyCapture(s);
        s.Out(Csi + ">c");

        cap.Text.Should().MatchRegex(@"^\u001b\[>\d+;\d+;\d+c$");
    }

    [Fact]
    public void Da1_StillAnsweredAfterDa2()
    {
        var s = Vt.New();
        using var cap = new ReplyCapture(s);
        s.Out(Csi + ">c" + Csi + "c");

        cap.Text.Should().EndWith("\u001b[?1;0c");
    }

    [Fact]
    public void Dsr5AndCpr_InOneChunk_BothAnswered()
    {
        var s = Vt.New();
        using var cap = new ReplyCapture(s);
        s.Out("ab" + Csi + "5n" + Csi + "6n");

        cap.Text.Should().Be("\u001b[0n\u001b[1;3R");
    }

    [Fact]
    public void UnderlineColor_Truecolor_FollowedByFgColor_StillApplied()
    {
        var s = Vt.New();
        s.Out(Csi + "4;58;2;10;20;30;32mX");

        var attr = s.Buffer.CellAt(0, 0).Attribute;
        attr.Flags.Should().Be(CellFlags.Underline);
        attr.Foreground.Should().Be(TerminalColor.FromIndex(2));
    }

    [Fact]
    public void Sgr59_ResetsUnderlineColorOnly()
    {
        var s = Vt.New();
        s.Out(Csi + "1;31m" + Csi + "59mX");

        var attr = s.Buffer.CellAt(0, 0).Attribute;
        attr.Flags.Should().Be(CellFlags.Bold);
        attr.Foreground.Should().Be(TerminalColor.FromIndex(1));
    }

    [Fact]
    public void Sgr21ThenSgr24_RemovesUnderline()
    {
        var s = Vt.New();
        s.Out(Csi + "1;21m" + Csi + "24mX");

        s.Buffer.CellAt(0, 0).Attribute.Flags.Should().Be(CellFlags.Bold);
    }

    [Fact]
    public void Mode1048_SavesAndRestoresCursor()
    {
        var s = Vt.New();
        s.Out(Csi + "2;4H" + Csi + "?1048h" + Csi + "H" + Csi + "?1048l" + "X");

        s.Buffer.CellAt(1, 3).Character.Should().Be('X');
    }

    [Fact]
    public void HugeIlDlIchDchCounts_DoNotHang()
    {
        var s = Vt.New(10, 3);
        s.Out("abc\r\ndef\r\nghi" + Csi + "2;2H" + Csi + "9999@" + Csi + "9999P" + Csi + "9999L" + Csi + "9999M" + Csi + "9999S" + Csi + "9999T");

        // SU 9999 scrolls everything off; the huge counts must be clamped and terminate quickly.
        s.Screen().Should().Be("\n\n");
        s.Buffer.ScrollbackCount.Should().BeLessThanOrEqualTo(3);
        s.Buffer.CursorRow.Should().Be(1);
    }
}
