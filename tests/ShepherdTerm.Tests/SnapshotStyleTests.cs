using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Colors and attributes survive snapshot → restore (session.json and the daemon snapshot), the
/// format stays readable both ways (old snapshots load, old readers ignore the styles) and small.
/// </summary>
public class SnapshotStyleTests
{
    private static readonly string Csi = Vt.CSI;

    private static TerminalSession RoundTrip(TerminalSession source, int cols, int rows)
    {
        var json = source.CreateBufferSnapshot().ToJson();
        var restored = Vt.New(cols, rows);
        restored.RestoreBufferSnapshot(TerminalBufferSnapshot.FromJson(json)!);
        return restored;
    }

    private static void SameStyle(TerminalCell actual, TerminalCell expected, string because)
    {
        actual.Attribute.Flags.Should().Be(expected.Attribute.Flags, because);
        actual.Attribute.Foreground.Should().Be(expected.Attribute.Foreground, because);
        actual.Attribute.Background.Should().Be(expected.Attribute.Background, because);
        actual.Attribute.Foreground.IsIndexed.Should().Be(expected.Attribute.Foreground.IsIndexed, because);
        actual.Attribute.Background.IsIndexed.Should().Be(expected.Attribute.Background.IsIndexed, because);
    }

    private static void SameRow(TerminalSession actual, TerminalSession expected, int row)
    {
        for (int c = 0; c < expected.Buffer.Cols; c++)
        {
            var e = expected.Buffer.CellAt(row, c);
            var a = actual.Buffer.CellAt(row, c);
            a.Character.Should().Be(e.Character, $"char at {row},{c}");
            a.LowSurrogate.Should().Be(e.LowSurrogate, $"low surrogate at {row},{c}");
            a.Width.Should().Be(e.Width, $"width at {row},{c}");
            a.Combining.Should().Be(e.Combining, $"combining at {row},{c}");
            SameStyle(a, e, $"style at {row},{c}");
        }
    }

    [Fact]
    public void RoundTrip_KeepsPaletteRgbAndFlags()
    {
        var s = Vt.New(30, 3);
        s.Out($"{Csi}31mred{Csi}0m {Csi}38;2;255;128;0;48;5;4mrgb{Csi}0m {Csi}1;2;3;4;7;9mflg{Csi}0m {Csi}93;101mhi{Csi}0m");

        var t = RoundTrip(s, 30, 3);

        SameRow(t, s, 0);
        t.Buffer.CellAt(0, 0).Attribute.Foreground.Index.Should().Be(1, "palette colors stay indexes so the theme recolors them");
        t.Buffer.CellAt(0, 4).Attribute.Foreground.IsIndexed.Should().BeFalse("truecolor stays RGB");
        t.Buffer.CellAt(0, 4).Attribute.Foreground.Should().Be(new TerminalColor(255, 128, 0));
        t.Buffer.CellAt(0, 4).Attribute.Background.Index.Should().Be(4);
        t.Buffer.CellAt(0, 8).Attribute.Flags.Should().Be(
            CellFlags.Bold | CellFlags.Dim | CellFlags.Italic | CellFlags.Underline | CellFlags.Inverse | CellFlags.Strikethrough);
        t.Buffer.CellAt(0, 3).Attribute.Foreground.IsDefault.Should().BeTrue("the reset between runs stays default");
    }

    [Fact]
    public void RoundTrip_KeepsWideCharsCombiningMarksAndTheirColors()
    {
        var rocket = char.ConvertFromUtf32(0x1F680);
        var acute = char.ConvertFromUtf32(0x0301);
        var s = Vt.New(20, 2);
        s.Out($"{Csi}32m中{Csi}35me{acute}{Csi}44m{rocket}{Csi}0mx");

        var t = RoundTrip(s, 20, 2);

        SameRow(t, s, 0);
        t.Buffer.CellAt(0, 0).Width.Should().Be(2);
        t.Buffer.CellAt(0, 1).Width.Should().Be(0, "the continuation cell of a wide char");
        t.Buffer.CellAt(0, 1).Attribute.Foreground.Index.Should().Be(2, "the continuation keeps the wide char's color");
        t.Buffer.CellAt(0, 2).Combining.Should().Be(acute);
        t.Buffer.CellAt(0, 3).Attribute.Background.Index.Should().Be(4);
        t.Buffer.CellAt(0, 5).Character.Should().Be('x');
    }

