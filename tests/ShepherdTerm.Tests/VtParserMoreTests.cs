using System.Text;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Records every VtParser callback as a compact string, so whole event streams can be compared.
/// Consecutive printed chars are merged into a single "P:" event so chunking does not matter.
/// </summary>
internal sealed class ParserRecorder
{
    public VtParser Parser { get; } = new();
    public List<string> Events { get; } = [];
    private readonly StringBuilder _text = new();

    public ParserRecorder()
    {
        Parser.OnPrint = c => _text.Append(c);
        Parser.OnExecute = b => Add($"X:{b:X2}");
        Parser.OnCsiDispatch = (p, f, q) => Add($"CSI:{q}|{string.Join(",", p)}|{f}");
        Parser.OnEscDispatch = b => Add($"ESC:{(char)b}");
        Parser.OnEscSequence = (i, b) => Add($"ESCSEQ:{i}{(char)b}");
        Parser.OnOscDispatch = s => Add($"OSC:{s}");
    }

    private void Add(string e)
    {
        Flush();
        Events.Add(e);
    }

    private void Flush()
    {
        if (_text.Length == 0) return;
        Events.Add("P:" + _text);
        _text.Clear();
    }

    public List<string> Result()
    {
        Flush();
        return Events;
    }

    public string Printed => string.Concat(Result().Where(e => e.StartsWith("P:")).Select(e => e[2..]));

    public static List<string> Run(params byte[][] chunks)
    {
        var r = new ParserRecorder();
        foreach (var c in chunks)
            r.Parser.Feed(c);
        return r.Result();
    }

    public static ParserRecorder Of(params byte[][] chunks)
    {
        var r = new ParserRecorder();
        foreach (var c in chunks)
            r.Parser.Feed(c);
        return r;
    }
}

public class VtParserChunkSplitTests
{
    private const string E = "\u001b";

    public static TheoryData<string> Samples => new()
    {
        // oh-my-posh style powerline prompt with truecolor segments
        E + "[38;2;255;128;0m" + E + "[48;2;0;0;128m  C:\\src " + E + "[0m" + E + "[38;2;0;0;128m\uE0B0" + E + "[0m ",
        // OSC 0 title with a checkmark (contains 0x9C) terminated by BEL
        E + "]0;✓ pwsh — C:\\src\u0007after",
        // OSC 7 cwd terminated by ST, non-ASCII path
        E + "]7;file://host/C:/Users/José/中文" + E + "\\$ ",
        // ConEmu OSC 9;9 cwd (oh-my-posh) terminated by ST
        E + "]9;9;\"C:\\src\\プロジェクト\"" + E + "\\> ",
        // FinalTerm / VS Code shell integration markers, BEL and ST mixed
        E + "]133;A\u0007❯ " + E + "]133;B" + E + "\\ls\r\n" + E + "]133;C\u0007out\r\n" + E + "]133;D;0" + E + "\\",
        // emoji, skin tone modifier, ZWJ, CJK, accents
        "😀 中文 👍🏽 👩‍💻 é ñ\r\n",
        // ConPTY repaint
        E + "[?25l" + E + "[H" + E + "[2J" + E + "[m" + E + "[1;1HPS C:\\> " + E + "[K" + E + "[?25h",
        // colon-form SGR and underline style
        E + "[38:2::10:20:30m" + E + "[58:5:196m" + E + "[4:3mX" + E + "[4:0m" + E + "[m",
        // DCS / APC with UTF-8 payloads
        E + "Pq✓ sixel-ish" + E + "\\A" + E + "_Gf=24;✓AAAA" + E + "\\B",
        // window title with powerline glyph and private CSI / intermediates
        E + "]2;\uE0B0 git:main ✓" + E + "\\" + E + "[>4;1m" + E + "[1 q" + E + "[!p" + E + "[?2004h$",
        // OSC 777 notify and OSC 99 kitty notify
        E + "]777;notify;Build ✓;Done in 3s" + E + "\\" + E + "]99;;Hello 🌍\u0007z",
    };

