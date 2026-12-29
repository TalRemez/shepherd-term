using System.Reflection;
using System.Text;
using Cmux.Core.Terminal;
using FluentAssertions;
using Xunit;

// Broad xterm/VT100 conformance tests for the core emulator. Tests assert what a real terminal
// (xterm / Windows Terminal) does. Failing tests are findings and are tagged
// [Trait("Status", "KnownBug")] with a one-line comment describing the defect.
//
// NOTE: C# "\x1b7" would parse as \x1b7 (U+01B7), so ESC is always written as \u001b here.

namespace Cmux.Tests;

internal static class Vt
{
    public const string ESC = "\u001b";
    public const string CSI = "\u001b[";
    public const string BEL = "\u0007";
    public const string ST = "\u001b\\";

    public static TerminalSession New(int cols = 20, int rows = 5) => new("test", cols, rows);

    public static void Out(this TerminalSession s, string text) => s.FeedOutput(Encoding.UTF8.GetBytes(text));

    public static void Out(this TerminalSession s, byte[] bytes) => s.FeedOutput(bytes);

    public static byte[] Hex(string hex) => Convert.FromHexString(hex);

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    public static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    public static string Line(this TerminalSession s, int row) => s.Buffer.GetLineText(row).TrimEnd();

    public static string Screen(this TerminalSession s) =>
        string.Join("\n", Enumerable.Range(0, s.Buffer.Rows).Select(r => s.Line(r)));

    public static void FeedChunked(this TerminalSession s, byte[] data, int chunkSize)
    {
        for (int i = 0; i < data.Length; i += chunkSize)
            s.FeedOutput(data.AsSpan(i, Math.Min(chunkSize, data.Length - i)).ToArray());
    }

    public static void FeedSplitAt(this TerminalSession s, byte[] data, int split)
    {
        s.FeedOutput(data[..split]);
        s.FeedOutput(data[split..]);
    }

    public static string ScrollbackText(TerminalBuffer b, int index)
    {
        var line = b.GetScrollbackLine(index);
        if (line == null) return "<null>";
        var sb = new StringBuilder();
        foreach (var cell in line)
            TerminalBuffer.AppendCellText(sb, cell);
        return sb.ToString().TrimEnd();
    }

    /// <summary>Every wide lead cell must be followed by a continuation cell and vice versa.</summary>
    public static void AssertWideInvariant(TerminalBuffer b)
    {
        for (int r = 0; r < b.Rows; r++)
        {
            for (int c = 0; c < b.Cols; c++)
            {
                var cell = b.CellAt(r, c);
                if (cell.Width == 2)
                {
                    (c + 1 < b.Cols && b.CellAt(r, c + 1).Width == 0).Should()
                        .BeTrue($"wide cell at ({r},{c}) '{cell.Character}' must be followed by a continuation cell");
                }
                else if (cell.Width == 0)
                {
                    (c > 0 && b.CellAt(r, c - 1).Width == 2).Should()
                        .BeTrue($"continuation cell at ({r},{c}) must follow a wide cell");
                }
            }
        }
    }
}

/// <summary>
/// Captures bytes the session writes back to the "ConPTY" (CPR, DA replies) by swapping
/// the private write stream for a temp file.
/// </summary>
internal sealed class ReplyCapture : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"cmux-reply-{Guid.NewGuid():N}.bin");
    private readonly FileStream _writer;

    public ReplyCapture(TerminalSession session)
    {
        _writer = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        typeof(TerminalSession)
            .GetField("_writeStream", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(session, _writer);
    }

    public string Text
    {
        get
        {
            _writer.Flush();
            using var reader = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ms = new MemoryStream();
            reader.CopyTo(ms);
            return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    public void Dispose()
    {
        try { _writer.Dispose(); File.Delete(_path); } catch { /* best effort */ }
    }
}

// ---------------------------------------------------------------------------------------------
// UTF-8 decoding
// ---------------------------------------------------------------------------------------------

public class Utf8DecodingTests
{
    [Theory]
    [InlineData("é", 1)]
    [InlineData("中", 1)]
    [InlineData("中", 2)]
    [InlineData("\U0001F680", 1)]
    [InlineData("\U0001F680", 2)]
    [InlineData("\U0001F680", 3)]
    [InlineData("\U000F0001", 1)]
    [InlineData("\U000F0001", 2)]
    [InlineData("\U000F0001", 3)]
    [InlineData("\uE0B0", 1)]
    [InlineData("\uE0B0", 2)]
    public void MultibyteSequence_SplitAcrossChunks_DecodesCorrectly(string ch, int split)
    {
        var s = Vt.New();
        var bytes = Vt.Utf8("a" + ch + "b");
        s.FeedSplitAt(bytes, 1 + split);

        s.Line(0).Should().Be("a" + ch + "b");
    }

    [Fact]
    public void MixedText_FedOneByteAtATime_MatchesWholeFeed()
    {
        var text = "PS C:\\> \uE0B0 中文 \U0001F680 \U000F0001 ok é";
        var whole = Vt.New(40, 3);
        whole.Out(text);
        var bytewise = Vt.New(40, 3);
        bytewise.FeedChunked(Vt.Utf8(text), 1);

        bytewise.Screen().Should().Be(whole.Screen());
        bytewise.Line(0).Should().Be(text);
    }

    [Fact]
    public void EmojiStraddling4096ByteChunkBoundary_IsDecoded()
    {
        var text = new string('x', 4094) + "\U0001F680" + "END";
        var bytes = Vt.Utf8(text);
        var s = Vt.New(100, 50);
        s.FeedChunked(bytes, 4096);

        var reference = Vt.New(100, 50);
        reference.Out(text);

        s.Screen().Should().Be(reference.Screen());
        s.Screen().Should().Contain("\U0001F680END");
    }

    [Fact]
    public void RandomChunking_OfRealisticConPtyFrame_MatchesWholeFeed()
    {
        var frame = Vt.CSI + "?25l" + Vt.CSI + "2J" + Vt.CSI + "m" + Vt.CSI + "H" + Vt.ESC + "]0;pwsh" + Vt.BEL + Vt.CSI + "?25h" +
                    Vt.CSI + "48;2;0;95;135m" + Vt.CSI + "38;2;255;255;255m C:\\src " + Vt.CSI + "38;2;0;95;135m" + Vt.CSI + "49m\uE0B0" +
                    Vt.CSI + "m \U000F0001 " + Vt.CSI + "93mgit" + Vt.CSI + "m " + Vt.CSI + "90mstatus" + Vt.CSI + "m" + Vt.CSI + "K\r\n" +
                    "On branch main \U0001F680 中文" + Vt.CSI + "K\r\n" + Vt.CSI + "5;3H" + Vt.CSI + "1;31mERR" + Vt.CSI + "m";
        var bytes = Vt.Utf8(frame);

        var reference = Vt.New(40, 6);
        reference.Out(bytes);

        var rng = new Random(1234);
        for (int iter = 0; iter < 50; iter++)
        {
            var s = Vt.New(40, 6);
            int pos = 0;
            while (pos < bytes.Length)
            {
                int n = Math.Min(rng.Next(1, 12), bytes.Length - pos);
                s.Out(bytes[pos..(pos + n)]);
                pos += n;
            }

            s.Screen().Should().Be(reference.Screen(), $"iteration {iter}");
            s.Buffer.CursorRow.Should().Be(reference.Buffer.CursorRow);
            s.Buffer.CursorCol.Should().Be(reference.Buffer.CursorCol);
        }

        reference.Line(0).Should().Be(" C:\\src \uE0B0 \U000F0001 git status");
        reference.Line(1).Should().Be("On branch main \U0001F680 中文");
        reference.Line(4).Should().Be("  ERR");
    }

    [Fact]
    public void TruncatedSequence_DoesNotSwallowFollowingAscii()
    {
        var s = Vt.New();
        s.Out(Vt.Concat(Vt.Hex("E4B8"), Vt.Utf8("AB")));

        s.Line(0).Should().EndWith("AB");
    }

    [Fact]
    public void LeadByteFollowedByLeadByte_SecondSequenceStillDecodes()
    {
        var s = Vt.New();
        s.Out(Vt.Concat(Vt.Hex("E4"), Vt.Utf8("中x")));

        s.Line(0).Should().EndWith("中x");
    }

    [Fact]
    public void EscArrivingMidUtf8Sequence_EscapeSequenceStillApplies()
    {
        var s = Vt.New();
        s.Out(Vt.Concat(Vt.Hex("E2"), Vt.Utf8(Vt.CSI + "31ma")));

        var line = s.Line(0);
        line.Should().EndWith("a");
        int col = line.IndexOf('a');
        s.Buffer.CellAt(0, col).Attribute.Foreground.Should().Be(TerminalColor.FromIndex(1));
    }

    [Trait("Status", "KnownBug")] // VtParser prints stray/overlong/out-of-range bytes as Latin-1/garbage chars (or drops them) instead of U+FFFD
    [Theory]
    [InlineData("80")]          // stray continuation byte
    [InlineData("BF")]          // stray continuation byte
    [InlineData("C0AF")]        // overlong '/'
    [InlineData("C080")]        // overlong NUL
    [InlineData("E080AF")]      // overlong 3-byte '/'
    [InlineData("FF")]          // never valid in UTF-8
    [InlineData("F8888080")]    // 5-byte lead
    [InlineData("F4908080")]    // > U+10FFFF
    [InlineData("EDA080")]      // UTF-16 surrogate encoded in UTF-8
    [InlineData("E4B8")]        // truncated, followed by ASCII
    [InlineData("E21B5B6D")]    // truncated by ESC [ m
    public void InvalidUtf8_RendersReplacementCharacter(string hex)
    {
        var s = Vt.New();
        s.Out(Vt.Concat(Vt.Hex(hex), Vt.Utf8("A")));

        s.Line(0).Should().MatchRegex("^\uFFFD+A$");
    }
}

// ---------------------------------------------------------------------------------------------
// Escape sequence parsing
// ---------------------------------------------------------------------------------------------

public class EscapeSequenceParsingTests
{
    [Fact]
    public void TruecolorCsi_SplitAtEveryBoundary_AppliesColor()
    {
        var bytes = Vt.Utf8(Vt.CSI + "38;2;255;128;0mX");
        for (int split = 1; split < bytes.Length; split++)
        {
            var s = Vt.New();
            s.FeedSplitAt(bytes, split);
            s.Line(0).Should().Be("X", $"split at {split}");
            s.Buffer.CellAt(0, 0).Attribute.Foreground.Should().Be(TerminalColor.FromRgb(255, 128, 0), $"split at {split}");
        }
    }

    [Fact]
    public void CupSplitAtEveryBoundary_MovesCursor()
    {
        var bytes = Vt.Utf8(Vt.CSI + "3;7HZ");
        for (int split = 1; split < bytes.Length; split++)
        {
            var s = Vt.New();
            s.FeedSplitAt(bytes, split);
            s.Buffer.CellAt(2, 6).Character.Should().Be('Z', $"split at {split}");
        }
    }

    [Theory]
    [InlineData("\u001b[<u")]
    [InlineData("\u001b[?u")]
    [InlineData("\u001b[2 q")]
    [InlineData("\u001b[!p")]
    [InlineData("\u001b[?2026h")]
    [InlineData("\u001b[?2026l")]
    [InlineData("\u001b[?9001h")]
    [InlineData("\u001b[?1004h")]
    [InlineData("\u001b[8;30;120t")]
    [InlineData("\u001b[12;34~")]
    [InlineData("\u001b[?2026$p")]
    [InlineData("\u001b[>0q")]
    [InlineData("\u001b]1337;SetMark\u0007")]
    [InlineData("\u001b]1337;SetMark\u001b\\")]
    [InlineData("\u001bP+q544e\u001b\\")]
    [InlineData("\u001bP1$r0m\u001b\\")]
    [InlineData("\u001b_Gf=24;AAAA\u001b\\")]
    [InlineData("\u001b^privacy\u001b\\")]
    [InlineData("\u001bXsos\u001b\\")]
    [InlineData("\u001b(B")]
    [InlineData("\u001b)0")]
    [InlineData("\u001b=")]
    [InlineData("\u001b>")]
    [InlineData("\u001b%G")]
    [InlineData("\u007f")]
    [InlineData("\0")]
    public void IgnoredOrInvisibleSequences_DoNotEatFollowingText(string seq)
    {
        var s = Vt.New();
        s.Out("ab" + seq + "cd");

        s.Line(0).Should().Be("abcd");
        s.Buffer.CursorCol.Should().Be(4);
    }

    [Fact]
    public void DcsSplitAcrossChunks_IsSwallowed()
    {
        var bytes = Vt.Utf8("a" + Vt.ESC + "P1;2|ABCDEF" + Vt.ST + "b");
        for (int split = 1; split < bytes.Length; split++)
        {
            var s = Vt.New();
            s.FeedSplitAt(bytes, split);
            s.Line(0).Should().Be("ab", $"split at {split}");
        }
    }

    [Trait("Status", "KnownBug")] // ProcessDcs treats UTF-8 continuation byte 0x9C as 8-bit ST, so the rest of the DCS payload leaks to screen
    [Fact]
    public void DcsWithUtf8Payload_DoesNotLeakToScreen()
    {
        var s = Vt.New();
        s.Out(Vt.ESC + "Pq✓ payload" + Vt.ST + "AB");

        s.Line(0).Should().Be("AB");
    }

    [Fact]
    public void CanAbortsCsi_FollowingTextPrintedWithDefaultAttributes()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "31\u0018X");

        s.Line(0).Should().Be("X");
        s.Buffer.CellAt(0, 0).Attribute.Foreground.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void C0ControlInsideCsi_IsExecutedAndCsiCompletes()
    {
        var s = Vt.New();
        s.Out("ab" + Vt.CSI + "1\rCX");

        s.Line(0).Should().Be("aX");
    }

    [Fact]
    public void BelInGround_RaisesBellAndPrintsNothing()
    {
        var s = Vt.New();
        int bells = 0;
        s.BellReceived += () => bells++;
        s.Out("a" + Vt.BEL + "b");

        bells.Should().Be(1);
        s.Line(0).Should().Be("ab");
    }

    [Fact]
    public void LongParameterList_AllApplied()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "1;2;3;4;5;7;8;9;22;23;24;25;27;28;29;31;42mX");

        var attr = s.Buffer.CellAt(0, 0).Attribute;
        attr.Flags.Should().Be(CellFlags.None);
        attr.Foreground.Should().Be(TerminalColor.FromIndex(1));
        attr.Background.Should().Be(TerminalColor.FromIndex(2));
    }

    [Trait("Status", "KnownBug")] // VtParser.ParseCsiParams: int.TryParse overflow yields 0 -> default 1, instead of clamping to a large value
    [Fact]
    public void HugeParameter_IsClampedNotTreatedAsDefault()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "99999999999C");

        s.Buffer.CursorCol.Should().Be(19);
    }

    [Trait("Status", "KnownBug")] // TerminalSession.HandleCsi ignores the '>' / '=' prefix: CSI > 1 u (kitty kbd push) is executed as SCORC restore-cursor
    [Theory]
    [InlineData("\u001b[>1u")]
    [InlineData("\u001b[=5;1u")]
    public void PrefixedCsiU_IsNotRestoreCursor(string seq)
    {
        var s = Vt.New();
        s.Out("abc" + seq + "d");

        s.Line(0).Should().Be("abcd");
    }

    [Trait("Status", "KnownBug")] // HandleCsi ignores '>' prefix: CSI > 4;1 m (XTMODKEYS) is applied as SGR underline+bold
    [Fact]
    public void XtModKeys_IsNotTreatedAsSgr()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + ">4;1mX");

        s.Buffer.CellAt(0, 0).Attribute.Flags.Should().Be(CellFlags.None);
    }

    [Trait("Status", "KnownBug")] // HandleCsi ignores intermediates: CSI 1 SP @ (SL) runs ICH, CSI 1 SP A (SR) runs CUU, CSI 1 $ r (DECCARA) runs DECSTBM
    [Theory]
    [InlineData("\u001b[1 @")]
    [InlineData("\u001b[1 A")]
    [InlineData("\u001b[1$r")]
    public void CsiWithIntermediate_IsNotTreatedAsBaseCommand(string seq)
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "3;1Habcef" + Vt.CSI + "4G" + seq + "d");

        s.Line(0).Should().Be("");
        s.Line(1).Should().Be("");
        s.Line(2).Should().Be("abcdf");
    }

    [Trait("Status", "KnownBug")] // ESC ( 0 (DEC Special Graphics) is not implemented; line-drawing chars print as ASCII letters
    [Fact]
    public void DecSpecialGraphics_MapsLineDrawingCharacters()
    {
        var s = Vt.New();
        s.Out(Vt.ESC + "(0lqkx" + Vt.ESC + "(Bq");

        s.Line(0).Should().Be("┌─┐│q");
    }

    [Trait("Status", "KnownBug")] // ESC # 8 (DECALN) is dispatched as final '8' only, i.e. executed as DECRC (restore cursor)
    [Fact]
    public void Decaln_FillsScreenWithE_AndIsNotRestoreCursor()
    {
        var s = Vt.New(4, 2);
        s.Out("ab" + Vt.ESC + "#8");

        s.Line(0).Should().Be("EEEE");
        s.Line(1).Should().Be("EEEE");
    }

    [Fact]
    public void DecscDecrc_RestoresPositionAndAttributes()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "2;3H" + Vt.CSI + "1;32m" + Vt.ESC + "7" + Vt.CSI + "m" + Vt.CSI + "5;10H" + Vt.ESC + "8X");

        s.Buffer.CellAt(1, 2).Character.Should().Be('X');
        s.Buffer.CellAt(1, 2).Attribute.Flags.Should().HaveFlag(CellFlags.Bold);
        s.Buffer.CellAt(1, 2).Attribute.Foreground.Should().Be(TerminalColor.FromIndex(2));
    }
}

