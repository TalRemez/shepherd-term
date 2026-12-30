using System.Reflection;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

// Additional coverage for CharWidth, OscHandler, UrlDetector and TerminalSelection.
// Non-ASCII code points are built with U(...) to keep the source free of escape ambiguity.

namespace ShepherdTerm.Tests;

public class CharWidthTableTests
{
    [Theory]
    // ASCII / Latin / Greek / Cyrillic
    [InlineData(0x41, 1)]
    [InlineData(0x7E, 1)]
    [InlineData(0xE9, 1)]     // e acute
    [InlineData(0xAD, 1)]     // soft hyphen (visible in terminals)
    [InlineData(0x100, 1)]
    [InlineData(0x3B1, 1)]    // Greek alpha
    [InlineData(0x416, 1)]    // Cyrillic Zhe
    // Ambiguous width stays narrow
    [InlineData(0xB1, 1)]
    [InlineData(0x2026, 1)]
    [InlineData(0x2500, 1)]   // box drawing
    [InlineData(0x25A0, 1)]
    [InlineData(0x2588, 1)]   // full block
    // CJK / kana / Hangul
    [InlineData(0x4E2D, 2)]
    [InlineData(0x9FFF, 2)]
    [InlineData(0x3000, 2)]   // ideographic space
    [InlineData(0x3042, 2)]   // hiragana A
    [InlineData(0x30A2, 2)]   // katakana A
    [InlineData(0xAC00, 2)]   // Hangul syllable GA
    [InlineData(0xD7A3, 2)]
    [InlineData(0x1100, 2)]   // Hangul Jamo leading consonant
    [InlineData(0x20000, 2)]  // CJK Ext B
    [InlineData(0x2A6DF, 2)]
    [InlineData(0x30000, 2)]  // CJK Ext G
    // Fullwidth / halfwidth forms
    [InlineData(0xFF21, 2)]   // fullwidth A
    [InlineData(0xFF01, 2)]
    [InlineData(0xFFE0, 2)]
    [InlineData(0xFF71, 1)]   // halfwidth katakana
    [InlineData(0xFFE8, 1)]   // halfwidth forms light vertical
    // Emoji_Presentation=Yes -> wide
    [InlineData(0x1F600, 2)]
    [InlineData(0x1F680, 2)]
    [InlineData(0x1F44D, 2)]
    [InlineData(0x1F9D1, 2)]
    [InlineData(0x1FAE0, 2)]
    [InlineData(0x231A, 2)]   // watch
    [InlineData(0x26A1, 2)]   // high voltage
    [InlineData(0x2705, 2)]   // check mark button
    [InlineData(0x1F004, 2)]  // mahjong red dragon
    // Text-presentation emoji -> narrow (ConPTY lays them out in 1 cell)
    [InlineData(0x2764, 1)]   // heavy black heart
    [InlineData(0x263A, 1)]
    [InlineData(0x2600, 1)]
    [InlineData(0x1F5A5, 1)]  // desktop computer
    [InlineData(0x1F6E0, 1)]  // hammer and wrench
    [InlineData(0x1F321, 1)]  // thermometer
    [InlineData(0x1F3F7, 1)]  // label
    [InlineData(0x1F54A, 1)]  // dove
    [InlineData(0x1F6CB, 1)]  // couch and lamp
    [InlineData(0x1F5E8, 1)]  // left speech bubble
    // Private Use Area (Nerd Font icons) -> narrow
    [InlineData(0xE000, 1)]
    [InlineData(0xE0B0, 1)]   // powerline arrow
    [InlineData(0xF8FF, 1)]
    [InlineData(0xF0001, 1)]
    [InlineData(0x100000, 1)]
    // Zero width: combining, enclosing, format, variation selectors, Jamo medial/final
    [InlineData(0x301, 0)]
    [InlineData(0x20DD, 0)]
    [InlineData(0x3099, 0)]   // combining kana voiced mark (Mn inside a W block)
    [InlineData(0x200B, 0)]
    [InlineData(0x200C, 0)]
    [InlineData(0x200D, 0)]
    [InlineData(0x200E, 0)]   // LRM
    [InlineData(0x2060, 0)]
    [InlineData(0xFEFF, 0)]
    [InlineData(0xFE0E, 0)]   // VS15
    [InlineData(0xFE0F, 0)]   // VS16
    [InlineData(0xE0101, 0)]
    [InlineData(0xE0041, 0)]  // tag latin A
    [InlineData(0x1161, 0)]   // Hangul Jamo medial
    [InlineData(0x11A8, 0)]   // Hangul Jamo final
    [InlineData(0xD7B0, 0)]
    // Visible prepended concatenation mark (Cf) stays width 1
    [InlineData(0x0600, 1)]
    public void Width_Samples(int cp, int width)
    {
        CharWidth.Of(cp).Should().Be(width, $"U+{cp:X4}");
    }