    [Theory]
    [MemberData(nameof(Samples))]
    public void SplitAtEveryBoundary_MatchesUnsplit(string sample)
    {
        var bytes = Encoding.UTF8.GetBytes(sample);
        var expected = ParserRecorder.Run(bytes);

        for (int split = 1; split < bytes.Length; split++)
        {
            ParserRecorder.Run(bytes[..split], bytes[split..])
                .Should().Equal(expected, $"split at {split}");
        }
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void ByteByByte_MatchesUnsplit(string sample)
    {
        var bytes = Encoding.UTF8.GetBytes(sample);
        var expected = ParserRecorder.Run(bytes);

        ParserRecorder.Run(bytes.Select(b => new[] { b }).ToArray()).Should().Equal(expected);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void ThreeWaySplits_MatchUnsplit(string sample)
    {
        var bytes = Encoding.UTF8.GetBytes(sample);
        var expected = ParserRecorder.Run(bytes);

        for (int a = 1; a < bytes.Length - 1; a += 3)
            for (int b = a + 1; b < bytes.Length; b += 5)
                ParserRecorder.Run(bytes[..a], bytes[a..b], bytes[b..])
                    .Should().Equal(expected, $"splits at {a},{b}");
    }

    [Fact]
    public void Samples_ProduceExpectedHighLevelEvents()
    {
        var r = ParserRecorder.Of(Encoding.UTF8.GetBytes(
            E + "]0;✓ done\u0007" + E + "]7;C:\\Users\\José" + E + "\\" + E + "[38;2;1;2;3m\uE0B0😀"));

        r.Result().Should().Equal(
            "OSC:0;✓ done",
            "OSC:7;C:\\Users\\José",
            "CSI:|38,2,1,2,3|m",
            "P:\uE0B0😀");
    }

    [Fact]
    public void InvalidUtf8_SplitAtEveryBoundary_MatchesUnsplit()
    {
        var bytes = Convert.FromHexString("41E4B842C0AF43EDA08044F4908080E21B5B6D45F09F98");
        var expected = ParserRecorder.Run(bytes);

        for (int split = 1; split < bytes.Length; split++)
            ParserRecorder.Run(bytes[..split], bytes[split..]).Should().Equal(expected, $"split at {split}");
    }
}

public class VtParserUtf8Tests
{
    [Theory]
    [InlineData("C3A9", "é")]
    [InlineData("E4B8AD", "中")]
    [InlineData("EE82B0", "\uE0B0")]
    [InlineData("F09F9880", "😀")]
    [InlineData("EFBFBF", "\uFFFF")]
    [InlineData("F48FBFBF", "\uDBFF\uDFFF")]
    [InlineData("F0908080", "\uD800\uDC00")]
    public void ValidSequences_SplitAcrossFeeds_Decode(string hex, string expected)
    {
        var bytes = Convert.FromHexString(hex);
        for (int split = 0; split <= bytes.Length; split++)
        {
            var r = ParserRecorder.Of(bytes[..split], bytes[split..]);
            r.Printed.Should().Be(expected, $"split at {split}");
        }
    }

    [Theory]
    [InlineData("80", 1)]
    [InlineData("BF", 1)]
    [InlineData("FF", 1)]
    [InlineData("FE", 1)]
    [InlineData("C0AF", 2)]
    [InlineData("C1BF", 2)]
    [InlineData("E080AF", 3)]
    [InlineData("F08FBFBF", 4)]
    [InlineData("EDA080", 3)]
    [InlineData("EDBFBF", 3)]
    [InlineData("F4908080", 4)]
    [InlineData("F5808080", 4)]
    [InlineData("F8888080", 4)]
    [InlineData("E4B8", 1)]
    [InlineData("F09F98", 1)]
    public void InvalidSequences_ProduceReplacementChars_ThenNextByteIsPrinted(string hex, int count)
    {
        var r = ParserRecorder.Of(Convert.FromHexString(hex), "A"u8.ToArray());

        r.Printed.Should().Be(new string('\uFFFD', count) + "A");
    }

    [Fact]
    public void TruncatedSequence_InterruptedByEsc_StillDispatchesCsi()
    {
        var r = ParserRecorder.Of(Convert.FromHexString("E2"), "\u001b[31mA"u8.ToArray());

        r.Result().Should().Equal("P:\uFFFD", "CSI:|31|m", "P:A");
    }

    [Fact]
    public void TruncatedSequence_InterruptedByControl_ExecutesControl()
    {
        var r = ParserRecorder.Of(Convert.FromHexString("F09F"), "\r\n"u8.ToArray());

        r.Result().Should().Equal("P:\uFFFD", "X:0D", "X:0A");
    }

    [Fact]
    public void RawC1Bytes_AreNotControls()
    {
        // 0x9B would be 8-bit CSI, 0x9D 8-bit OSC; in a UTF-8 stream they are stray continuations.
        var r = ParserRecorder.Of(Convert.FromHexString("9B33316D9D"), "x"u8.ToArray());

        r.Result().Should().Equal("P:\uFFFD31m\uFFFDx");
    }

    [Fact]
    public void Reset_DiscardsPendingUtf8()
    {
        var r = new ParserRecorder();
        r.Parser.Feed(Convert.FromHexString("E4B8"));
        r.Parser.Reset();
        r.Parser.Feed("A"u8);

        r.Printed.Should().Be("A");
    }

    [Fact]
    public void Del_InGround_IsIgnored()
    {
        ParserRecorder.Of("a\u007fb"u8.ToArray()).Printed.Should().Be("ab");
    }
}

public class VtParserOscTests
{
    private static List<string> Run(string s) => ParserRecorder.Run(Encoding.UTF8.GetBytes(s));

    [Fact]
    public void Osc_TerminatedBySt_IsDispatched_AndBackslashNotPrinted()
    {
        Run("\u001b]0;title\u001b\\x").Should().Equal("OSC:0;title", "P:x");
    }

    [Fact]
    public void Osc_StSplitBetweenEscAndBackslash_IsDispatchedOnce()
    {
        ParserRecorder.Run("\u001b]2;t\u001b"u8.ToArray(), "\\y"u8.ToArray()).Should().Equal("OSC:2;t", "P:y");
    }

    [Fact]
    public void Osc_ContainingByte9C_IsNotTerminatedEarly()
    {
        Run("\u001b]0;✓ ok\u0007X").Should().Equal("OSC:0;✓ ok", "P:X");
    }

    [Fact]
    public void Osc_RawByte9C_IsNotSt()
    {
        var bytes = Vt.Concat(Vt.Utf8("\u001b]0;a"), [0x9C], Vt.Utf8("b\u0007"));

        ParserRecorder.Run(bytes).Should().Equal("OSC:0;a\uFFFDb");
    }

    [Fact]
    public void Osc_FollowedByEscNotBackslash_DispatchesAndProcessesEscape()
    {
        Run("\u001b]0;t\u001b[1mZ").Should().Equal("OSC:0;t", "CSI:|1|m", "P:Z");
    }

    [Fact]
    public void Osc_FollowedByEscFinal_DispatchesBoth()
    {
        Run("\u001b]0;t\u001b7").Should().Equal("OSC:0;t", "ESC:7", "ESCSEQ:7");
    }

    [Fact]
    public void Osc_Utf8Payload_IsDecoded()
    {
        Run("\u001b]7;C:\\Users\\José\\中文\\😀\u0007").Should().Equal("OSC:7;C:\\Users\\José\\中文\\😀");
    }

    [Fact]
    public void Osc_InvalidUtf8Payload_UsesReplacementChar()
    {
        var bytes = Vt.Concat(Vt.Utf8("\u001b]0;a"), [0xFF], Vt.Utf8("b\u0007"));

        ParserRecorder.Run(bytes).Should().Equal("OSC:0;a\uFFFDb");
    }

    [Fact]
    public void Osc_EmptyPayload_IsDispatched()
    {
        Run("\u001b]\u0007").Should().Equal("OSC:");
    }

    [Fact]
    public void Osc_CancelledByCan_IsNotDispatched()
    {
        Run("\u001b]0;t\u0018ab").Should().Equal("P:ab");
    }

    [Fact]
    public void Osc_ControlCharsInsidePayload_AreIgnored()
    {
        Run("\u001b]0;a\r\nb\u0007").Should().Equal("OSC:0;ab");
    }

    [Fact]
    public void Osc_LongPayload_IsDispatchedIntact()
    {
        var payload = "52;c;" + new string('A', 100_000);
        Run("\u001b]" + payload + "\u0007").Should().Equal("OSC:" + payload);
    }

    [Fact]
    public void ConsecutiveOscs_AreDispatchedSeparately()
    {
        Run("\u001b]133;D;0\u001b\\\u001b]133;A\u0007").Should().Equal("OSC:133;D;0", "OSC:133;A");
    }

    [Theory]
    [InlineData("\u001bPq✓ data\u001b\\")]
    [InlineData("\u001bP1$r0m\u001b\\")]
    [InlineData("\u001b_Gf=24;✓AAAA\u001b\\")]
    [InlineData("\u001b^privacy ✓\u001b\\")]
    [InlineData("\u001bXsos ✓\u001b\\")]
    public void StringSequences_AreConsumedSilently(string seq)
    {
        Run("a" + seq + "b").Should().Equal("P:ab");
    }

    [Fact]
    public void Dcs_ContainingBel_IsNotTerminated()
    {
        Run("\u001bPx\u0007y\u001b\\z").Should().Equal("P:z");
    }

    [Fact]
    public void Dcs_CancelledBySub_ReturnsToGround()
    {
        Run("\u001bPqdata\u001aab").Should().Equal("P:ab");
    }
}

public class VtParserCsiTests
{
    private static List<string> Run(string s) => ParserRecorder.Run(Encoding.UTF8.GetBytes(s));

    [Theory]
    [InlineData("38:2::10:20:30", "38,2,10,20,30")]
    [InlineData("38:2:10:20:30", "38,2,10,20,30")]
    [InlineData("38:2:0:10:20:30", "38,2,10,20,30")]
    [InlineData("48:2::1:2:3", "48,2,1,2,3")]
    [InlineData("58:2::1:2:3", "58,2,1,2,3")]
    [InlineData("38:5:196", "38,5,196")]
    [InlineData("48:5:21", "48,5,21")]
    [InlineData("58:5:9", "58,5,9")]
    [InlineData("4:3", "4")]
    [InlineData("4:1", "4")]
    [InlineData("4:0", "24")]
    [InlineData("1;38:2::1:2:3;4", "1,38,2,1,2,3,4")]
    [InlineData("1;99:1;3", "1,3")]
    [InlineData("38:2::300:2:3", "38,2,255,2,3")]
    [InlineData("38;2;1;2;3", "38,2,1,2,3")]
    public void SgrColonForms_AreNormalizedToSemicolonForm(string param, string expected)
    {
        Run("\u001b[" + param + "m").Should().Equal($"CSI:|{expected}|m");
    }

    [Theory]
    [InlineData("38:9")]
    [InlineData("38:2:1")]
    [InlineData("38:5")]
    [InlineData("99:1:2")]
    public void UnknownColonGroup_Alone_IsNotDispatchedAsReset(string param)
    {
        Run("\u001b[" + param + "mx").Should().Equal("P:x");
    }

    [Fact]
    public void ColonInNonSgr_UsesFirstSubParameter()
    {
        Run("\u001b[5:1H").Should().Equal("CSI:|5|H");
    }

    [Theory]
    [InlineData("99999999999", 65535)]
    [InlineData("65536", 65535)]
    [InlineData("65535", 65535)]
    [InlineData("4294967297", 65535)]
    [InlineData("00012", 12)]
    public void HugeParameters_AreClamped(string param, int expected)
    {
        Run("\u001b[" + param + "C").Should().Equal($"CSI:|{expected}|C");
    }

    [Theory]
    [InlineData("\u001b[H", "CSI:||H")]
    [InlineData("\u001b[;5H", "CSI:|0,5|H")]
    [InlineData("\u001b[5;H", "CSI:|5,0|H")]
    [InlineData("\u001b[;;m", "CSI:|0,0,0|m")]
    public void EmptyParameters_AreZero(string seq, string expected)
    {
        Run(seq).Should().Equal(expected);
    }

    [Theory]
    [InlineData("\u001b[>4;1m", "CSI:>|4,1|m")]
    [InlineData("\u001b[4;1m", "CSI:|4,1|m")]
    [InlineData("\u001b[1 q", "CSI: |1|q")]
    [InlineData("\u001b[!p", "CSI:!||p")]
    [InlineData("\u001b[1$r", "CSI:$|1|r")]
    [InlineData("\u001b[?1$p", "CSI:?$|1|p")]
    [InlineData("\u001b[=5;1u", "CSI:=|5,1|u")]
    [InlineData("\u001b[>1u", "CSI:>|1|u")]
    [InlineData("\u001b[<u", "CSI:<||u")]
    [InlineData("\u001b[?25h", "CSI:?|25|h")]
    [InlineData("\u001b[>c", "CSI:>||c")]
    [InlineData("\u001b[1\"p", "CSI:\"|1|p")]
    [InlineData("\u001b[1'}", "CSI:'|1|}")]
    [InlineData("\u001b[1 @", "CSI: |1|@")]
    public void PrivateMarkersAndIntermediates_ReachQualifier(string seq, string expected)
    {
        Run(seq).Should().Equal(expected);
    }

    [Theory]
    [InlineData("\u001b[1?h")]
    [InlineData("\u001b[1 2m")]
    [InlineData("\u001b[1;2\u00e9m")]
    public void MalformedCsi_IsIgnoredUntilFinal(string seq)
    {
        Run("a" + seq + "b").Should().Equal("P:ab");
    }

    [Fact]
    public void C0ControlInsideCsi_IsExecuted_AndSequenceContinues()
    {
        Run("\u001b[1\n2H").Should().Equal("X:0A", "CSI:|12|H");
    }

    [Fact]
    public void DelInsideCsi_IsIgnored()
    {
        Run("\u001b[1\u007f2H").Should().Equal("CSI:|12|H");
    }

    [Fact]
    public void CanCancelsCsi_ThenTextPrints()
    {
        Run("\u001b[31\u0018x").Should().Equal("P:x");
    }

    [Fact]
    public void EscInsideCsi_StartsNewSequence()
    {
        Run("\u001b[31\u001b[32m").Should().Equal("CSI:|32|m");
    }

    [Fact]
    public void QualifierIsClearedBetweenSequences()
    {
        Run("\u001b[?25h\u001b[25h\u001b[1 q\u001b[q").Should().Equal(
            "CSI:?|25|h", "CSI:|25|h", "CSI: |1|q", "CSI:||q");
    }
}

public class VtParserEscTests
{
    private static List<string> Run(string s) => ParserRecorder.Run(Encoding.UTF8.GetBytes(s));

    [Fact]
    public void PlainEscape_FiresBothCallbacks()
    {
        Run("\u001b7").Should().Equal("ESC:7", "ESCSEQ:7");
    }

    [Theory]
    [InlineData("\u001b(0", "ESCSEQ:(0")]
    [InlineData("\u001b(B", "ESCSEQ:(B")]
    [InlineData("\u001b#8", "ESCSEQ:#8")]
    [InlineData("\u001b%G", "ESCSEQ:%G")]
    public void EscapeWithIntermediates_IsNotReportedAsBareFinal(string seq, string expected)
    {
        Run(seq).Should().Equal(expected);
    }

    [Fact]
    public void BackslashAfterEsc_OutsideString_IsDispatchedAsEscape()
    {
        Run("\u001b\\").Should().Equal("ESC:\\", "ESCSEQ:\\");
    }

    [Fact]
    public void EscEsc_RestartsEscape()
    {
        Run("\u001b\u001b[m").Should().Equal("CSI:||m");
    }

    [Fact]
    public void EscFollowedByUtf8_DropsEscAndPrintsChar()
    {
        Run("\u001b中").Should().Equal("P:中");
    }

    [Fact]
    public void ControlInsideEscape_IsExecuted()
    {
        Run("\u001b\r7").Should().Equal("X:0D", "ESC:7", "ESCSEQ:7");
    }
}