// ---------------------------------------------------------------------------------------------
// OSC
// ---------------------------------------------------------------------------------------------

public class OscSequenceTests
{
    [Fact]
    public void Osc0_WithBel_SetsTitleAndPrintsNothing()
    {
        var s = Vt.New();
        s.Out("a" + Vt.ESC + "]0;my title" + Vt.BEL + "b");

        s.Title.Should().Be("my title");
        s.Line(0).Should().Be("ab");
    }

    [Fact]
    public void Osc0_WithSt_PrintsNothing()
    {
        var s = Vt.New();
        s.Out("a" + Vt.ESC + "]0;my title" + Vt.ST + "b");

        s.Line(0).Should().Be("ab");
    }

    [Trait("Status", "KnownBug")] // VtParser.ProcessByte handles ESC as an "anywhere" transition before ProcessOscString runs, so OSC terminated by ESC \ (ST) is never dispatched (title/cwd/notifications lost)
    [Theory]
    [InlineData("0;my title")]
    [InlineData("2;my title")]
    public void OscTerminatedBySt_IsDispatched(string payload)
    {
        var s = Vt.New();
        s.Out(Vt.ESC + "]" + payload + Vt.ST);

        s.Title.Should().Be("my title");
    }

    [Trait("Status", "KnownBug")] // Same root cause: OSC 133 prompt markers terminated by ST are dropped
    [Fact]
    public void Osc133_TerminatedBySt_RaisesPromptMarker()
    {
        var s = Vt.New();
        var markers = new List<char>();
        s.ShellPromptMarker += (m, _) => markers.Add(m);
        s.Out(Vt.ESC + "]133;A" + Vt.ST);

        markers.Should().Equal('A');
    }

    [Fact]
    public void OscTitle_SplitAtEveryBoundary_SetsTitle()
    {
        var bytes = Vt.Utf8("a" + Vt.ESC + "]2;hello world" + Vt.BEL + "b");
        for (int split = 1; split < bytes.Length; split++)
        {
            var s = Vt.New();
            s.FeedSplitAt(bytes, split);
            s.Title.Should().Be("hello world", $"split at {split}");
            s.Line(0).Should().Be("ab", $"split at {split}");
        }
    }

    [Trait("Status", "KnownBug")] // VtParser only decodes UTF-8 in Ground state; OSC payload bytes are appended as Latin-1 chars (mojibake)
    [Fact]
    public void OscTitle_WithUtf8_IsDecoded()
    {
        var s = Vt.New();
        s.Out(Vt.ESC + "]0;José 中文" + Vt.BEL);

        s.Title.Should().Be("José 中文");
    }

    [Trait("Status", "KnownBug")] // VtParser.ProcessOscString treats UTF-8 continuation byte 0x9C (e.g. in '✓' E2 9C 93) as 8-bit ST, ending the OSC early and printing the rest of the title as text
    [Fact]
    public void OscTitle_ContainingCheckmark_DoesNotLeakOntoScreen()
    {
        var s = Vt.New();
        s.Out(Vt.ESC + "]0;✓ done" + Vt.BEL + "X");

        s.Line(0).Should().Be("X");
        s.Title.Should().Be("✓ done");
    }

    [Trait("Status", "KnownBug")] // OSC payload is not UTF-8 decoded, so OSC 7 working directory with non-ASCII chars is garbled
    [Fact]
    public void Osc7_WithNonAsciiPath_IsDecoded()
    {
        var s = Vt.New();
        s.Out(Vt.ESC + "]7;C:\\Users\\José" + Vt.BEL);

        s.WorkingDirectory.Should().Be("C:\\Users\\José");
    }

    [Trait("Status", "KnownBug")] // OscHandler treats ConEmu OSC 9;9 (cwd, emitted by oh-my-posh) and OSC 9;4 (progress) as desktop notifications
    [Theory]
    [InlineData("9;9;\"C:\\src\"")]
    [InlineData("9;4;1;50")]
    public void ConEmuOsc9Subcommands_AreNotNotifications(string payload)
    {
        var s = Vt.New();
        int notifications = 0;
        s.NotificationReceived += (_, _, _) => notifications++;
        s.Out(Vt.ESC + "]" + payload + Vt.BEL);

        notifications.Should().Be(0);
    }

    [Fact]
    public void Osc133_RaisesPromptMarker()
    {
        var s = Vt.New();
        var markers = new List<char>();
        s.ShellPromptMarker += (m, _) => markers.Add(m);
        s.Out(Vt.ESC + "]133;A" + Vt.BEL + "PS> " + Vt.ESC + "]133;B" + Vt.BEL);

        markers.Should().Equal('A', 'B');
        s.Line(0).Should().Be("PS>");
    }
}

// ---------------------------------------------------------------------------------------------
// Things ConPTY emits
// ---------------------------------------------------------------------------------------------