    [Fact]
    public void RoundTrip_KeepsCellWidthsThatDifferFromCharWidth()
    {
        var b = new TerminalBuffer(10, 2);
        b.CellAt(0, 0) = new TerminalCell { Character = 'a', Width = 2, Attribute = TerminalAttribute.Default };
        b.CellAt(0, 1) = new TerminalCell { Character = '\0', Width = 0, Attribute = TerminalAttribute.Default };
        b.CellAt(0, 2) = new TerminalCell { Character = 'b', Width = 1, Attribute = TerminalAttribute.Default };

        var snap = b.CreateSnapshot();
        var t = new TerminalBuffer(10, 2);
        t.RestoreSnapshot(TerminalBufferSnapshot.FromJson(snap.ToJson())!);

        t.CellAt(0, 0).Width.Should().Be(2, "the snapshot records widths that re-measuring would change");
        t.CellAt(0, 2).Character.Should().Be('b');
    }

    [Fact]
    public void RoundTrip_KeepsBackgroundOfTrailingBlanks()
    {
        var s = Vt.New(10, 2);
        s.Out($"ab{Csi}44m   {Csi}0m");

        var snap = s.CreateBufferSnapshot();
        snap.ScreenLines[0].Should().Be("ab", "the text stays trimmed as before");

        var t = RoundTrip(s, 10, 2);
        for (int c = 2; c < 5; c++)
            t.Buffer.CellAt(0, c).Attribute.Background.Index.Should().Be(4, $"col {c} had a blue background");
        t.Buffer.CellAt(0, 5).Attribute.Background.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void RoundTrip_KeepsScrollbackColors()
    {
        var s = Vt.New(10, 2);
        s.Out($"{Csi}31mone{Csi}0m\r\n{Csi}32mtwo{Csi}0m\r\nthree\r\nfour");
        s.Buffer.ScrollbackCount.Should().Be(2);

        var t = RoundTrip(s, 10, 2);

        t.Buffer.ScrollbackCount.Should().Be(2);
        t.Buffer.GetScrollbackLine(0)![0].Attribute.Foreground.Index.Should().Be(1);
        t.Buffer.GetScrollbackLine(1)![0].Attribute.Foreground.Index.Should().Be(2);
        t.Screen().Should().Be("three\nfour");
    }

    [Fact]
    public void PlainSnapshot_HasNoStyleProperties()
    {
        var s = Vt.New(10, 2);
        s.Out("plain");

        var snap = s.CreateBufferSnapshot();
        snap.HasStyles.Should().BeFalse();
        snap.ToJson().Should().NotContain("Styles").And.NotContain("StyleTable");
    }

    [Fact]
    public void OldFormatSnapshot_LoadsAsPlainText()
    {
        // What Shepherd Term wrote before styles existed (daemon: default JSON names).
        const string json = """{"Cols":10,"Rows":2,"CursorRow":1,"CursorCol":2,"ScrollbackLines":["old"],"ScreenLines":["hello","wo"]}""";

        var snap = TerminalBufferSnapshot.FromJson(json)!;
        var t = Vt.New(10, 2);
        t.RestoreBufferSnapshot(snap);

        t.Screen().Should().Be("hello\nwo");
        Vt.ScrollbackText(t.Buffer, 0).Should().StartWith("old");
        t.Buffer.CellAt(0, 0).Attribute.Foreground.IsDefault.Should().BeTrue();
        t.Buffer.CursorCol.Should().Be(2);
    }

    /// <summary>The snapshot class of older Shepherd Term versions (text only).</summary>
    private sealed class LegacySnapshot
    {
        public int Cols { get; set; }
        public int Rows { get; set; }
        public int CursorRow { get; set; }
        public int CursorCol { get; set; }
        public List<string> ScrollbackLines { get; set; } = [];
        public List<string> ScreenLines { get; set; } = [];
    }

    [Fact]
    public void StyledSnapshot_IsReadableByOlderReaders()
    {
        var s = Vt.New(10, 2);
        s.Out($"{Csi}31mred{Csi}0m\r\nok");

        var json = s.CreateBufferSnapshot().ToJson();
        json.Should().Contain("\"ScreenStyles\"", "the daemon keeps default JSON names");

        // Older apps deserialize with JsonSerializer defaults: unknown properties are ignored.
        var legacy = JsonSerializer.Deserialize<LegacySnapshot>(json)!;
        legacy.ScreenLines.Should().Equal("red", "ok");
        legacy.Cols.Should().Be(10);
    }

    [Fact]
    public void MalformedStyles_AreIgnoredAndTextStillRestores()
    {
        var snap = new TerminalBufferSnapshot
        {
            Cols = 10, Rows = 3,
            ScreenLines = ["abc", "def", "ghi"],
            StyleTable = ["", "zz;;", "1"],
            ScreenStyles = ["1*3", "x*2,,", "2*99|w"],
        };

        var t = Vt.New(10, 3);
        t.Invoking(x => x.RestoreBufferSnapshot(snap)).Should().NotThrow();

        t.Screen().Should().Be("abc\ndef\nghi");
        t.Buffer.CellAt(0, 0).Attribute.Foreground.IsDefault.Should().BeTrue("a malformed table entry is the default style");
        t.Buffer.CellAt(1, 0).Attribute.Foreground.IsDefault.Should().BeTrue("a malformed line is ignored");
        t.Buffer.CellAt(2, 0).Attribute.Foreground.Index.Should().Be(1, "runs are cut at the row's end");
    }

    [Fact]
    public void StyleCodec_FormatsCompactEntries()
    {
        SnapshotStyleCodec.FormatStyle(TerminalAttribute.Default).Should().Be("");
        SnapshotStyleCodec.FormatStyle(new TerminalAttribute { Foreground = TerminalColor.FromPalette(1), Background = TerminalColor.Default }).Should().Be("1");
        SnapshotStyleCodec.FormatStyle(new TerminalAttribute { Foreground = TerminalColor.Default, Background = TerminalColor.Default, Flags = CellFlags.Bold }).Should().Be(";;1");
        SnapshotStyleCodec.FormatStyle(new TerminalAttribute { Foreground = new TerminalColor(0xFF, 0x88, 0x00), Background = TerminalColor.FromPalette(4), Flags = CellFlags.Bold | CellFlags.Underline })
            .Should().Be("#FF8800;4;9");
    }

    [Fact]
    public void SessionJson_RoundTripKeepsColors()
    {
        var s = Vt.New(12, 2);
        s.Out($"{Csi}36mcyan{Csi}0m {Csi}48;2;1;2;3mbg{Csi}0m");

        var ws = new Workspace { Name = "w" };
        var surface = new Surface { Name = "T" };
        ws.Surfaces.Add(surface);
        var paneId = surface.RootSplitNode.PaneId!;
        surface.PaneSnapshots[paneId] = new PaneStateSnapshot { BufferSnapshot = s.CreateBufferSnapshot() };

        var dir = Path.Combine(Path.GetTempPath(), "sterm-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "session.json");
            Directory.CreateDirectory(dir);
            var state = SessionPersistenceService.BuildState([ws], 0, 0, 0, 800, 600, false, 280, true, false);
            SessionPersistenceService.Save(state, path);
            File.ReadAllText(path).Should().Contain("\"screenStyles\"");

            var loaded = SessionPersistenceService.Load(path)!;
            var snap = loaded.Workspaces[0].Surfaces[0].PaneSnapshots[paneId].BufferSnapshot!;
            var t = Vt.New(12, 2);
            t.RestoreBufferSnapshot(snap);

            SameRow(t, s, 0);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Clone_CopiesStyles()
    {
        var s = Vt.New(10, 2);
        s.Out($"{Csi}31mx");
        var snap = s.CreateBufferSnapshot();

        var clone = snap.Clone();
        snap.ScreenStyles![0] = "";

        clone.ScreenStyles![0].Should().NotBeEmpty();
        clone.StyleTable.Should().Equal(snap.StyleTable);
    }

    /// <summary>3000 lines of typical colorful output (prompts, ls, diffs, syntax highlighting).</summary>
    private static TerminalSession ColorfulScrollback()
    {
        var s = new TerminalSession("size", 120, 30);
        var sb = new StringBuilder();
        var words = new[] { "src", "build", "README.md", "Program.cs", "tests", "node_modules", "dist", "package.json" };
        for (int i = 0; i < 3030; i++)
        {
            switch (i % 5)
            {
                case 0: // prompt
                    sb.Append($"{Csi}1;32muser@host{Csi}0m:{Csi}1;34m~/src/project{Csi}0m$ {Csi}33mgit{Csi}0m status --short {i}");
                    break;
                case 1: // ls --color
                    for (int w = 0; w < 6; w++)
                        sb.Append($"{Csi}{(w % 2 == 0 ? "1;34" : "32")}m{words[(i + w) % words.Length]}{Csi}0m  ");
                    break;
                case 2: // diff
                    sb.Append(i % 2 == 0 ? $"{Csi}32m+    var value = Compute({i}); // added line{Csi}0m" : $"{Csi}31m-    var value = Old({i}); // removed line{Csi}0m");
                    break;
                case 3: // syntax highlighting with truecolor
                    sb.Append($"{Csi}38;2;198;120;221mpublic{Csi}0m {Csi}38;2;97;175;239mstatic{Csi}0m {Csi}38;2;229;192;123mint{Csi}0m Method{i}({Csi}38;2;229;192;123mstring{Csi}0m arg) {{ {Csi}38;5;245m// comment {i}{Csi}0m");
                    break;
                default: // plain log line
                    sb.Append($"[{i:D5}] {Csi}2minfo{Csi}0m processing item {i} of the batch, nothing special here");
                    break;
            }
            sb.Append("\r\n");
        }
        s.Out(sb.ToString());
        return s;
    }

    [Fact]
    public void ColorfulScrollback_StaysWithinSizeBudget()
    {
        var s = ColorfulScrollback();
        var styled = s.CreateBufferSnapshot(maxScrollbackLines: 3000);
        styled.ScrollbackLines.Count.Should().Be(3000);
        styled.HasStyles.Should().BeTrue();

        var textOnly = styled.Clone();
        textOnly.StyleTable = null;
        textOnly.ScreenStyles = null;
        textOnly.ScrollbackStyles = null;

        // Daemon format (compact) and session.json format (indented camelCase).
        var sessionOptions = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        double daemonRatio = (double)styled.ToJson().Length / textOnly.ToJson().Length;
        double sessionRatio = (double)JsonSerializer.Serialize(styled, sessionOptions).Length / JsonSerializer.Serialize(textOnly, sessionOptions).Length;

        daemonRatio.Should().BeLessThanOrEqualTo(2.5, "styles must stay compact in the daemon snapshot");
        sessionRatio.Should().BeLessThanOrEqualTo(2.5, "styles must stay compact in session.json");
        styled.StyleTable!.Count.Should().BeLessThan(32, "repeated styles share table entries");
    }

    [Fact]
    public void PerCellTruecolorGradient_IsCappedByTheStyleTable()
    {
        var s = new TerminalSession("grad", 100, 10);
        var sb = new StringBuilder();
        for (int line = 0; line < 200; line++)
        {
            for (int c = 0; c < 100; c++)
                sb.Append($"{Csi}38;2;{line % 256};{c * 2};{(line * 7 + c) % 256}m#");
            sb.Append($"{Csi}0m\r\n");
        }
        s.Out(sb.ToString());

        var snap = s.CreateBufferSnapshot();
        snap.StyleTable!.Count.Should().BeLessThanOrEqualTo(SnapshotStyleCodec.MaxStyles);

        var t = new TerminalSession("grad2", 100, 10);
        t.Invoking(x => x.RestoreBufferSnapshot(TerminalBufferSnapshot.FromJson(snap.ToJson())!)).Should().NotThrow();
        t.Buffer.ScrollbackCount.Should().Be(snap.ScrollbackLines.Count);
    }
}

[Collection("DaemonIpc")]
public class DaemonSnapshotStyleTests
{
    [Fact]
    public async Task DaemonSnapshot_CarriesColorsToTheApp()
    {
        var source = Vt.New(20, 3);
        source.Out($"{Vt.CSI}31mred{Vt.CSI}0m {Vt.CSI}38;2;10;20;30mrgb{Vt.CSI}0m");

        using var d = new InProcDaemon();
        d.Host.SnapshotJson = _ => source.CreateBufferSnapshot().ToJson();
        var c = d.Connect();
        await c.CreateSessionAsync("p", 20, 3);

        var json = await c.GetSnapshotAsync("p");
        var snap = TerminalBufferSnapshot.FromJson(json);
        snap.Should().NotBeNull();

        var app = Vt.New(20, 3);
        app.RestoreBufferSnapshot(snap!);
        app.Line(0).Should().Be("red rgb");
        app.Buffer.CellAt(0, 0).Attribute.Foreground.Index.Should().Be(1);
        app.Buffer.CellAt(0, 4).Attribute.Foreground.Should().Be(new TerminalColor(10, 20, 30));
    }

    [Fact]
    public async Task OlderDaemonSnapshot_WithoutStyles_StillRestores()
    {
        using var d = new InProcDaemon();
        d.Host.SnapshotJson = _ => """{"Cols":20,"Rows":3,"CursorRow":0,"CursorCol":5,"ScrollbackLines":[],"ScreenLines":["hello"]}""";
        var c = d.Connect();
        await c.CreateSessionAsync("p", 20, 3);

        var snap = TerminalBufferSnapshot.FromJson(await c.GetSnapshotAsync("p"));
        var app = Vt.New(20, 3);
        app.RestoreBufferSnapshot(snap!);

        app.Line(0).Should().Be("hello");
        snap!.HasStyles.Should().BeFalse();
    }
}