    [Fact]
    public void WideRanges_AreSortedNonOverlappingAndMerged()
    {
        var field = typeof(CharWidth).GetField("WideRanges", BindingFlags.NonPublic | BindingFlags.Static)!;
        var ranges = ((int Start, int End)[])field.GetValue(null)!;

        ranges.Should().NotBeEmpty();
        for (int i = 0; i < ranges.Length; i++)
        {
            ranges[i].Start.Should().BeLessThanOrEqualTo(ranges[i].End);
            if (i > 0)
                ranges[i].Start.Should().BeGreaterThan(ranges[i - 1].End + 1, "adjacent ranges must be merged");
        }
    }

    [Fact]
    public void Width_IsAlwaysZeroOneOrTwo()
    {
        for (int cp = 0; cp <= 0x10FFFF; cp += 7)
            CharWidth.Of(cp).Should().BeInRange(0, 2);
    }

    [Fact]
    public void TextPresentationEmoji_AdvancesCursorOneCell()
    {
        var s = Vt.New();
        s.Out("a" + U(0x1F5A5) + "b");

        s.Buffer.CursorCol.Should().Be(3);
        s.Buffer.CellAt(0, 2).Character.Should().Be('b');
    }

    [Fact]
    public void PresentationEmoji_AdvancesCursorTwoCells()
    {
        var s = Vt.New();
        s.Out("a" + U(0x1F600) + "b");

        s.Buffer.CursorCol.Should().Be(4);
        s.Buffer.CellAt(0, 3).Character.Should().Be('b');
    }

    private static string U(int cp) => char.ConvertFromUtf32(cp);
}

public class OscHandlerMoreTests
{
    private static (OscHandler h, List<string> dirs, List<(string t, string? s, string b)> notes, List<string> titles) Make()
    {
        var h = new OscHandler();
        var dirs = new List<string>();
        var notes = new List<(string, string?, string)>();
        var titles = new List<string>();
        h.WorkingDirectoryChanged += dirs.Add;
        h.NotificationReceived += (t, s, b) => notes.Add((t, s, b));
        h.TitleChanged += titles.Add;
        return (h, dirs, notes, titles);
    }

    private static string Win(string forwardSlashPath) => forwardSlashPath.Replace('/', (char)92);

    [Theory]
    [InlineData("9;1;1000")]
    [InlineData("9;2;Hello box")]
    [InlineData("9;3;Tab title")]
    [InlineData("9;4;1;50")]
    [InlineData("9;4;0")]
    [InlineData("9;5")]
    [InlineData("9;6;macro")]
    [InlineData("9;7;cmd")]
    [InlineData("9;8;PATH")]
    [InlineData("9;10")]
    [InlineData("9;11;x")]
    [InlineData("9;12")]
    public void ConEmuSubcommands_DoNotNotify(string osc)
    {
        var (h, dirs, notes, _) = Make();
        h.Handle(osc);

        notes.Should().BeEmpty();
        dirs.Should().BeEmpty();
    }

    [Fact]
    public void Osc9_9_QuotedPath_ReportsWorkingDirectory()
    {
        var (h, dirs, notes, _) = Make();
        h.Handle("9;9;\"" + Win("C:/src/my repo") + "\"");

        notes.Should().BeEmpty();
        dirs.Should().Equal(Win("C:/src/my repo"));
    }

    [Fact]
    public void Osc9_9_UnquotedPath_ReportsWorkingDirectory()
    {
        var (h, dirs, _, _) = Make();
        h.Handle("9;9;" + Win("D:/work"));

        dirs.Should().Equal(Win("D:/work"));
    }