public class ConPtyOutputTests
{
    [Fact]
    public void ConPtyStartupSequence_LeavesCleanScreen()
    {
        var s = Vt.New();
        s.Out("garbage");
        s.Out(Vt.CSI + "?9001h" + Vt.CSI + "?1004h" + Vt.CSI + "?25l" + Vt.CSI + "2J" + Vt.CSI + "m" + Vt.CSI + "H" +
              Vt.ESC + "]0;C:\\Program Files\\PowerShell\\7\\pwsh.exe" + Vt.BEL + Vt.CSI + "?25h");

        s.Screen().Trim().Should().BeEmpty();
        s.Buffer.CursorRow.Should().Be(0);
        s.Buffer.CursorCol.Should().Be(0);
        s.Buffer.CursorVisible.Should().BeTrue();
        s.Title.Should().Be("C:\\Program Files\\PowerShell\\7\\pwsh.exe");
    }

    [Fact]
    public void CursorVisibility_Toggles()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "?25l");
        s.Buffer.CursorVisible.Should().BeFalse();
        s.Out(Vt.CSI + "?25h");
        s.Buffer.CursorVisible.Should().BeTrue();
    }

    [Fact]
    public void HomeAndEraseLine()
    {
        var s = Vt.New();
        s.Out("hello world" + Vt.CSI + "H" + Vt.CSI + "6C" + Vt.CSI + "K");

        s.Line(0).Should().Be("hello");
        s.Buffer.CursorCol.Should().Be(6);
    }

    [Fact]
    public void EmptySgr_ResetsAttributes()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "1;4;31;44mA" + Vt.CSI + "mB");

        var b = s.Buffer.CellAt(0, 1).Attribute;
        b.Flags.Should().Be(CellFlags.None);
        b.Foreground.IsDefault.Should().BeTrue();
        b.Background.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void Ech_ErasesWithoutMovingCursor()
    {
        var s = Vt.New();
        s.Out("abcdefghij" + Vt.CSI + "3G" + Vt.CSI + "5X");

        s.Line(0).Should().Be("ab     hij");
        s.Buffer.CursorCol.Should().Be(2);
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.EraseInDisplay(3) also clears the visible screen; xterm ED 3 only erases scrollback
    [Fact]
    public void Ed3_ClearsScrollbackOnly()
    {
        var s = Vt.New(10, 2);
        s.Out("l0\r\nl1\r\nl2\r\nl3");
        s.Buffer.ScrollbackCount.Should().Be(2);

        s.Out(Vt.CSI + "3J");

        s.Buffer.ScrollbackCount.Should().Be(0);
        s.Line(0).Should().Be("l2");
        s.Line(1).Should().Be("l3");
    }

    [Fact]
    public void SynchronizedUpdate_ContentIsApplied()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "?2026h" + Vt.CSI + "Hframe" + Vt.CSI + "?2026l");

        s.Line(0).Should().Be("frame");
    }

    [Fact]
    public void FullScreenRepaintWithAbsoluteCup_ProducesExactLines()
    {
        var s = Vt.New(10, 4);
        s.Out("xxxxxxxxxx\r\nyyyyyyyyyy\r\nzzzzzzzzzz\r\nwwwwwwwwww");
        s.Out(Vt.CSI + "?25l" + Vt.CSI + "1;1Hone" + Vt.CSI + "K" + Vt.CSI + "2;1Htwo" + Vt.CSI + "K" +
              Vt.CSI + "3;1H" + Vt.CSI + "K" + Vt.CSI + "4;1Hfour" + Vt.CSI + "K" + Vt.CSI + "1;4H" + Vt.CSI + "?25h");

        s.Screen().Should().Be("one\ntwo\n\nfour");
        s.Buffer.CursorRow.Should().Be(0);
        s.Buffer.CursorCol.Should().Be(3);
    }

    [Fact]
    public void ExactlyFullLineThenCrLf_DoesNotProduceBlankLine()
    {
        var s = Vt.New();
        s.Out(new string('a', 20) + "\r\nB");

        s.Line(1).Should().Be("B");
        s.Line(2).Should().Be("");
    }

    [Fact]
    public void FullLineThenMoreText_Autowraps()
    {
        var s = Vt.New();
        s.Out(new string('a', 20) + "bc");

        s.Line(0).Should().Be(new string('a', 20));
        s.Line(1).Should().Be("bc");
    }

    [Trait("Status", "KnownBug")] // Erase/scroll operations fill with TerminalCell.Empty (default bg); xterm/WT use the current SGR background (BCE)
    [Theory]
    [InlineData("\u001b[K", 0, 5)]
    [InlineData("\u001b[5X", 0, 4)]
    [InlineData("\u001b[2J", 3, 3)]
    [InlineData("\u001b[J", 2, 2)]
    [InlineData("\n\n\n\n\n", 4, 5)]
    [InlineData("\u001b[2@", 0, 1)]
    [InlineData("\u001b[L", 0, 5)]
    public void Erase_UsesCurrentBackgroundColor(string seq, int row, int col)
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "44m" + seq);

        s.Buffer.CellAt(row, col).Attribute.Background.Should().Be(TerminalColor.FromIndex(4));
    }
}

// ---------------------------------------------------------------------------------------------
// Cursor movement
// ---------------------------------------------------------------------------------------------

public class CursorMovementTests
{
    [Theory]
    [InlineData("\u001b[99;99H", 4, 19)]
    [InlineData("\u001b[0;0H", 0, 0)]
    [InlineData("\u001b[H", 0, 0)]
    [InlineData("\u001b[3;7H", 2, 6)]
    [InlineData("\u001b[3;7f", 2, 6)]
    [InlineData("\u001b[;5H", 0, 4)]
    [InlineData("\u001b[4H", 3, 0)]
    public void Cup_PositionsAndClamps(string seq, int row, int col)
    {
        var s = Vt.New();
        s.Out(seq);

        s.Buffer.CursorRow.Should().Be(row);
        s.Buffer.CursorCol.Should().Be(col);
    }

    [Theory]
    [InlineData("\u001b[99G", 2, 19)]
    [InlineData("\u001b[G", 2, 0)]
    [InlineData("\u001b[5G", 2, 4)]
    [InlineData("\u001b[99d", 4, 5)]
    [InlineData("\u001b[1d", 0, 5)]
    [InlineData("\u001b[99A", 0, 5)]
    [InlineData("\u001b[99B", 4, 5)]
    [InlineData("\u001b[99C", 2, 19)]
    [InlineData("\u001b[99D", 2, 0)]
    [InlineData("\u001b[A", 1, 5)]
    [InlineData("\u001b[0B", 3, 5)]
    [InlineData("\u001b[2E", 4, 0)]
    [InlineData("\u001b[2F", 0, 0)]
    public void RelativeAndAbsoluteMoves_Clamp(string seq, int row, int col)
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "3;6H" + seq);

        s.Buffer.CursorRow.Should().Be(row);
        s.Buffer.CursorCol.Should().Be(col);
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.MoveCursorUp clamps to ScrollTop even when the cursor is above the region, pulling it DOWN into the region
    [Fact]
    public void Cuu_AboveScrollRegion_ClampsAtTopOfScreen()
    {
        var s = Vt.New(20, 10);
        s.Out(Vt.CSI + "3;5r" + Vt.CSI + "1;1H" + Vt.CSI + "A");

        s.Buffer.CursorRow.Should().Be(0);
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.MoveCursorDown clamps to ScrollBottom even when cursor is below the region, pulling it UP
    [Fact]
    public void Cud_BelowScrollRegion_ClampsAtBottomOfScreen()
    {
        var s = Vt.New(20, 10);
        s.Out(Vt.CSI + "2;4r" + Vt.CSI + "8;1H" + Vt.CSI + "B");

        s.Buffer.CursorRow.Should().Be(8);
    }

    [Fact]
    public void Cuu_InsideScrollRegion_StopsAtTopMargin()
    {
        var s = Vt.New(20, 10);
        s.Out(Vt.CSI + "3;8r" + Vt.CSI + "5;1H" + Vt.CSI + "10A");

        s.Buffer.CursorRow.Should().Be(2);
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.MoveCursorTo ignores OriginMode; CUP should be relative to the top margin
    [Fact]
    public void OriginMode_CupIsRelativeToTopMargin()
    {
        var s = Vt.New(20, 10);
        s.Out(Vt.CSI + "3;8r" + Vt.CSI + "?6h" + Vt.CSI + "1;1H");

        s.Buffer.CursorRow.Should().Be(2);
    }

    [Trait("Status", "KnownBug")] // MoveCursorTo ignores OriginMode; CUP should clamp to the bottom margin
    [Fact]
    public void OriginMode_CupClampsToBottomMargin()
    {
        var s = Vt.New(20, 10);
        s.Out(Vt.CSI + "2;4r" + Vt.CSI + "?6h" + Vt.CSI + "99;1H");

        s.Buffer.CursorRow.Should().Be(3);
    }

    [Trait("Status", "KnownBug")] // DECSTBM always homes to (0,0); with DECOM set it must home to the top margin
    [Fact]
    public void OriginMode_DecstbmHomesToTopMargin()
    {
        var s = Vt.New(20, 10);
        s.Out(Vt.CSI + "?6h" + Vt.CSI + "3;8r");

        s.Buffer.CursorRow.Should().Be(2);
        s.Buffer.CursorCol.Should().Be(0);
    }

    [Trait("Status", "KnownBug")] // Setting DECOM (CSI ? 6 h) must home the cursor to the top-left of the margins; HandleMode only sets the flag
    [Fact]
    public void SettingOriginMode_HomesCursor()
    {
        var s = Vt.New(20, 10);
        s.Out(Vt.CSI + "3;8r" + Vt.CSI + "5;5H" + Vt.CSI + "?6h");

        s.Buffer.CursorRow.Should().Be(2);
        s.Buffer.CursorCol.Should().Be(0);
    }

    [Fact]
    public void WritingExactlyColsChars_SetsWrapPending_NextCharWraps()
    {
        var s = Vt.New();
        s.Out(new string('a', 20));
        s.Buffer.CursorRow.Should().Be(0);
        s.Buffer.CursorCol.Should().Be(19);

        s.Out("X");
        s.Buffer.CellAt(1, 0).Character.Should().Be('X');
        s.Buffer.CellAt(0, 19).Character.Should().Be('a');
    }

    [Fact]
    public void WrapPending_ThenCr_OverwritesSameLine()
    {
        var s = Vt.New();
        s.Out(new string('a', 20) + "\rX");

        s.Line(0).Should().Be("X" + new string('a', 19));
        s.Line(1).Should().Be("");
    }

    [Fact]
    public void WrapPending_ThenLf_MovesDownSameColumn()
    {
        var s = Vt.New();
        s.Out(new string('a', 20) + "\nX");

        s.Buffer.CellAt(1, 19).Character.Should().Be('X');
        s.Line(2).Should().Be("");
    }

    [Fact]
    public void WrapPending_ThenCub_MovesFromLastColumn()
    {
        var s = Vt.New();
        s.Out(new string('a', 20) + Vt.CSI + "DX");

        s.Line(0).Should().Be(new string('a', 18) + "Xa");
        s.Line(1).Should().Be("");
    }

    [Fact]
    public void WrapPending_ThenBackspace_MovesFromLastColumn()
    {
        var s = Vt.New();
        s.Out(new string('a', 20) + "\bX");

        s.Line(0).Should().Be(new string('a', 18) + "Xa");
        s.Line(1).Should().Be("");
    }

    [Fact]
    public void WrapPending_ThenSgr_StillWraps()
    {
        var s = Vt.New();
        s.Out(new string('a', 20) + Vt.CSI + "31mX");

        s.Buffer.CellAt(1, 0).Character.Should().Be('X');
    }

    [Fact]
    public void Backspace_AtColumnZero_StaysPut()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "2;1H\b\bX");

        s.Buffer.CellAt(1, 0).Character.Should().Be('X');
        s.Line(0).Should().Be("");
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.RestoreCursor (and SwitchToMainScreen) do not clear _wrapPending, so the next char wraps to the wrong line (oh-my-posh rprompt ending at last column)
    [Fact]
    public void WrapPending_ThenDecrc_NextCharGoesToRestoredPosition()
    {
        var s = Vt.New();
        s.Out("abc" + Vt.ESC + "7" + Vt.CSI + "16G12:00" + Vt.ESC + "8x");

        s.Buffer.CellAt(0, 3).Character.Should().Be('x');
        s.Line(0).Should().Be("abcx" + new string(' ', 11) + "12:00");
        s.Line(1).Should().Be("");
    }

    [Fact]
    public void AutowrapOff_LastColumnIsOverwritten()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "?7l" + new string('a', 19) + "XYZ");

        s.Line(0).Should().Be(new string('a', 19) + "Z");
        s.Line(1).Should().Be("");
    }

    [Theory]
    [InlineData("\tX", 8)]
    [InlineData("abc\tX", 8)]
    [InlineData("abcdefgh\tX", 16)]
    [InlineData("\t\t\t\tX", 19)]
    public void Tab_MovesToNextDefaultStop(string text, int col)
    {
        var s = Vt.New();
        s.Out(text);

        s.Buffer.CellAt(0, col).Character.Should().Be('X');
    }

    [Fact]
    public void Tab_DoesNotEraseCellsItSkips()
    {
        var s = Vt.New();
        s.Out("abcdefghij\r\tX");

        s.Line(0).Should().Be("abcdefghXj");
    }

    [Trait("Status", "KnownBug")] // ESC H (HTS) is not implemented; Tab() uses fixed 8-column stops
    [Fact]
    public void Hts_SetsCustomTabStop()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "3g" + Vt.CSI + "4G" + Vt.ESC + "H\r\tX");

        s.Buffer.CellAt(0, 3).Character.Should().Be('X');
    }

    [Trait("Status", "KnownBug")] // CSI 3 g (TBC clear all tab stops) is not implemented
    [Fact]
    public void Tbc_ClearsAllTabStops()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "3g\tX");

        s.Buffer.CellAt(0, 19).Character.Should().Be('X');
    }

    [Trait("Status", "KnownBug")] // HandleCsi lacks CBT (Z), CHT (I), HPA (`), HPR (a), VPR (e); they are silently ignored
    [Theory]
    [InlineData("\u001b[12G\u001b[Z", 0, 8)]
    [InlineData("\u001b[2I", 0, 16)]
    [InlineData("\u001b[5`", 0, 4)]
    [InlineData("\u001b[3a", 0, 3)]
    [InlineData("\u001b[2e", 2, 0)]
    public void UnimplementedCursorCsi(string seq, int row, int col)
    {
        var s = Vt.New();
        s.Out(seq);

        s.Buffer.CursorRow.Should().Be(row);
        s.Buffer.CursorCol.Should().Be(col);
    }

    [Trait("Status", "KnownBug")] // CSI b (REP, repeat preceding graphic char) not implemented
    [Fact]
    public void Rep_RepeatsPrecedingCharacter()
    {
        var s = Vt.New();
        s.Out("a" + Vt.CSI + "3b");

        s.Line(0).Should().Be("aaaa");
    }

    [Trait("Status", "KnownBug")] // RestoreCursor does not clamp the saved position after a resize; cursor ends up outside the grid
    [Fact]
    public void DecrcAfterShrink_ClampsCursorToNewBounds()
    {
        var s = Vt.New(20, 10);
        s.Out(Vt.CSI + "9;15H" + Vt.ESC + "7");
        s.Resize(10, 5);
        s.Out(Vt.ESC + "8");

        s.Buffer.CursorRow.Should().BeLessThan(5);
        s.Buffer.CursorCol.Should().BeLessThan(10);
    }

    [Fact]
    public void DecrcWithoutSave_HomesCursor()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "3;3H" + Vt.ESC + "8");

        s.Buffer.CursorRow.Should().Be(0);
        s.Buffer.CursorCol.Should().Be(0);
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer._savedAttribute starts as default(TerminalAttribute) whose colors have IsDefault=false, i.e. black-on-black: DECRC/SCORC (or misrouted CSI > 1 u / ESC # 8) before any save makes all following text invisible
    [Fact]
    public void DecrcWithoutSave_UsesDefaultColors()
    {
        var s = Vt.New();
        s.Out(Vt.ESC + "8X");

        var attr = s.Buffer.CellAt(0, 0).Attribute;
        attr.Foreground.IsDefault.Should().BeTrue();
        attr.Background.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void ScoscScorc_SaveAndRestore()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "2;5H" + Vt.CSI + "s" + Vt.CSI + "H" + Vt.CSI + "uX");

        s.Buffer.CellAt(1, 4).Character.Should().Be('X');
    }
}