    [Fact]
    public void Osc9_9_ThroughSession_SetsWorkingDirectory()
    {
        var s = Vt.New();
        int notifications = 0;
        s.NotificationReceived += (_, _, _) => notifications++;
        s.Out(Vt.ESC + "]9;9;\"" + Win("C:/Users/me") + "\"" + Vt.BEL + "PS> ");

        notifications.Should().Be(0);
        s.WorkingDirectory.Should().Be(Win("C:/Users/me"));
        s.Line(0).Should().Be("PS>");
    }

    [Theory]
    [InlineData("9;Build finished", "Build finished")]
    [InlineData("9;3 files changed", "3 files changed")]
    [InlineData("9;13;not a subcommand", "13;not a subcommand")]
    [InlineData("9;42", "42")]
    public void Osc9_PlainText_IsNotification(string osc, string body)
    {
        var (h, _, notes, _) = Make();
        h.Handle(osc);

        notes.Should().ContainSingle().Which.b.Should().Be(body);
    }

    [Theory]
    [InlineData("file://host/C:/Users/x", "C:/Users/x")]
    [InlineData("file:///C:/Users/x", "C:/Users/x")]
    [InlineData("file://localhost/c:/a%20b/c", "c:/a b/c")]
    [InlineData("file://C:/tmp", "C:/tmp")]
    [InlineData("file://host/D:", "D:/")]
    public void Osc7_WindowsDrivePaths(string uri, string expected)
    {
        OscHandler.ParseWorkingDirectory(uri).Should().Be(Win(expected));
    }

    [Theory]
    [InlineData("file://myhost/home/u/My%20Docs", "/home/u/My Docs")]
    [InlineData("file:///tmp", "/tmp")]
    [InlineData("file://h/caf%C3%A9", "/caf\u00e9")]
    [InlineData("kitty-shell-cwd://h/srv/x", "/srv/x")]
    [InlineData("/plain/path", "/plain/path")]
    public void Osc7_PosixAndPlainPaths(string uri, string expected)
    {
        OscHandler.ParseWorkingDirectory(uri).Should().Be(expected);
    }

    [Fact]
    public void Osc7_PlainWindowsPath_IsPassedThrough()
    {
        OscHandler.ParseWorkingDirectory(Win("C:/x/y")).Should().Be(Win("C:/x/y"));
    }

    [Fact]
    public void Osc7_HostOnly_RaisesNothing()
    {
        var (h, dirs, _, _) = Make();
        h.Handle("7;file://host");

        dirs.Should().BeEmpty();
    }

    [Fact]
    public void Osc7_RaisesEvent()
    {
        var (h, dirs, notes, _) = Make();
        h.Handle("7;file://host/C:/Users/test/project");

        dirs.Should().Equal(Win("C:/Users/test/project"));
        notes.Should().BeEmpty();
    }

    [Fact]
    public void Osc99_Legacy_WithSubtitle()
    {
        var (h, _, notes, _) = Make();
        h.Handle("99;t=Title;s=Sub;b=Body");

        notes.Should().ContainSingle().Which.Should().Be(("Title", "Sub", "Body"));
    }

    [Fact]
    public void Osc99_PlainBody()
    {
        var (h, _, notes, _) = Make();
        h.Handle("99;just text");

        notes.Should().ContainSingle().Which.b.Should().Be("just text");
    }

    [Fact]
    public void Osc99_Kitty_TitleThenBody_ChunksCombine()
    {
        var (h, _, notes, _) = Make();
        h.Handle("99;i=1:d=0;Claude");
        notes.Should().BeEmpty();
        h.Handle("99;i=1:p=body;Waiting for input");

        notes.Should().ContainSingle().Which.Should().Be(("Claude", null, "Waiting for input"));
    }

    [Fact]
    public void Osc99_Kitty_SimpleMessage()
    {
        var (h, _, notes, _) = Make();
        h.Handle("99;;Hello world");

        notes.Should().ContainSingle().Which.b.Should().Be("Hello world");
    }

    [Fact]
    public void Osc99_Kitty_Base64Payload()
    {
        var (h, _, notes, _) = Make();
        h.Handle("99;e=1;" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("Done!")));

        notes.Should().ContainSingle().Which.b.Should().Be("Done!");
    }

    [Fact]
    public void Osc99_Kitty_Query_DoesNotNotify()
    {
        var (h, _, notes, _) = Make();
        h.Handle("99;i=x:p=?;");

        notes.Should().BeEmpty();
    }

    [Fact]
    public void Osc777_Notify_TitleOnly()
    {
        var (h, _, notes, _) = Make();
        h.Handle("777;notify;Only title");

        notes.Should().ContainSingle().Which.Should().Be(("Only title", null, ""));
    }

    [Fact]
    public void Osc777_Notify_BodyMayContainSemicolons()
    {
        var (h, _, notes, _) = Make();
        h.Handle("777;notify;T;a;b;c");

        notes.Should().ContainSingle().Which.b.Should().Be("a;b;c");
    }

    [Theory]
    [InlineData("777;precmd")]
    [InlineData("777;preexec")]
    [InlineData("777;container;push;x")]
    public void Osc777_NonNotify_IsIgnored(string osc)
    {
        var (h, _, notes, _) = Make();
        h.Handle(osc);

        notes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("0;T0", "T0")]
    [InlineData("2;T2", "T2")]
    [InlineData("2;", "")]
    public void Osc0And2_SetTitle(string osc, string title)
    {
        var (h, _, _, titles) = Make();
        h.Handle(osc);

        titles.Should().Equal(title);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc;def")]
    [InlineData("-9;x")]
    [InlineData("1;icon")]
    [InlineData("8;;https://x")]
    public void UnknownOrInvalid_RaisesNothing(string osc)
    {
        var (h, dirs, notes, titles) = Make();
        h.Handle(osc);

        dirs.Should().BeEmpty();
        notes.Should().BeEmpty();
        titles.Should().BeEmpty();
    }

    [Fact]
    public void Osc133_PayloadIsPassed()
    {
        var h = new OscHandler();
        (char m, string? p)? got = null;
        h.ShellPromptMarker += (m, p) => got = (m, p);
        h.Handle("133;D;1");

        got.Should().Be(('D', "1"));
    }
}

public class UrlDetectorMoreTests
{
    [Theory]
    [InlineData("go to https://a.com.", "https://a.com")]
    [InlineData("https://a.com, ok", "https://a.com")]
    [InlineData("https://a.com; next", "https://a.com")]
    [InlineData("see https://a.com:", "https://a.com")]
    [InlineData("wow https://a.com!", "https://a.com")]
    [InlineData("is it https://a.com?", "https://a.com")]
    [InlineData("https://a.com/x?q=1.", "https://a.com/x?q=1")]
    [InlineData("https://a.com/x...", "https://a.com/x")]
    [InlineData("https://a.com:8080/p", "https://a.com:8080/p")]
    public void TrailingPunctuation_IsExcluded(string line, string expected)
    {
        UrlDetector.FindUrls(line).Should().ContainSingle().Which.url.Should().Be(expected);
    }

    [Theory]
    [InlineData("(https://a.com/x)", "https://a.com/x")]
    [InlineData("[https://a.com/x]", "https://a.com/x")]
    [InlineData("{https://a.com/x}", "https://a.com/x")]
    [InlineData("<https://a.com/x>", "https://a.com/x")]
    [InlineData("\"https://a.com/x\"", "https://a.com/x")]
    [InlineData("'https://a.com/x'", "https://a.com/x")]
    [InlineData("(see https://a.com/x).", "https://a.com/x")]
    public void EnclosingPunctuation_IsExcluded(string line, string expected)
    {
        UrlDetector.FindUrls(line).Should().ContainSingle().Which.url.Should().Be(expected);
    }

    [Theory]
    [InlineData("https://en.wikipedia.org/wiki/Foo_(bar)", "https://en.wikipedia.org/wiki/Foo_(bar)")]
    [InlineData("(https://en.wikipedia.org/wiki/Foo_(bar))", "https://en.wikipedia.org/wiki/Foo_(bar)")]
    [InlineData("see https://en.wikipedia.org/wiki/Foo_(bar).", "https://en.wikipedia.org/wiki/Foo_(bar)")]
    [InlineData("http://h/a[1]", "http://h/a[1]")]
    public void BalancedBrackets_AreKept(string line, string expected)
    {
        UrlDetector.FindUrls(line).Should().ContainSingle().Which.url.Should().Be(expected);
    }

    [Fact]
    public void Columns_AreInclusiveAndAfterTrimming()
    {
        var line = "x (https://a.io/p).";
        var u = UrlDetector.FindUrls(line).Should().ContainSingle().Subject;

        u.startCol.Should().Be(3);
        u.endCol.Should().Be(3 + "https://a.io/p".Length - 1);
        line.Substring(u.startCol, u.endCol - u.startCol + 1).Should().Be(u.url);
    }