// ---------------------------------------------------------------------------------------------
// Erase / insert / delete
// ---------------------------------------------------------------------------------------------

public class EraseInsertDeleteTests
{
    private static TerminalSession Filled()
    {
        var s = Vt.New(10, 3);
        s.Out("0123456789abcdefghijABCDEFGHIJ");
        return s;
    }

    [Theory]
    [InlineData(0, "0123456789\nabcde\n")]
    [InlineData(1, "\n      ghij\nABCDEFGHIJ")]
    [InlineData(2, "\n\n")]
    public void Ed_Modes(int mode, string expected)
    {
        var s = Filled();
        s.Out(Vt.CSI + "2;6H" + Vt.CSI + mode + "J");

        s.Screen().Should().Be(expected);
        s.Buffer.CursorRow.Should().Be(1);
        s.Buffer.CursorCol.Should().Be(5);
    }

    [Theory]
    [InlineData(0, "abcde")]
    [InlineData(1, "      ghij")]
    [InlineData(2, "")]
    public void El_Modes(int mode, string expected)
    {
        var s = Filled();
        s.Out(Vt.CSI + "2;6H" + Vt.CSI + mode + "K");

        s.Line(1).Should().Be(expected);
        s.Line(0).Should().Be("0123456789");
        s.Line(2).Should().Be("ABCDEFGHIJ");
    }

    [Fact]
    public void Ech_BeyondEndOfLine_Clamps()
    {
        var s = Filled();
        s.Out(Vt.CSI + "1;8H" + Vt.CSI + "99X");

        s.Line(0).Should().Be("0123456");
        s.Line(1).Should().Be("abcdefghij");
    }

    [Fact]
    public void Ich_ShiftsRightAndDropsOverflow()
    {
        var s = Filled();
        s.Out(Vt.CSI + "1;3H" + Vt.CSI + "2@");

        s.Line(0).Should().Be("01  234567");
        s.Line(1).Should().Be("abcdefghij");
    }

    [Fact]
    public void Dch_ShiftsLeftAndBlanksEnd()
    {
        var s = Filled();
        s.Out(Vt.CSI + "1;3H" + Vt.CSI + "2P");

        s.Line(0).Should().Be("01456789");
        s.Line(1).Should().Be("abcdefghij");
    }

    [Fact]
    public void Dch_MoreThanRemaining_ClearsToEnd()
    {
        var s = Filled();
        s.Out(Vt.CSI + "1;3H" + Vt.CSI + "99P");

        s.Line(0).Should().Be("01");
    }