    [Fact]
    public void MultipleUrls_AreAllFound()
    {
        var urls = UrlDetector.FindUrls("a https://x.io, b ftp://y.org/f; c file:///C:/z");

        urls.Select(u => u.url).Should().Equal("https://x.io", "ftp://y.org/f", "file:///C:/z");
    }

    [Theory]
    [InlineData("https://")]
    [InlineData("see https://.")]
    [InlineData("no urls here")]
    [InlineData("")]
    public void NoUrl_ReturnsEmpty(string line)
    {
        UrlDetector.FindUrls(line).Should().BeEmpty();
    }

    [Fact]
    public void RowWithCjk_ColumnsMapToCells()
    {
        var s = Vt.New(40, 2);
        s.Out("中文 https://a.io/x.");
        var row = UrlDetector.GetRowText(s.Buffer, 0);

        row.Length.Should().Be(40);
        var u = UrlDetector.FindUrls(row).Should().ContainSingle().Subject;
        u.url.Should().Be("https://a.io/x");
        u.startCol.Should().Be(5);
        s.Buffer.CellAt(0, u.startCol).Character.Should().Be('h');
        s.Buffer.CellAt(0, u.endCol).Character.Should().Be('x');
    }

    [Fact]
    public void RowWithEmoji_ColumnsMapToCells()
    {
        var s = Vt.New(40, 2);
        s.Out(char.ConvertFromUtf32(0x1F680) + " https://a.io");
        var u = UrlDetector.FindUrls(UrlDetector.GetRowText(s.Buffer, 0)).Should().ContainSingle().Subject;

        u.startCol.Should().Be(3);
        u.url.Should().Be("https://a.io");
    }

    [Fact]
    public void UrlContainingCjk_SpansContinuationCells()
    {
        var s = Vt.New(60, 2);
        s.Out("https://ja.wikipedia.org/wiki/日本 next");
        var u = UrlDetector.FindUrls(UrlDetector.GetRowText(s.Buffer, 0)).Should().ContainSingle().Subject;

        u.url.Should().Be("https://ja.wikipedia.org/wiki/日本");
        u.startCol.Should().Be(0);
        u.endCol.Should().Be("https://ja.wikipedia.org/wiki/".Length + 3); // two wide chars = 4 cells
    }

    [Fact]
    public void GetRowText_OutOfRange_IsEmpty()
    {
        var s = Vt.New(10, 2);
        UrlDetector.GetRowText(s.Buffer, -1).Should().BeEmpty();
        UrlDetector.GetRowText(s.Buffer, 2).Should().BeEmpty();
    }
}

public class TerminalSelectionMoreTests
{
    private static string U(int cp) => char.ConvertFromUtf32(cp);

    [Theory]
    [InlineData(0)]
    [InlineData(1)] // continuation cell of the first char
    [InlineData(5)]
    [InlineData(7)] // continuation cell of the last char
    public void SelectWord_Cjk_FromAnyCell(int col)
    {
        var s = Vt.New();
        s.Out("你好世界 x");
        var sel = new TerminalSelection();
        sel.SelectWord(s.Buffer, 0, col);

        sel.GetSelectedText(s.Buffer).Should().Be("你好世界");
        sel.Start!.Value.Col.Should().Be(0);
        sel.End!.Value.Col.Should().Be(7);
    }

    [Fact]
    public void SelectWord_CjkBetweenSpaces()
    {
        var s = Vt.New();
        s.Out("abc 你好 def");
        var sel = new TerminalSelection();
        sel.SelectWord(s.Buffer, 0, 5);

        sel.GetSelectedText(s.Buffer).Should().Be("你好");
    }

    [Fact]
    public void SelectWord_MixedLatinAndCjk()
    {
        var s = Vt.New();
        s.Out("ab中文cd ef");
        var sel = new TerminalSelection();
        sel.SelectWord(s.Buffer, 0, 7);

        sel.GetSelectedText(s.Buffer).Should().Be("ab中文cd");
    }

    [Fact]
    public void SelectWord_HangulWord()
    {
        var s = Vt.New();
        s.Out("x 한국어 y");
        var sel = new TerminalSelection();
        sel.SelectWord(s.Buffer, 0, 3);

        sel.GetSelectedText(s.Buffer).Should().Be("한국어");
    }

    [Fact]
    public void SelectWord_SupplementaryCjk()
    {
        var s = Vt.New();
        var word = U(0x20000) + U(0x20001);
        s.Out("a " + word + " b");
        var sel = new TerminalSelection();
        sel.SelectWord(s.Buffer, 0, 3);

        sel.GetSelectedText(s.Buffer).Should().Be(word);
    }

    [Fact]
    public void SelectWord_HyphenAndUnderscore_AreWordChars()
    {
        var s = Vt.New(30, 2);
        s.Out("run my-cool_name now");
        var sel = new TerminalSelection();
        sel.SelectWord(s.Buffer, 0, 6);

        sel.GetSelectedText(s.Buffer).Should().Be("my-cool_name");
    }

    [Fact]
    public void SelectWord_OnEmojiContinuation_SelectsWholeGlyph()
    {
        var s = Vt.New();
        s.Out("a " + U(0x1F680) + " b");
        var sel = new TerminalSelection();
        sel.SelectWord(s.Buffer, 0, 3);

        sel.GetSelectedText(s.Buffer).Should().Be(U(0x1F680));
    }

    [Fact]
    public void SelectWord_OnSpace_SelectsSingleCell()
    {
        var s = Vt.New();
        s.Out("ab cd");
        var sel = new TerminalSelection();
        sel.SelectWord(s.Buffer, 0, 2);

        sel.Start!.Value.Col.Should().Be(2);
        sel.End!.Value.Col.Should().Be(2);
    }

    [Fact]
    public void SelectWord_OutOfRange_DoesNothing()
    {
        var s = Vt.New();
        var sel = new TerminalSelection();
        sel.SelectWord(s.Buffer, 0, 50);

        sel.HasSelection.Should().BeFalse();
    }

    [Fact]
    public void GetSelectedText_StartingOnContinuation_IncludesWideChar()
    {
        var s = Vt.New();
        s.Out("中文字");
        var sel = new TerminalSelection();
        sel.StartSelection(0, 3);
        sel.ExtendSelection(0, 5);

        sel.GetSelectedText(s.Buffer).Should().Be("文字");
    }

    [Fact]
    public void GetSelectedText_EndingOnLeadCell_IncludesWideChar()
    {
        var s = Vt.New();
        s.Out("中文字");
        var sel = new TerminalSelection();
        sel.StartSelection(0, 0);
        sel.ExtendSelection(0, 2);

        sel.GetSelectedText(s.Buffer).Should().Be("中文");
    }

    [Fact]
    public void GetSelectedText_Backwards_WithSupplementaryChars()
    {
        var s = Vt.New();
        var text = "x" + U(0x20000) + U(0x1F600) + U(0xE0B0) + "y";
        s.Out(text);
        var sel = new TerminalSelection();
        sel.StartSelection(0, 19);
        sel.ExtendSelection(0, 0);

        sel.GetSelectedText(s.Buffer).Should().Be(text);
    }

    [Fact]
    public void GetSelectedText_TextPresentationEmoji_IsOneCell()
    {
        var s = Vt.New();
        s.Out(U(0x1F5A5) + "ab");
        var sel = new TerminalSelection();
        sel.StartSelection(0, 0);
        sel.ExtendSelection(0, 1);

        sel.GetSelectedText(s.Buffer).Should().Be(U(0x1F5A5) + "a");
    }

    [Fact]
    public void GetSelectedText_MultiLineWithWideChars()
    {
        var s = Vt.New(10, 3);
        s.Out("ab中\r\n文cd");
        var sel = new TerminalSelection();
        sel.StartSelection(0, 3); // continuation of 中
        sel.ExtendSelection(1, 1); // continuation of 文

        sel.GetSelectedText(s.Buffer).Should().Be("中" + Environment.NewLine + "文");
    }

    [Fact]
    public void IsSelected_ReflectsNormalizedRange()
    {
        var sel = new TerminalSelection();
        sel.StartSelection(2, 5);
        sel.ExtendSelection(0, 3);

        sel.IsSelected(0, 2).Should().BeFalse();
        sel.IsSelected(0, 3).Should().BeTrue();
        sel.IsSelected(1, 0).Should().BeTrue();
        sel.IsSelected(2, 5).Should().BeTrue();
        sel.IsSelected(2, 6).Should().BeFalse();
    }
}