    private static TerminalSession SixLines()
    {
        var s = Vt.New(10, 6);
        s.Out("L0\r\nL1\r\nL2\r\nL3\r\nL4\r\nL5");
        return s;
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.InsertLines temporarily sets ScrollBottom = Rows-1, ignoring the scroll region bottom margin
    [Fact]
    public void Il_InsideScrollRegion_OnlyShiftsRegion()
    {
        var s = SixLines();
        s.Out(Vt.CSI + "2;4r" + Vt.CSI + "2;1H" + Vt.CSI + "L");

        s.Screen().Should().Be("L0\n\nL1\nL2\nL4\nL5");
    }

    [Fact]
    public void Dl_InsideScrollRegion_OnlyShiftsRegion()
    {
        var s = SixLines();
        s.Out(Vt.CSI + "2;4r" + Vt.CSI + "2;1H" + Vt.CSI + "M");

        s.Screen().Should().Be("L0\nL2\nL3\n\nL4\nL5");
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.DeleteLines does not check that the cursor is inside the scroll region; it blanks the bottom-margin line
    [Fact]
    public void Dl_CursorBelowScrollRegion_DoesNothing()
    {
        var s = SixLines();
        s.Out(Vt.CSI + "2;4r" + Vt.CSI + "6;1H" + Vt.CSI + "M");

        s.Screen().Should().Be("L0\nL1\nL2\nL3\nL4\nL5");
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.InsertLines does not check that the cursor is inside the scroll region
    [Fact]
    public void Il_CursorAboveScrollRegion_DoesNothing()
    {
        var s = SixLines();
        s.Out(Vt.CSI + "3;5r" + Vt.CSI + "1;1H" + Vt.CSI + "L");

        s.Screen().Should().Be("L0\nL1\nL2\nL3\nL4\nL5");
    }

    [Trait("Status", "KnownBug")] // IL/DL must move the cursor to column 1 (VT/xterm); InsertLines/DeleteLines leave CursorCol unchanged
    [Theory]
    [InlineData("L")]
    [InlineData("M")]
    public void IlDl_MoveCursorToColumnZero(string final)
    {
        var s = SixLines();
        s.Out(Vt.CSI + "2;5H" + Vt.CSI + final);

        s.Buffer.CursorCol.Should().Be(0);
    }

    [Fact]
    public void Il_CountLargerThanRegion_ClearsRegion()
    {
        var s = SixLines();
        s.Out(Vt.CSI + "3;1H" + Vt.CSI + "99L");

        s.Screen().Should().Be("L0\nL1\n\n\n\n");
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.InsertChars is not wide-char aware: inserting inside a wide char leaves an orphaned lead/continuation cell
    [Fact]
    public void Ich_InsideWideChar_LeavesNoHalfGlyph()
    {
        var s = Vt.New();
        s.Out("a中b" + Vt.CSI + "3G" + Vt.CSI + "@");

        Vt.AssertWideInvariant(s.Buffer);
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.DeleteChars is not wide-char aware: deleting a wide char's lead leaves an orphaned continuation cell (text vanishes)
    [Fact]
    public void Dch_OnWideCharLead_LeavesNoHalfGlyph()
    {
        var s = Vt.New();
        s.Out("a中b" + Vt.CSI + "2G" + Vt.CSI + "P");

        Vt.AssertWideInvariant(s.Buffer);
        s.Line(0).Should().Be("a b");
    }

    [Trait("Status", "KnownBug")] // EraseInLine is not wide-char aware: erasing from a continuation cell leaves a wide lead with no continuation
    [Fact]
    public void El_FromContinuationCell_LeavesNoHalfGlyph()
    {
        var s = Vt.New();
        s.Out("a中b" + Vt.CSI + "3G" + Vt.CSI + "K");

        Vt.AssertWideInvariant(s.Buffer);
    }

    [Trait("Status", "KnownBug")] // EraseChars is not wide-char aware: erasing only the lead leaves an orphaned continuation cell
    [Fact]
    public void Ech_OnWideCharLead_LeavesNoHalfGlyph()
    {
        var s = Vt.New();
        s.Out("a中b" + Vt.CSI + "2G" + Vt.CSI + "X");

        Vt.AssertWideInvariant(s.Buffer);
        s.Line(0).Should().Be("a  b");
    }

    [Fact]
    public void WritingNarrowOverWideLead_BlanksContinuation()
    {
        var s = Vt.New();
        s.Out("中b" + Vt.CSI + "1Gx");

        Vt.AssertWideInvariant(s.Buffer);
        s.Line(0).Should().Be("x b");
    }

    [Fact]
    public void WritingWideOverwritingTwoWideHalves_BlanksBothOrphans()
    {
        var s = Vt.New();
        s.Out("中文" + Vt.CSI + "2G日");

        Vt.AssertWideInvariant(s.Buffer);
        s.Line(0).Should().Be(" 日");
    }

    [Fact]
    public void InsertMode_ShiftsExistingText()
    {
        var s = Vt.New();
        s.Out("abef" + Vt.CSI + "3G" + Vt.CSI + "4hcd" + Vt.CSI + "4lX");

        s.Line(0).Should().Be("abcdXf");
    }
}

// ---------------------------------------------------------------------------------------------
// SGR
// ---------------------------------------------------------------------------------------------

public class SgrTests
{
    private static TerminalAttribute AttrAfter(string sgr)
    {
        var s = Vt.New();
        s.Out(sgr + "X");
        return s.Buffer.CellAt(0, 0).Attribute;
    }

    [Theory]
    [InlineData(1, 22, CellFlags.Bold)]
    [InlineData(2, 22, CellFlags.Dim)]
    [InlineData(3, 23, CellFlags.Italic)]
    [InlineData(4, 24, CellFlags.Underline)]
    [InlineData(5, 25, CellFlags.Blink)]
    [InlineData(7, 27, CellFlags.Inverse)]
    [InlineData(8, 28, CellFlags.Hidden)]
    [InlineData(9, 29, CellFlags.Strikethrough)]
    public void SetAndReset_Flags(int set, int reset, CellFlags flag)
    {
        AttrAfter(Vt.CSI + set + "m").Flags.Should().Be(flag);
        AttrAfter(Vt.CSI + set + "m" + Vt.CSI + reset + "m").Flags.Should().Be(CellFlags.None);
    }

    [Fact]
    public void Sgr22_ResetsBoldAndDimTogether()
    {
        AttrAfter(Vt.CSI + "1;2;3m" + Vt.CSI + "22m").Flags.Should().Be(CellFlags.Italic);
    }

    [Theory]
    [InlineData(30, 0)]
    [InlineData(31, 1)]
    [InlineData(37, 7)]
    [InlineData(90, 8)]
    [InlineData(91, 9)]
    [InlineData(97, 15)]
    public void Foreground_16Colors(int code, int index)
    {
        AttrAfter(Vt.CSI + code + "m").Foreground.Should().Be(TerminalColor.FromIndex(index));
    }

    [Theory]
    [InlineData(40, 0)]
    [InlineData(44, 4)]
    [InlineData(47, 7)]
    [InlineData(100, 8)]
    [InlineData(107, 15)]
    public void Background_16Colors(int code, int index)
    {
        AttrAfter(Vt.CSI + code + "m").Background.Should().Be(TerminalColor.FromIndex(index));
    }

    [Fact]
    public void Sgr39And49_RestoreDefaults()
    {
        var a = AttrAfter(Vt.CSI + "31;44m" + Vt.CSI + "39;49m");
        a.Foreground.IsDefault.Should().BeTrue();
        a.Background.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void Indexed256_ForegroundAndBackground()
    {
        var a = AttrAfter(Vt.CSI + "38;5;208;48;5;236m");
        a.Foreground.Should().Be(TerminalColor.FromIndex(208));
        a.Background.Should().Be(TerminalColor.FromIndex(236));
    }

    [Fact]
    public void Truecolor_ForegroundAndBackground()
    {
        var a = AttrAfter(Vt.CSI + "38;2;1;2;3;48;2;250;251;252m");
        a.Foreground.Should().Be(TerminalColor.FromRgb(1, 2, 3));
        a.Background.Should().Be(TerminalColor.FromRgb(250, 251, 252));
    }

    [Fact]
    public void CombinedParams_InOneSequence()
    {
        var a = AttrAfter(Vt.CSI + "1;38;2;10;20;30;48;5;196;4m");
        a.Flags.Should().Be(CellFlags.Bold | CellFlags.Underline);
        a.Foreground.Should().Be(TerminalColor.FromRgb(10, 20, 30));
        a.Background.Should().Be(TerminalColor.FromIndex(196));
    }

    [Fact]
    public void ZeroInMiddle_ResetsPreviousParams()
    {
        var a = AttrAfter(Vt.CSI + "1;31;0;3m");
        a.Flags.Should().Be(CellFlags.Italic);
        a.Foreground.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void EmptyLeadingParam_IsTreatedAsZero()
    {
        var a = AttrAfter(Vt.CSI + "31m" + Vt.CSI + ";1m");
        a.Flags.Should().Be(CellFlags.Bold);
        a.Foreground.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void TruncatedExtendedColor_DoesNotSwallowText()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "38;5mab");

        s.Line(0).Should().Be("ab");
    }

    [Fact]
    public void BlackOnColoredBackground_IsStoredAsSuch()
    {
        // oh-my-posh segments commonly use black text on colored background.
        var a = AttrAfter(Vt.CSI + "30;48;2;0;135;175m");
        a.Foreground.Should().Be(TerminalColor.FromIndex(0));
        a.Background.Should().Be(TerminalColor.FromRgb(0, 135, 175));
    }

    [Trait("Status", "KnownBug")] // VtParser.ParseCsiParams splits only on ';' so colon subparams ("38:2::r:g:b") parse as 0 = SGR reset
    [Theory]
    [InlineData("\u001b[38:2::255:0:0m")]
    [InlineData("\u001b[38:2:255:0:0m")]
    public void ColonTruecolor_IsApplied(string seq)
    {
        AttrAfter(seq).Foreground.Should().Be(TerminalColor.FromRgb(255, 0, 0));
    }

    [Trait("Status", "KnownBug")] // Colon subparam "38:5:196" parses as 0 (SGR reset) instead of indexed color
    [Fact]
    public void ColonIndexedColor_IsApplied()
    {
        AttrAfter(Vt.CSI + "38:5:196m").Foreground.Should().Be(TerminalColor.FromIndex(196));
    }

    [Trait("Status", "KnownBug")] // "4:3" (curly underline) parses as 0 -> resets bold/colors instead of setting underline
    [Fact]
    public void CurlyUnderline_SetsUnderline_AndKeepsOtherAttributes()
    {
        var a = AttrAfter(Vt.CSI + "1;31m" + Vt.CSI + "4:3m");
        a.Flags.Should().HaveFlag(CellFlags.Underline);
        a.Flags.Should().HaveFlag(CellFlags.Bold);
        a.Foreground.Should().Be(TerminalColor.FromIndex(1));
    }

    [Trait("Status", "KnownBug")] // SGR 58 (underline color) not consumed: its ";2;r;g;b" args are applied as Dim and SGR 0 (reset)
    [Fact]
    public void UnderlineColor58_DoesNotClobberOtherAttributes()
    {
        var a = AttrAfter(Vt.CSI + "1;31m" + Vt.CSI + "58;2;255;0;0m");
        a.Flags.Should().Be(CellFlags.Bold);
        a.Foreground.Should().Be(TerminalColor.FromIndex(1));
    }

    [Trait("Status", "KnownBug")] // SGR 58;5;N (indexed underline color) not consumed: the index is applied as an SGR code
    [Fact]
    public void UnderlineColor58Indexed_DoesNotClobberOtherAttributes()
    {
        var a = AttrAfter(Vt.CSI + "32m" + Vt.CSI + "58;5;1m");
        a.Flags.Should().Be(CellFlags.None);
        a.Foreground.Should().Be(TerminalColor.FromIndex(2));
    }

    [Trait("Status", "KnownBug")] // SGR 21 is doubly-underlined in xterm/WT (ECMA-48); HandleSgr treats it as "bold off"
    [Fact]
    public void Sgr21_IsDoubleUnderline()
    {
        AttrAfter(Vt.CSI + "21m").Flags.Should().HaveFlag(CellFlags.Underline);
    }

    [Fact]
    public void AttributesApplyOnlyToSubsequentCells()
    {
        var s = Vt.New();
        s.Out("a" + Vt.CSI + "1mb" + Vt.CSI + "22mc");

        s.Buffer.CellAt(0, 0).Attribute.Flags.Should().Be(CellFlags.None);
        s.Buffer.CellAt(0, 1).Attribute.Flags.Should().Be(CellFlags.Bold);
        s.Buffer.CellAt(0, 2).Attribute.Flags.Should().Be(CellFlags.None);
    }
}

// ---------------------------------------------------------------------------------------------
// Scrolling
// ---------------------------------------------------------------------------------------------

public class ScrollingTests
{
    [Fact]
    public void LfAtBottom_ScrollsAndPushesToScrollback()
    {
        var s = Vt.New(10, 3);
        s.Out("a\r\nb\r\nc\r\nd");

        s.Screen().Should().Be("b\nc\nd");
        s.Buffer.ScrollbackCount.Should().Be(1);
        Vt.ScrollbackText(s.Buffer, 0).Should().Be("a");
    }

    [Fact]
    public void ScrollRegionNotAtTop_DoesNotPushToScrollback()
    {
        var s = Vt.New(10, 5);
        s.Out("top\r\nr1\r\nr2\r\nr3\r\nbottom" + Vt.CSI + "2;4r" + Vt.CSI + "4;1H\nnew");

        s.Screen().Should().Be("top\nr2\nr3\nnew\nbottom");
        s.Buffer.ScrollbackCount.Should().Be(0);
    }

    [Fact]
    public void RiAtTop_ScrollsDown()
    {
        var s = Vt.New(10, 3);
        s.Out("a\r\nb\r\nc" + Vt.CSI + "H" + Vt.ESC + "Mz");

        s.Screen().Should().Be("z\na\nb");
    }

    [Fact]
    public void RiAtTopOfRegion_ScrollsOnlyRegion()
    {
        var s = Vt.New(10, 5);
        s.Out("0\r\n1\r\n2\r\n3\r\n4" + Vt.CSI + "2;4r" + Vt.CSI + "2;1H" + Vt.ESC + "Mz");

        s.Screen().Should().Be("0\nz\n1\n2\n4");
    }

    [Fact]
    public void SuAndSd()
    {
        var s = Vt.New(10, 4);
        s.Out("0\r\n1\r\n2\r\n3" + Vt.CSI + "2S");
        s.Screen().Should().Be("2\n3\n\n");

        s.Out(Vt.CSI + "T");
        s.Screen().Should().Be("\n2\n3\n");
    }

    [Fact]
    public void ScrollbackAccumulatesInOrder()
    {
        var s = Vt.New(10, 3);
        for (int i = 0; i < 100; i++)
            s.Out($"line{i}\r\n");

        s.Buffer.ScrollbackCount.Should().Be(98);
        Vt.ScrollbackText(s.Buffer, 0).Should().Be("line0");
        Vt.ScrollbackText(s.Buffer, 97).Should().Be("line97");
        s.Line(0).Should().Be("line98");
        s.Line(1).Should().Be("line99");
    }

    [Fact]
    public void ScrollbackCapacity_DropsOldest()
    {
        var b = new TerminalBuffer(10, 2, maxScrollback: 3);
        for (int i = 0; i < 10; i++)
        {
            b.WriteString("L" + i);
            if (i < 9) b.NewLine();
        }

        b.ScrollbackCount.Should().Be(3);
        Vt.ScrollbackText(b, 0).Should().Be("L5");
        Vt.ScrollbackText(b, 2).Should().Be("L7");
    }

    [Fact]
    public void Decstbm_HomesCursor()
    {
        var s = Vt.New(10, 5);
        s.Out(Vt.CSI + "3;3H" + Vt.CSI + "2;4r");

        s.Buffer.CursorRow.Should().Be(0);
        s.Buffer.CursorCol.Should().Be(0);
        s.Buffer.ScrollTop.Should().Be(1);
        s.Buffer.ScrollBottom.Should().Be(3);
    }

    [Fact]
    public void DecstbmWithoutParams_ResetsRegion()
    {
        var s = Vt.New(10, 5);
        s.Out(Vt.CSI + "2;4r" + Vt.CSI + "r");

        s.Buffer.ScrollTop.Should().Be(0);
        s.Buffer.ScrollBottom.Should().Be(4);
    }

    [Trait("Status", "KnownBug")] // SetScrollRegion swaps top/bottom; xterm ignores DECSTBM when top >= bottom
    [Fact]
    public void Decstbm_InvalidRange_IsIgnored()
    {
        var s = Vt.New(10, 5);
        s.Out(Vt.CSI + "4;2r");

        s.Buffer.ScrollTop.Should().Be(0);
        s.Buffer.ScrollBottom.Should().Be(4);
    }
}

// ---------------------------------------------------------------------------------------------
// Alternate screen
// ---------------------------------------------------------------------------------------------

public class AlternateScreenEmulationTests
{
    [Fact]
    public void Mode1049_SavesAndRestoresContentCursorAndAttributes()
    {
        var s = Vt.New(10, 4);
        s.Out("main1\r\nmain2" + Vt.CSI + "1;33m");

        s.Out(Vt.CSI + "?1049h");
        s.Buffer.IsAlternateScreen.Should().BeTrue();
        s.Screen().Trim().Should().BeEmpty();
        s.Out(Vt.CSI + "Hvim stuff" + Vt.CSI + "0m");

        s.Out(Vt.CSI + "?1049l");
        s.Buffer.IsAlternateScreen.Should().BeFalse();
        s.Screen().Should().Be("main1\nmain2\n\n");
        s.Buffer.CursorRow.Should().Be(1);
        s.Buffer.CursorCol.Should().Be(5);
        s.Buffer.CurrentAttribute.Flags.Should().Be(CellFlags.Bold);
    }

    [Fact]
    public void ReenteringAltScreen_StartsClean()
    {
        var s = Vt.New(10, 3);
        s.Out(Vt.CSI + "?1049hfirst" + Vt.CSI + "?1049l" + Vt.CSI + "?1049h");

        s.Screen().Trim().Should().BeEmpty();
    }

    [Theory]
    [InlineData(47)]
    [InlineData(1047)]
    public void LegacyAltScreenModes_Switch(int mode)
    {
        var s = Vt.New(10, 3);
        s.Out("main" + Vt.CSI + "?" + mode + "h");
        s.Buffer.IsAlternateScreen.Should().BeTrue();
        s.Out("alt" + Vt.CSI + "?" + mode + "l");

        s.Buffer.IsAlternateScreen.Should().BeFalse();
        s.Line(0).Should().Be("main");
    }

    [Fact]
    public void ExitingAltScreen_RestoresMainScrollback()
    {
        var s = Vt.New(10, 2);
        s.Out("a\r\nb\r\nc");
        s.Buffer.ScrollbackCount.Should().Be(1);

        s.Out(Vt.CSI + "?1049h\n\n\n\n" + Vt.CSI + "?1049l");

        s.Buffer.ScrollbackCount.Should().Be(1);
        Vt.ScrollbackText(s.Buffer, 0).Should().Be("a");
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.ScrollUp pushes alt-screen lines into scrollback (only discarded on exit); alt screen must have no scrollback
    [Fact]
    public void AltScreen_DoesNotAccumulateScrollback()
    {
        var s = Vt.New(10, 3);
        s.Out(Vt.CSI + "?1049h1\r\n2\r\n3\r\n4\r\n5");

        s.Buffer.ScrollbackCount.Should().Be(0);
    }

    [Trait("Status", "KnownBug")] // Resize() does not resize _savedMainCells; after leaving alt screen the grid has stale dimensions -> IndexOutOfRange in WriteChar, rest of chunk dropped (missing text)
    [Fact]
    public void ResizeWhileInAltScreen_ThenExit_MainScreenIsUsable()
    {
        var s = Vt.New(10, 5);
        s.Out("main");
        s.Out(Vt.CSI + "?1049h");
        s.Resize(20, 8);
        s.Out(Vt.CSI + "?1049l" + Vt.CSI + "8;20HZ" + Vt.CSI + "7;1Hafter");

        s.Buffer.CellAt(7, 19).Character.Should().Be('Z');
        s.Line(6).Should().Be("after");
        s.Line(0).Should().Be("main");
    }

    [Trait("Status", "KnownBug")] // SwitchToMainScreen does not clear _wrapPending, so the first char after leaving alt screen wraps to the next line
    [Fact]
    public void WrapPendingInAltScreen_DoesNotLeakToMainScreen()
    {
        var s = Vt.New(10, 3);
        s.Out("$ " + Vt.CSI + "?1049h" + new string('x', 10) + Vt.CSI + "?1049lY");

        s.Line(0).Should().Be("$ Y");
        s.Line(1).Should().Be("");
    }
}

// ---------------------------------------------------------------------------------------------
// Resize
// ---------------------------------------------------------------------------------------------

public class ResizeEmulationTests
{
    [Fact]
    public void GrowCols_PreservesContent()
    {
        var s = Vt.New(10, 3);
        s.Out("abc\r\ndef");
        s.Resize(20, 3);

        s.Screen().Should().Be("abc\ndef\n");
        s.Buffer.Cols.Should().Be(20);
    }

    [Fact]
    public void ShrinkCols_TruncatesAndClampsCursor()
    {
        var s = Vt.New(10, 3);
        s.Out("0123456789");
        s.Resize(5, 3);

        s.Line(0).Should().Be("01234");
        s.Buffer.CursorCol.Should().BeLessThan(5);
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.Resize drops bottom rows when shrinking; xterm/WT push top lines to scrollback so the cursor line stays visible
    [Fact]
    public void ShrinkRows_KeepsCursorLineVisible()
    {
        var s = Vt.New(10, 5);
        s.Out("L0\r\nL1\r\nL2\r\nL3\r\nL4");
        s.Resize(10, 3);

        s.Screen().Should().Be("L2\nL3\nL4");
        s.Buffer.CursorRow.Should().Be(2);
        s.Buffer.ScrollbackCount.Should().Be(2);
    }

    [Fact]
    public void GrowRows_KeepsExistingContent()
    {
        var s = Vt.New(10, 3);
        s.Out("a\r\nb");
        s.Resize(10, 6);

        s.Line(0).Should().Be("a");
        s.Line(1).Should().Be("b");
        s.Buffer.Rows.Should().Be(6);
    }

    [Fact]
    public void Resize_ResetsScrollRegion()
    {
        var s = Vt.New(10, 5);
        s.Out(Vt.CSI + "2;3r");
        s.Resize(10, 8);

        s.Buffer.ScrollTop.Should().Be(0);
        s.Buffer.ScrollBottom.Should().Be(7);
    }

    [Trait("Status", "KnownBug")] // Resize truncates columns without fixing a wide char cut in half at the new right edge (dangling Width=2 cell)
    [Fact]
    public void ShrinkCols_ThroughWideChar_LeavesNoHalfGlyph()
    {
        var s = Vt.New(5, 2);
        s.Out("abc中");
        s.Resize(4, 2);

        Vt.AssertWideInvariant(s.Buffer);
    }

    [Fact]
    public void ResizeToOneByOne_DoesNotThrow()
    {
        var s = Vt.New(10, 3);
        s.Out("hello\r\nworld");
        s.Resize(1, 1);
        s.Out("xyz\u4e2d");

        s.Buffer.Cols.Should().Be(1);
        s.Buffer.Rows.Should().Be(1);
    }

    [Fact]
    public void Resize_ForwardsToDaemon()
    {
        var s = Vt.New(10, 3);
        (int c, int r)? got = null;
        s.DaemonResize = (c, r) => { got = (c, r); return Task.CompletedTask; };
        s.Resize(33, 11);

        got.Should().Be((33, 11));
    }
}

// ---------------------------------------------------------------------------------------------
// Wide / emoji / Nerd Font glyphs
// ---------------------------------------------------------------------------------------------

public class WideGlyphTests
{
    [Theory]
    [InlineData(0x41, 1)]
    [InlineData(0xE0B0, 1)]   // powerline separator
    [InlineData(0xE0B6, 1)]   // powerline rounded
    [InlineData(0xE0A0, 1)]   // powerline branch
    [InlineData(0xF07C, 1)]   // nerd font folder
    [InlineData(0xF0001, 1)]  // nerd font material design (plane 15 PUA)
    [InlineData(0x276F, 1)]   // ❯
    [InlineData(0x2026, 1)]   // …
    [InlineData(0x2714, 1)]   // ✔
    [InlineData(0x1F680, 2)]  // 🚀
    [InlineData(0x1F4C1, 2)]  // 📁
    [InlineData(0x26A1, 2)]   // ⚡
    [InlineData(0x4E2D, 2)]   // 中
    [InlineData(0xAC00, 2)]   // 가
    [InlineData(0xFF21, 2)]   // fullwidth A
    [InlineData(0xFF61, 1)]   // halfwidth ideographic full stop
    [InlineData(0x0301, 0)]   // combining acute
    [InlineData(0x200D, 0)]   // ZWJ
    [InlineData(0xFE0F, 0)]   // VS16
    public void CharWidth_MatchesConPty(int cp, int width)
    {
        CharWidth.Of(cp).Should().Be(width);
    }

    [Trait("Status", "KnownBug")] // CharWidth range (0x1F300,0x1F64F)/(0x1F680,0x1F6FF) marks text-presentation (EAW=N) emoji as wide; ConPTY treats them as 1 cell -> cursor desync
    [Theory]
    [InlineData(0x1F321)]  // 🌡 thermometer
    [InlineData(0x1F5A5)]  // 🖥 desktop computer
    [InlineData(0x1F6E0)]  // 🛠 hammer and wrench
    [InlineData(0x1F3F7)]  // 🏷 label
    public void CharWidth_TextPresentationEmoji_IsNarrow(int cp)
    {
        CharWidth.Of(cp).Should().Be(1);
    }

    [Fact]
    public void PowerlineGlyph_OccupiesOneCell()
    {
        var s = Vt.New();
        s.Out("a\uE0B0b");

        s.Buffer.CellAt(0, 1).Character.Should().Be('\uE0B0');
        s.Buffer.CellAt(0, 1).Width.Should().Be(1);
        s.Buffer.CellAt(0, 2).Character.Should().Be('b');
    }

    [Fact]
    public void MixedLine_GetLineTextRoundTrips()
    {
        var s = Vt.New(30, 2);
        var text = "a中\U0001F680\uE0B0b\U000F0001c";
        s.Out(text);

        s.Line(0).Should().Be(text);
        s.Buffer.CursorCol.Should().Be(1 + 2 + 2 + 1 + 1 + 1 + 1);
    }

    [Fact]
    public void EmojiAtLastColumn_Wraps()
    {
        var s = Vt.New(5, 3);
        s.Out("abcd\U0001F680");

        s.Line(0).Should().Be("abcd");
        s.Line(1).Should().Be("\U0001F680");
        s.Buffer.CursorCol.Should().Be(2);
        Vt.AssertWideInvariant(s.Buffer);
    }

    [Fact]
    public void WideCharFillsLineExactly_SetsWrapPending()
    {
        var s = Vt.New(4, 2);
        s.Out("ab中X");

        s.Line(0).Should().Be("ab中");
        s.Line(1).Should().Be("X");
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.WriteChar drops zero-width chars (combining marks) instead of attaching them to the previous cell; text is lost
    [Fact]
    public void CombiningMark_IsPreservedWithBaseChar()
    {
        var s = Vt.New();
        s.Out("e\u0301x");

        s.Line(0).Should().Be("e\u0301x");
        s.Buffer.CellAt(0, 1).Character.Should().Be('x');
    }

    [Trait("Status", "KnownBug")] // ZWJ and VS16 are dropped by WriteChar, so emoji ZWJ sequences cannot round-trip (copy/paste loses them)
    [Fact]
    public void ZwjSequence_TextIsPreserved()
    {
        var s = Vt.New(30, 2);
        var family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        s.Out(family);

        s.Line(0).Should().Contain(family);
    }

    [Fact]
    public void ZwjSequence_DoesNotCorruptFollowingText()
    {
        var s = Vt.New(30, 2);
        s.Out("\U0001F468\u200D\U0001F469 ok");

        s.Line(0).Should().EndWith(" ok");
        Vt.AssertWideInvariant(s.Buffer);
    }

    [Fact]
    public void Selection_AcrossWideAndEmoji_ReturnsOriginalText()
    {
        var s = Vt.New();
        s.Out("x中\U0001F680\uE0B0y");
        var sel = new TerminalSelection();
        sel.StartSelection(0, 0);
        sel.ExtendSelection(0, 19);

        sel.GetSelectedText(s.Buffer).Should().Be("x中\U0001F680\uE0B0y");
    }

    [Trait("Status", "KnownBug")] // TerminalSelection.SelectWord treats wide-char continuation cells ('\0') as word breaks, so CJK words select one char
    [Fact]
    public void SelectWord_OnCjkWord_SelectsWholeWord()
    {
        var s = Vt.New();
        s.Out("你好世界 x");
        var sel = new TerminalSelection();
        sel.SelectWord(s.Buffer, 0, 0);

        sel.GetSelectedText(s.Buffer).Should().Be("你好世界");
    }

    [Fact]
    public void EraseLine_ClearsWideCharsCompletely()
    {
        var s = Vt.New();
        s.Out("中文\U0001F680" + Vt.CSI + "2K");

        s.Line(0).Should().Be("");
        Vt.AssertWideInvariant(s.Buffer);
    }
}

// ---------------------------------------------------------------------------------------------
// Replies to queries
// ---------------------------------------------------------------------------------------------

public class TerminalReplyTests
{
    private static (TerminalSession s, ReplyCapture cap) Create(int cols = 20, int rows = 5)
    {
        var s = Vt.New(cols, rows);
        return (s, new ReplyCapture(s));
    }

    [Theory]
    [InlineData("", "\u001b[1;1R")]
    [InlineData("\u001b[3;7H", "\u001b[3;7R")]
    [InlineData("hello", "\u001b[1;6R")]
    [InlineData("ab\r\ncd", "\u001b[2;3R")]
    [InlineData("\u001b[99;99H", "\u001b[5;20R")]
    [InlineData("中\U0001F680", "\u001b[1;5R")]
    public void Cpr_ReportsOneBasedPosition(string before, string expected)
    {
        var (s, cap) = Create();
        using (cap)
        {
            s.Out(before + Vt.CSI + "6n");
            cap.Text.Should().Be(expected);
        }
    }

    [Fact]
    public void Cpr_WithWrapPending_ReportsLastColumn()
    {
        var (s, cap) = Create();
        using (cap)
        {
            s.Out(new string('a', 20) + Vt.CSI + "6n");
            cap.Text.Should().Be("\u001b[1;20R");
        }
    }

    [Fact]
    public void Cpr_QuerySplitAcrossChunks_StillAnswered()
    {
        var (s, cap) = Create();
        using (cap)
        {
            s.Out(Vt.CSI);
            s.Out("6");
            s.Out("n");
            cap.Text.Should().Be("\u001b[1;1R");
        }
    }

    [Fact]
    public void Da1_RepliesWithPrimaryAttributes()
    {
        var (s, cap) = Create();
        using (cap)
        {
            s.Out(Vt.CSI + "c");
            cap.Text.Should().StartWith("\u001b[?").And.EndWith("c");
        }
    }

    [Trait("Status", "KnownBug")] // HandleCsi only checks for '?'; CSI > c (DA2) is answered with a DA1 reply
    [Fact]
    public void Da2_RepliesWithSecondaryAttributes()
    {
        var (s, cap) = Create();
        using (cap)
        {
            s.Out(Vt.CSI + ">c");
            cap.Text.Should().StartWith("\u001b[>").And.EndWith("c");
        }
    }

    [Trait("Status", "KnownBug")] // CSI 5 n (DSR operating status) is not answered; should reply CSI 0 n
    [Fact]
    public void Dsr5_RepliesOk()
    {
        var (s, cap) = Create();
        using (cap)
        {
            s.Out(Vt.CSI + "5n");
            cap.Text.Should().Be("\u001b[0n");
        }
    }

    [Fact]
    public void NoQuery_NoReply()
    {
        var (s, cap) = Create();
        using (cap)
        {
            s.Out("plain text" + Vt.CSI + "31m" + Vt.CSI + "H");
            cap.Text.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("\u001b[>c")]
    [InlineData("\u001b[5n")]
    [InlineData("\u001b[?6n")]
    [InlineData("\u001b[0c")]
    public void DaemonBackedSession_DoesNotAnswerAnyQuery(string query)
    {
        var s = Vt.New();
        var writes = new List<byte[]>();
        s.DaemonWrite = d => { writes.Add(d); return Task.CompletedTask; };
        s.Out(query);

        writes.Should().BeEmpty();
    }
}

// ---------------------------------------------------------------------------------------------
// PSReadLine / oh-my-posh redraw scenarios
// ---------------------------------------------------------------------------------------------

public class PsReadLineScenarioTests
{
    // " C:\src " (8 cells) + powerline (1) + " " (1) = input starts at column 10 (1-based 11)
    private static readonly string Prompt =
        Vt.CSI + "44;97m C:\\src " + Vt.CSI + "34;49m\uE0B0" + Vt.CSI + "m ";

    private const string PromptText = " C:\\src \uE0B0 ";

    [Fact]
    public void TypeThenRepaintWithCha_NoDuplicateCharacters()
    {
        var s = Vt.New(40, 3);
        s.Out(Prompt);
        s.Out("g");
        s.Out(Vt.CSI + "?25l" + Vt.CSI + "11G" + Vt.CSI + "93mgi" + Vt.CSI + "m" + Vt.CSI + "K" + Vt.CSI + "?25h");

        s.Line(0).Should().Be(PromptText + "gi");
        s.Buffer.CursorCol.Should().Be(12);
    }

    [Fact]
    public void TypeThenRepaintWithCup_NoDuplicateCharacters()
    {
        var s = Vt.New(40, 3);
        s.Out(Prompt + "l");
        s.Out(Vt.CSI + "1;11H" + Vt.CSI + "93mls" + Vt.CSI + "m" + Vt.CSI + "K");

        s.Line(0).Should().Be(PromptText + "ls");
    }

    [Fact]
    public void NerdFontPlane15IconInPrompt_TypingAndRepaint()
    {
        var s = Vt.New(40, 3);
        s.Out("\U000F0001 > ");   // 1 + 1 + 1 + 1 = 4 cells
        s.Out("x");
        s.Out(Vt.CSI + "5G" + "xy" + Vt.CSI + "K");

        s.Line(0).Should().Be("\U000F0001 > xy");
        s.Buffer.CursorCol.Should().Be(6);
    }

    [Fact]
    public void WideEmojiInPrompt_TypingAndRepaint()
    {
        var s = Vt.New(40, 3);
        s.Out("\u26A1 > ");       // 2 + 1 + 1 + 1 = 5 cells
        s.Out("d");
        s.Out(Vt.CSI + "6G" + "di" + Vt.CSI + "K");

        s.Line(0).Should().Be("\u26A1 > di");
    }

    [Fact]
    public void PromptAndRepaint_SplitAtEveryByte_SameResult()
    {
        var all = Vt.Utf8(Prompt + "g" + Vt.CSI + "11G" + Vt.CSI + "93mgit" + Vt.CSI + "m" + Vt.CSI + "K");
        for (int split = 1; split < all.Length; split++)
        {
            var s = Vt.New(40, 3);
            s.FeedSplitAt(all, split);
            s.Line(0).Should().Be(PromptText + "git", $"split at {split}");
        }
    }

    [Fact]
    public void BackspaceEraseSequence_RemovesChar()
    {
        var s = Vt.New();
        s.Out("PS> abc");
        s.Out("\b \b");

        s.Line(0).Should().Be("PS> ab");
        s.Buffer.CursorCol.Should().Be(6);
    }

    [Fact]
    public void RepaintWithRelativeCub_NoDuplicates()
    {
        var s = Vt.New();
        s.Out("PS> ab");
        s.Out(Vt.CSI + "2D" + "abc");

        s.Line(0).Should().Be("PS> abc");
    }

    [Fact]
    public void RightPromptSavedAndRestored_TypingGoesToInputPosition()
    {
        var s = Vt.New(30, 3);
        s.Out("> " + Vt.ESC + "7" + Vt.CSI + "20G" + "12:00" + Vt.ESC + "8");
        s.Out("x");

        s.Line(0).Should().Be("> x" + new string(' ', 16) + "12:00");
    }

    [Fact]
    public void TransientPrompt_CursorUpEraseAndReprint()
    {
        var s = Vt.New(30, 4);
        s.Out(" C:\\src \uE0B0 \r\n> git status");
        s.Out("\r" + Vt.CSI + "1A" + Vt.CSI + "J" + "> git status\r\n");

        s.Line(0).Should().Be("> git status");
        s.Line(1).Should().Be("");
        s.Buffer.CursorRow.Should().Be(1);
    }

    [Fact]
    public void PromptExactlyFillingLine_TypedCharGoesToNextLine()
    {
        var s = Vt.New(10, 3);
        s.Out("0123456789");
        s.Out("x");

        s.Line(0).Should().Be("0123456789");
        s.Line(1).Should().Be("x");
    }

    [Fact]
    public void MultilineInputRepaint_WithCupForEachLine()
    {
        var s = Vt.New(20, 4);
        s.Out("PS> if ($x) {\r\n>> ");
        s.Out(Vt.CSI + "1;5H" + Vt.CSI + "93mif" + Vt.CSI + "m ($x) {" + Vt.CSI + "K" + Vt.CSI + "2;4H" + "}" + Vt.CSI + "K");

        s.Line(0).Should().Be("PS> if ($x) {");
        s.Line(1).Should().Be(">> }");
    }

    [Fact]
    public void SyntaxHighlightRepaint_KeepsColorsPerChar()
    {
        var s = Vt.New(30, 2);
        s.Out("> " + Vt.CSI + "93mGet-Item" + Vt.CSI + "m " + Vt.CSI + "90m-Path" + Vt.CSI + "m");

        s.Line(0).Should().Be("> Get-Item -Path");
        s.Buffer.CellAt(0, 2).Attribute.Foreground.Should().Be(TerminalColor.FromIndex(11));
        s.Buffer.CellAt(0, 11).Attribute.Foreground.Should().Be(TerminalColor.FromIndex(8));
        s.Buffer.CellAt(0, 10).Attribute.Foreground.IsDefault.Should().BeTrue();
    }
}

// ---------------------------------------------------------------------------------------------
// Modes / reset
// ---------------------------------------------------------------------------------------------

public class ModeAndResetTests
{
    [Trait("Status", "KnownBug")] // ESC c (RIS) only clears the grid/SGR/region; cursor visibility, IRM, DECAWM, DECOM are not reset
    [Fact]
    public void Ris_ResetsModes()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "?25l" + Vt.CSI + "4h" + Vt.CSI + "?7l" + Vt.CSI + "?6h" + Vt.ESC + "c");

        s.Buffer.CursorVisible.Should().BeTrue();
        s.Buffer.InsertMode.Should().BeFalse();
        s.Buffer.AutoWrapMode.Should().BeTrue();
        s.Buffer.OriginMode.Should().BeFalse();
    }

    [Trait("Status", "KnownBug")] // RIS does not leave the alternate screen
    [Fact]
    public void Ris_ReturnsToMainScreen()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "?1049h" + Vt.ESC + "c");

        s.Buffer.IsAlternateScreen.Should().BeFalse();
    }

    [Fact]
    public void Ris_ClearsScreenAndHomesCursor()
    {
        var s = Vt.New();
        s.Out("abc\r\ndef" + Vt.CSI + "1;31m" + Vt.ESC + "cX");

        s.Line(0).Should().Be("X");
        s.Line(1).Should().Be("");
        s.Buffer.CellAt(0, 0).Attribute.Foreground.IsDefault.Should().BeTrue();
    }

    [Trait("Status", "KnownBug")] // CSI ! p (DECSTR soft reset) is not implemented: IRM, SGR, cursor visibility persist
    [Fact]
    public void Decstr_SoftReset()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "4h" + Vt.CSI + "1m" + Vt.CSI + "?25l" + Vt.CSI + "!pX");

        s.Buffer.InsertMode.Should().BeFalse();
        s.Buffer.CursorVisible.Should().BeTrue();
        s.Buffer.CellAt(0, 0).Attribute.Flags.Should().Be(CellFlags.None);
    }

    [Theory]
    [InlineData("?1", nameof(TerminalBuffer.ApplicationCursorKeys))]
    [InlineData("?7", nameof(TerminalBuffer.AutoWrapMode))]
    [InlineData("?2004", nameof(TerminalBuffer.BracketedPasteMode))]
    [InlineData("?1000", nameof(TerminalBuffer.MouseTrackingNormal))]
    [InlineData("?1002", nameof(TerminalBuffer.MouseTrackingButton))]
    [InlineData("?1003", nameof(TerminalBuffer.MouseTrackingAny))]
    [InlineData("?1006", nameof(TerminalBuffer.MouseSgrExtended))]
    [InlineData("4", nameof(TerminalBuffer.InsertMode))]
    public void ModeSetReset(string mode, string property)
    {
        var s = Vt.New();
        var prop = typeof(TerminalBuffer).GetProperty(property)!;

        s.Out(Vt.CSI + mode + "h");
        prop.GetValue(s.Buffer).Should().Be(true);
        s.Out(Vt.CSI + mode + "l");
        prop.GetValue(s.Buffer).Should().Be(false);
    }

    [Fact]
    public void MultipleModesInOneSequence()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "?1000;1006;2004h");

        s.Buffer.MouseTrackingNormal.Should().BeTrue();
        s.Buffer.MouseSgrExtended.Should().BeTrue();
        s.Buffer.BracketedPasteMode.Should().BeTrue();
    }

    [Fact]
    public void AnsiMode4_DoesNotAffectPrivateMode4()
    {
        var s = Vt.New();
        s.Out(Vt.CSI + "?4h");

        s.Buffer.InsertMode.Should().BeFalse();
    }
}

// ---------------------------------------------------------------------------------------------
// Snapshots
// ---------------------------------------------------------------------------------------------

public class SnapshotEmulationTests
{
    [Fact]
    public void Snapshot_RoundTripsAsciiAndCursor()
    {
        var s = Vt.New(10, 3);
        s.Out("one\r\ntwo" + Vt.CSI + "2;3H");
        var snap = s.CreateBufferSnapshot();

        var t = Vt.New(10, 3);
        t.RestoreBufferSnapshot(snap);

        t.Screen().Should().Be("one\ntwo\n");
        t.Buffer.CursorRow.Should().Be(1);
        t.Buffer.CursorCol.Should().Be(2);
    }

    [Fact]
    public void Snapshot_RoundTripsScrollback()
    {
        var s = Vt.New(10, 2);
        s.Out("a\r\nb\r\nc\r\nd");
        var snap = s.CreateBufferSnapshot();

        var t = Vt.New(10, 2);
        t.RestoreBufferSnapshot(snap);

        t.Buffer.ScrollbackCount.Should().Be(2);
        Vt.ScrollbackText(t.Buffer, 0).Should().Be("a");
        Vt.ScrollbackText(t.Buffer, 1).Should().Be("b");
        t.Screen().Should().Be("c\nd");
    }

    [Trait("Status", "KnownBug")] // TerminalBuffer.LineToText uses only Cell.Character: drops LowSurrogate (broken UTF-16) and emits a space for wide continuation cells
    [Fact]
    public void Snapshot_PreservesEmoji()
    {
        var s = Vt.New(10, 2);
        s.Out("\U0001F680x");

        s.CreateBufferSnapshot().ScreenLines[0].Should().Be("\U0001F680x");
    }

    [Trait("Status", "KnownBug")] // LineToText emits a space for each wide continuation cell ("中 文" instead of "中文")
    [Fact]
    public void Snapshot_PreservesCjkWithoutExtraSpaces()
    {
        var s = Vt.New(10, 2);
        s.Out("中文");

        s.CreateBufferSnapshot().ScreenLines[0].Should().Be("中文");
    }

    [Trait("Status", "KnownBug")] // RestoreSnapshot writes each UTF-16 char as a width-1 cell; wide chars/surrogates lose their layout
    [Fact]
    public void RestoreSnapshot_LaysOutWideCharsAsTwoCells()
    {
        var t = Vt.New(10, 2);
        t.RestoreBufferSnapshot(new TerminalBufferSnapshot
        {
            Cols = 10, Rows = 2, ScreenLines = ["中x"], ScrollbackLines = [],
        });

        t.Buffer.CellAt(0, 0).Width.Should().Be(2);
        t.Buffer.CellAt(0, 2).Character.Should().Be('x');
    }

    [Trait("Status", "KnownBug")] // ExportPlainText (via LineToText) breaks surrogate pairs and adds spaces after wide chars
    [Fact]
    public void ExportPlainText_PreservesWideAndEmoji()
    {
        var s = Vt.New(10, 2);
        s.Out("中\U0001F680");

        s.Buffer.ExportPlainText().Should().Be("中\U0001F680");
    }

    [Fact]
    public void ExportPlainText_IncludesScrollbackAndTrimsTrailingBlankLines()
    {
        var s = Vt.New(10, 3);
        s.Out("a\r\nb\r\nc\r\nd\r\n");

        s.Buffer.ExportPlainText().Should().Be(string.Join(Environment.NewLine, "a", "b", "c", "d"));
    }
}

// ---------------------------------------------------------------------------------------------
// Selection and URL detection
// ---------------------------------------------------------------------------------------------

public class SelectionAndUrlEmulationTests
{
    [Fact]
    public void MultiLineSelection_TrimsTrailingSpacesPerLine()
    {
        var s = Vt.New(10, 3);
        s.Out("abc\r\ndef");
        var sel = new TerminalSelection();
        sel.StartSelection(0, 1);
        sel.ExtendSelection(1, 1);

        sel.GetSelectedText(s.Buffer).Should().Be("bc" + Environment.NewLine + "de");
    }

    [Fact]
    public void ReversedSelection_IsNormalized()
    {
        var s = Vt.New(10, 3);
        s.Out("hello");
        var sel = new TerminalSelection();
        sel.StartSelection(0, 3);
        sel.ExtendSelection(0, 1);

        sel.GetSelectedText(s.Buffer).Should().Be("ell");
    }

    [Fact]
    public void Selection_InScrollback_WithScrollOffset()
    {
        var s = Vt.New(10, 3);
        s.Out("l0\r\nl1\r\nl2\r\nl3\r\nl4");
        var sel = new TerminalSelection();
        sel.StartSelection(0, 0);
        sel.ExtendSelection(1, 1);

        sel.GetSelectedText(s.Buffer, scrollOffset: -2).Should().Be("l0" + Environment.NewLine + "l1");
    }

    [Fact]
    public void Selection_SpanningScrollbackAndScreen()
    {
        var s = Vt.New(10, 3);
        s.Out("l0\r\nl1\r\nl2\r\nl3\r\nl4");
        var sel = new TerminalSelection();
        sel.StartSelection(0, 0);
        sel.ExtendSelection(2, 1);

        sel.GetSelectedText(s.Buffer, scrollOffset: -1).Should().Be(string.Join(Environment.NewLine, "l1", "l2", "l3"));
    }

    [Theory]
    [InlineData("hello world", 7, "world")]
    [InlineData("hello world", 0, "hello")]
    [InlineData("my_var-name x", 3, "my_var-name")]
    [InlineData("abc  def", 3, "")]
    public void SelectWord(string text, int col, string expected)
    {
        var s = Vt.New(20, 2);
        s.Out(text);
        var sel = new TerminalSelection();
        sel.SelectWord(s.Buffer, 0, col);

        sel.GetSelectedText(s.Buffer).Should().Be(expected);
    }

    [Fact]
    public void SelectLine_SelectsWholeRow()
    {
        var s = Vt.New(10, 2);
        s.Out("abc\r\nxyz");
        var sel = new TerminalSelection();
        sel.SelectLine(1, 10);

        sel.GetSelectedText(s.Buffer).Should().Be("xyz");
    }

    [Fact]
    public void Url_WithQueryAndFragment()
    {
        var urls = UrlDetector.FindUrls("open https://example.com/a/b?x=1&y=2#frag now");
        urls.Should().ContainSingle().Which.url.Should().Be("https://example.com/a/b?x=1&y=2#frag");
    }

    [Trait("Status", "KnownBug")] // UrlDetector regex includes trailing sentence punctuation ('.', ',') in the URL
    [Theory]
    [InlineData("see https://example.com.", "https://example.com")]
    [InlineData("see https://example.com, then", "https://example.com")]
    public void Url_ExcludesTrailingPunctuation(string line, string expected)
    {
        UrlDetector.FindUrls(line).Should().ContainSingle().Which.url.Should().Be(expected);
    }

    [Trait("Status", "KnownBug")] // UrlDetector regex includes an unbalanced closing ')' (and quotes) in the URL
    [Theory]
    [InlineData("(see https://a.com/x)", "https://a.com/x")]
    [InlineData("'https://a.com/x'", "https://a.com/x")]
    public void Url_ExcludesEnclosingPunctuation(string line, string expected)
    {
        UrlDetector.FindUrls(line).Should().ContainSingle().Which.url.Should().Be(expected);
    }

    [Fact]
    public void GetRowText_ColumnsAlignWithBufferAfterWideChar()
    {
        var s = Vt.New(30, 2);
        s.Out("中 https://a.io");
        var row = UrlDetector.GetRowText(s.Buffer, 0);
        var urls = UrlDetector.FindUrls(row);

        urls.Should().ContainSingle();
        urls[0].startCol.Should().Be(3);
        s.Buffer.CellAt(0, urls[0].startCol).Character.Should().Be('h');
    }
}
