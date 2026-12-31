using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;
using static ShepherdTerm.Core.Terminal.HighlightRules;

namespace ShepherdTerm.Tests;

/// <summary>Built-in highlight rules match the intended agent output and leave look-alikes alone.</summary>
public class HighlightRulesTests
{
    private static readonly HighlightRuleSet Defaults = Build(true, null, null);

    private static HighlightStyle? StyleAt(HighlightRuleSet set, string line, int col)
    {
        var styles = set.Evaluate(line);
        return col < styles.Length && styles[col] != 0 ? set.StyleAt(styles[col]) : null;
    }

    /// <summary>The single style of every column of <paramref name="word"/> in <paramref name="line"/> (null = unstyled; mixed = throws).</summary>
    private static HighlightStyle? StyleOf(string line, string word, HighlightRuleSet? set = null)
    {
        set ??= Defaults;
        int start = line.IndexOf(word, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"'{word}' must occur in '{line}'");
        var first = StyleAt(set, line, start);
        for (int c = start + 1; c < start + word.Length; c++)
            StyleAt(set, line, c).Should().Be(first, $"all of '{word}' in '{line}' must share one style (col {c})");
        return first;
    }

    private static HighlightStyle Rgb(uint rgb, bool bold = false) => HighlightStyle.Rgb(rgb, bold);

    // ── 1. Tool headers ─────────────────────────────────────────

    [Theory]
    [InlineData("⏺ Bash(ls -la)", "Bash", "(ls -la)")]
    [InlineData("● Read(src/ShepherdTerm/Controls/TerminalControl.cs)", "Read", "(src/ShepherdTerm/Controls/TerminalControl.cs)")]
    [InlineData("  Edit(README.md)", "Edit", "(README.md)")]
    [InlineData("⏺ PowerShell(Get-ChildItem -Recurse)", "PowerShell", "(Get-ChildItem -Recurse)")]
    [InlineData("✻ WebSearch(\"dotnet regex timeout\")", "WebSearch", "(\"dotnet regex timeout\")")]
    [InlineData("• apply_patch(*** Begin Patch)", "apply_patch", "(*** Begin Patch)")]
    [InlineData("⏺ Bash(cat > notes.txt << 'EOF'", "Bash", "(cat > notes.txt << 'EOF'")]
    public void ToolHeader_NameBoldBlue_ArgumentsLightCyan(string line, string name, string args)
    {
        StyleOf(line, name).Should().Be(Rgb(Blue, bold: true));
        StyleOf(line, args).Should().Be(Rgb(LightCyan));
    }

    [Fact]
    public void ToolHeader_CodexRan_NameBoldBlue()
    {
        StyleOf("• Ran dotnet test", "Ran").Should().Be(Rgb(Blue, bold: true));
        StyleOf("• Ran dotnet test", "dotnet test").Should().Be(Rgb(LightCyan));
    }

    [Theory]
    [InlineData("I ran Bash(ls) yesterday", "Bash")]
    [InlineData("Bashful(x)", "Bashful")]
    [InlineData("Bash is a shell", "Bash")]
    [InlineData("  Reader(foo)", "Reader")]
    public void ToolHeader_LookAlikes_NotHighlighted(string line, string word) =>
        StyleOf(line, word).Should().NotBe(Rgb(Blue, bold: true));

    // ── 2. Tool results ─────────────────────────────────────────

    [Fact]
    public void ToolResult_PrefixAndText_DimGrey()
    {
        StyleOf("  ⎿  Running…", "⎿").Should().Be(Rgb(Grey));
        StyleOf("  ⎿  Running…", "Running…").Should().Be(Rgb(Grey));
        StyleOf("    └ Read 42 lines", "Read 42 lines").Should().Be(Rgb(Grey));
    }

    [Fact]
    public void ToolResult_KeepsColorsOfWordsInside()
    {
        StyleOf("  ⎿  Error: build failed", "Error").Should().Be(Rgb(Orange, bold: true));
        StyleOf("  ⎿  Done (3 tool uses · 37s)", "37s").Should().Be(Rgb(Teal));
    }

    [Fact]
    public void ToolResult_PlainLine_NotHighlighted() =>
        StyleOf("plain output line", "plain output line").Should().BeNull();

    // ── 3. Diffs ────────────────────────────────────────────────

    [Theory]
    [InlineData("+    var x = 1;")]
    [InlineData("      12 +  var x = 1;")]
    [InlineData("  7 +new line")]
    public void Diff_AddedLines_Blue(string line) => StyleOf(line, line.Trim()).Should().Be(Rgb(Blue));

    [Theory]
    [InlineData("-    var x = 0;")]
    [InlineData("      12 -  var x = 0;")]
    public void Diff_RemovedLines_Orange(string line) => StyleOf(line, line.Trim()).Should().Be(Rgb(Orange));

    [Fact]
    public void Diff_HunkHeader_Magenta() =>
        StyleOf("@@ -10,7 +10,8 @@ public class Foo", "@@ -10,7 +10,8 @@").Should().Be(Rgb(Magenta));

    [Theory]
    [InlineData("+++ b/src/file.cs", "+++")]
    [InlineData("--- a/src/file.cs", "---")]
    [InlineData("2026-12-29 build log", "2026-12-29")]
    [InlineData("  3 items left", "3 items")]
    public void Diff_FileHeadersAndLookAlikes_NotAddedOrRemoved(string line, string word)
    {
        var style = StyleOf(line, word);
        style.Should().NotBe(Rgb(Blue));
        style.Should().NotBe(Rgb(Orange));
    }

    [Fact]
    public void Diff_FileHeaderPath_IsPathColored() =>
        StyleOf("+++ b/src/file.cs", "b/src/file.cs").Should().Be(Rgb(Cyan));

    // ── 4. Errors and warnings ──────────────────────────────────

    [Theory]
    [InlineData("Program.cs(3,5): error CS1002: ; expected", "error")]
    [InlineData("Error: ENOENT: no such file", "Error")]
    [InlineData("Build FAILED.", "FAILED")]
    [InlineData("Unhandled exception. System.InvalidOperationException: boom", "InvalidOperationException")]
    [InlineData("Traceback (most recent call last):", "Traceback")]
    [InlineData("fatal: not a git repository", "fatal")]
    [InlineData("1 test failed", "failed")]
    [InlineData("Write-Error: something failed", "Error")]
    [InlineData("    + CategoryInfo          : ObjectNotFound: (Get-Foo:String) [], CommandNotFoundException", "CommandNotFoundException")]
    public void Errors_OrangeBold(string line, string word) => StyleOf(line, word).Should().Be(Rgb(Orange, bold: true));

    [Theory]
    [InlineData("Build succeeded. 0 errors", "errors")]
    [InlineData("Passed!  - Failed:     0, Passed:  1310", "Failed")]
    [InlineData("onError handler registered", "onError")]
    [InlineData("redirecting stderr", "stderr")]
    public void Errors_CountsAndIdentifiers_NotHighlighted(string line, string word) =>
        StyleOf(line, word).Should().NotBe(Rgb(Orange, bold: true));

    [Theory]
    [InlineData("warning CS0168: variable declared but never used", "warning")]
    [InlineData("npm WARN deprecated left-pad", "WARN")]
    [InlineData("Warning: config not found", "Warning")]
    public void Warnings_Yellow(string line, string word) => StyleOf(line, word).Should().Be(Rgb(Yellow));

    [Fact]
    public void Warnings_ZeroCount_NotHighlighted() =>
        StyleOf("    0 Warning(s)", "Warning").Should().BeNull();

    // ── 5. Paths ────────────────────────────────────────────────

    [Theory]
    [InlineData(@"Saved to C:\Users\me\src\ShepherdTerm\README.md now", @"C:\Users\me\src\ShepherdTerm\README.md")]
    [InlineData("cd /c/Users/me/src && ls", "/c/Users/me/src")]
    [InlineData("which: /usr/local/bin/node", "/usr/local/bin/node")]
    [InlineData("see src/ShepherdTerm/Controls/TerminalControl.cs:42 for details", "src/ShepherdTerm/Controls/TerminalControl.cs:42")]
    [InlineData("  File foo.py:12 raised", "foo.py:12")]
    [InlineData("Updated README.md", "README.md")]
    [InlineData("open ./scripts/install.ps1", "./scripts/install.ps1")]
    [InlineData("edit ~/.config/ShepherdTerm/config", "~/.config/ShepherdTerm/config")]
    [InlineData("in src/ShepherdTerm/Controls.", "src/ShepherdTerm/Controls")]
    public void Paths_Cyan(string line, string path) => StyleOf(line, path).Should().Be(Rgb(Cyan));

    [Theory]
    [InlineData("use this and/or that", "and/or")]
    [InlineData("e.g. something", "e.g.")]
    [InlineData("half is 1/2 of it", "1/2")]
    [InlineData("due 12/25/2026 ok", "12/25/2026")]
    [InlineData("version 1.2.3 released", "1.2.3")]
    public void Paths_Prose_NotHighlighted(string line, string word) => StyleOf(line, word).Should().BeNull();

    [Fact]
    public void Paths_TrailingSentenceDot_NotIncluded()
    {
        var line = "in src/ShepherdTerm/Controls.";
        StyleAt(Defaults, line, line.Length - 1).Should().BeNull();
    }

    // ── 6. Durations and tokens ─────────────────────────────────

    [Theory]
    [InlineData("✻ Thinking… (37s · esc to interrupt)", "37s")]
    [InlineData("took 1.2s", "1.2s")]
    [InlineData("Total: 416340 tokens", "416340 tokens")]
    [InlineData("(2m 5s · ↓ 375 tokens)", "↓ 375 tokens")]
    [InlineData("(2m 5s · ↓ 375 tokens)", "2m 5s")]
    [InlineData("Done (12 tool uses · 1.2k tokens)", "12 tool uses")]
    public void Durations_Teal(string line, string word) => StyleOf(line, word).Should().Be(Rgb(Teal));

    [Theory]
    [InlineData("build for x86 now", "x86")]
    [InlineData("an s3 bucket", "s3")]
    public void Durations_LookAlikes_NotHighlighted(string line, string word) => StyleOf(line, word).Should().BeNull();

    // ── 7. URLs ─────────────────────────────────────────────────

    [Fact]
    public void Urls_LightBlue_WithoutTrailingPunctuation()
    {
        var line = "see https://example.com/a?b=1.";
        StyleOf(line, "https://example.com/a?b=1").Should().Be(Rgb(LightBlue));
        StyleAt(Defaults, line, line.Length - 1).Should().BeNull();
    }

    // ── 8. Success words ────────────────────────────────────────

    [Theory]
    [InlineData("Test run passed", "passed")]
    [InlineData("PASSED tests/test_x.py", "PASSED")]
    [InlineData("Build succeeded.", "succeeded")]
    [InlineData("✓ all good", "✓")]
    [InlineData("Done (1 tool use)", "Done")]
    public void Success_BlueNotGreen(string line, string word) => StyleOf(line, word).Should().Be(Rgb(Blue));

    [Fact]
    public void Success_InsideWord_NotHighlighted() => StyleOf("abandoned ship", "abandoned").Should().BeNull();

    [Fact]
    public void Palette_AvoidsPureRedAndGreen()
    {
        foreach (var info in BuiltIns)
        {
            byte r = (byte)(info.SampleColor >> 16), g = (byte)(info.SampleColor >> 8), b = (byte)info.SampleColor;
            (g > r + 60 && g > b + 60).Should().BeFalse($"{info.Id} must not be green");
            (r > g + 120 && r > b + 120).Should().BeFalse($"{info.Id} must not be red");
        }
    }
}

/// <summary>Cells, overrides, column mapping, custom rules, settings and caching.</summary>
public class HighlightEngineTests
{
    private static readonly HighlightRuleSet Defaults = Build(true, null, null);

    private static TerminalCell[] Row(string vt, int cols = 60)
    {
        using var session = new TerminalSession("hl", cols, 4);
        session.FeedOutput(Encoding.UTF8.GetBytes(vt));
        var cells = new TerminalCell[cols];
        for (int c = 0; c < cols; c++)
            cells[c] = session.Buffer.CellAt(0, c);
        return cells;
    }

    [Fact]
    public void OnlyDefaultForegroundCells_AreRecolored()
    {
        var cells = Row("\u001b[31merror\u001b[0m error");
        var styles = Defaults.Apply(cells);
        styles[..5].Should().AllSatisfy(s => s.Should().BeNull("the app colored this 'error' red"));
        styles[6..11].Should().AllSatisfy(s => s.Should().Be(HighlightStyle.Rgb(Orange, bold: true)));
    }

    [Fact]
    public void TruecolorAndIndexedCells_AreNotRecolored()
    {
        var cells = Row("\u001b[38;2;10;200;10mpassed\u001b[0m \u001b[38;5;160mfailed\u001b[0m");
        Defaults.Apply(cells).Should().AllSatisfy(s => s.Should().BeNull());
    }

    [Fact]
    public void InverseAndHiddenCells_AreNotRecolored()
    {
        var cells = Row("\u001b[7merror\u001b[0m \u001b[8merror\u001b[0m");
        Defaults.Apply(cells).Should().AllSatisfy(s => s.Should().BeNull());
    }

    [Fact]
    public void BoldDefaultCells_AreRecolored()
    {
        // Claude Code draws tool names bold in the default color.
        var cells = Row("\u001b[32m⏺\u001b[0m \u001b[1mBash\u001b[0m(ls -la)");
        var styles = Defaults.Apply(cells);
        styles[0].Should().BeNull("the green bullet keeps its color");
        styles[2..6].Should().AllSatisfy(s => s.Should().Be(HighlightStyle.Rgb(Blue, bold: true)));
        styles[6..14].Should().AllSatisfy(s => s.Should().Be(HighlightStyle.Rgb(LightCyan)));
    }

    [Fact]
    public void WideCharacters_MapMatchesToCellColumns()
    {
        // 日本語 = 3 wide chars = 6 columns, then a space: "error" starts at column 7.
        var cells = Row("日本語 error");
        var styles = Defaults.Apply(cells);
        styles[..7].Should().AllSatisfy(s => s.Should().BeNull());
        styles[7..12].Should().AllSatisfy(s => s.Should().Be(HighlightStyle.Rgb(Orange, bold: true)));
        styles[12].Should().BeNull();
    }

    [Fact]
    public void EmojiSurrogatePairs_MapMatchesToCellColumns()
    {
        // 🎉 is a wide surrogate pair (2 columns); "error" starts at column 3.
        var cells = Row("🎉 error 🎉 src/a.cs");
        var styles = Defaults.Apply(cells);
        styles[3..8].Should().AllSatisfy(s => s.Should().Be(HighlightStyle.Rgb(Orange, bold: true)));
        styles[8].Should().BeNull();
        styles[12..20].Should().AllSatisfy(s => s.Should().Be(HighlightStyle.Rgb(Cyan)));
    }

    [Fact]
    public void CombiningMarks_DoNotShiftColumns()
    {
        // e + U+0301 occupies one cell; "error" starts at column 2.
        var cells = Row("e\u0301 error");
        var styles = Defaults.Apply(cells);
        styles[2..7].Should().AllSatisfy(s => s.Should().Be(HighlightStyle.Rgb(Orange, bold: true)));
        styles[1].Should().BeNull();
    }

    [Fact]
    public void RowText_IsOneCharPerColumn_LikeUrlDetector()
    {
        using var session = new TerminalSession("hl", 30, 2);
        session.FeedOutput(Encoding.UTF8.GetBytes("日本 🎉 x"));
        var cells = Enumerable.Range(0, 30).Select(c => session.Buffer.CellAt(0, c)).ToArray();
        var text = new char[30];
        HighlightRuleSet.BuildRowText(cells, text);
        new string(text).Should().Be(UrlDetector.GetRowText(session.Buffer, 0));
    }

    [Fact]
    public void RegexTimeout_SkipsRuleForThatRow_AndCountsIt()
    {
        var slow = new HighlightRule("slow", @"^(\w+\s?)*$", HighlightStyle.Rgb(Magenta), timeout: TimeSpan.FromMilliseconds(1));
        var set = new HighlightRuleSet([slow, .. CreateBuiltIn(ErrorsId)]);
        var line = "error " + string.Concat(Enumerable.Repeat("abcde ", 12)) + "!";

        var sw = Stopwatch.StartNew();
        var styles = set.Evaluate(line);
        sw.Stop();

        set.TimeoutCount.Should().BeGreaterThan(0);
        set.StyleAt(styles[0]).Should().Be(HighlightStyle.Rgb(Orange, bold: true), "later rules still run");
        sw.ElapsedMilliseconds.Should().BeLessThan(1000);
    }

    [Fact]
    public void RegexTimeout_RowNotCached_AndRuleSuspendedAfterRepeatedTimeouts()
    {
        var slow = new HighlightRule("slow", @"^(\w+\s?)*$", HighlightStyle.Rgb(Magenta), timeout: TimeSpan.FromMilliseconds(1));
        var set = new HighlightRuleSet([slow, .. CreateBuiltIn(ErrorsId)]);
        var cache = new HighlightRowCache { Rules = set };
        var text = "error " + string.Concat(Enumerable.Repeat("abcde ", 12)) + "!";
        var cells = text.Select(ch => new TerminalCell { Character = ch, Width = 1, Attribute = TerminalAttribute.Default }).ToArray();

        for (int i = 0; i < HighlightRuleSet.MaxTimeoutsPerRule + 3; i++)
            cache.GetRowStyles(cells);

        set.IsSuspended(0).Should().BeTrue("a rule that keeps timing out must stop costing frame time");
        set.TimeoutCount.Should().Be(HighlightRuleSet.MaxTimeoutsPerRule);
        cache.Misses.Should().Be(HighlightRuleSet.MaxTimeoutsPerRule + 1, "timed-out rows are re-evaluated, then cached once the rule is suspended");
        cache.Hits.Should().Be(2);
    }

    [Fact]
    public void CustomRules_Apply_AndWinOverBuiltIns()
    {
        var set = Build(true, null,
        [
            new CustomHighlightRule { Pattern = @"\bTODO\b", Color = "#F472B6", Bold = true },
            new CustomHighlightRule { Pattern = "error", Color = "123456" },
        ]);
        var styles = set.Evaluate("TODO: fix error");
        set.StyleAt(styles[0]).Should().Be(new HighlightStyle(new TerminalColor(0xF4, 0x72, 0xB6), Bold: true));
        set.StyleAt(styles[10]).Should().Be(new HighlightStyle(new TerminalColor(0x12, 0x34, 0x56)));
    }

    [Fact]
    public void CustomRules_DisabledOrInvalid_AreSkipped()
    {
        var set = Build(true, [.. BuiltIns.Select(b => b.Id)],
        [
            new CustomHighlightRule { Pattern = "(unclosed", Color = "#FFFFFF" },
            new CustomHighlightRule { Pattern = "x", Color = "#12" },
            new CustomHighlightRule { Pattern = "y", Color = "#FFFFFF", Enabled = false },
        ]);
        set.IsEmpty.Should().BeTrue();
    }

    [Theory]
    [InlineData("(unclosed")]
    [InlineData("[a-")]
    [InlineData("")]
    [InlineData("a*")]
    public void ValidatePattern_RejectsBadPatterns_WithMessage(string pattern)
    {
        TryValidatePattern(pattern, out var error).Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void ValidatePattern_AcceptsGoodPattern()
    {
        TryValidatePattern(@"\bTODO\b", out var error).Should().BeTrue();
        error.Should().BeNull();
    }

    [Theory]
    [InlineData("#60A5FA", true)]
    [InlineData("60a5fa", true)]
    [InlineData("#12", false)]
    [InlineData("#GGGGGG", false)]
    [InlineData(null, false)]
    public void ParseColor(string? text, bool ok) => TryParseColor(text, out _).Should().Be(ok);

    [Fact]
    public void DisabledBuiltIns_AreRespected()
    {
        var set = Build(true, [ErrorsId], null);
        set.Rules.Should().NotContain(r => r.Id == ErrorsId);
        set.Evaluate("error here").Should().BeEmpty();
        set.Evaluate("see src/a.cs").Should().NotBeEmpty("other built-ins stay on");
    }

    [Fact]
    public void MasterSwitchOff_GivesEmptySet()
    {
        Build(false, null, [new CustomHighlightRule { Pattern = "x" }]).IsEmpty.Should().BeTrue();
        HighlightRuleSet.FromSettings(new ShepherdSettings { HighlightRulesEnabled = false }).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void FromSettings_IsCached_UntilHighlightSettingsChange()
    {
        var s = new ShepherdSettings();
        var a = HighlightRuleSet.FromSettings(s);
        HighlightRuleSet.FromSettings(new ShepherdSettings()).Should().BeSameAs(a);
        s.DisabledBuiltInRules.Add(PathsId);
        HighlightRuleSet.FromSettings(s).Should().NotBeSameAs(a);
    }

    [Fact]
    public void AllBuiltIns_HaveRules()
    {
        foreach (var info in BuiltIns)
            CreateBuiltIn(info.Id).Should().NotBeEmpty(info.Id);
        Defaults.Rules.Select(r => r.Id).Distinct().Should().BeEquivalentTo(BuiltIns.Select(b => b.Id));
    }

    // ── Settings persistence ────────────────────────────────────

    [Fact]
    public void Settings_Defaults_AreOn()
    {
        var s = new ShepherdSettings();
        s.HighlightRulesEnabled.Should().BeTrue();
        s.DisabledBuiltInRules.Should().BeEmpty();
        s.CustomHighlightRules.Should().BeEmpty();
    }

    [Fact]
    public void Settings_OldFileWithoutKeys_DefaultsToOn()
    {
        var s = SettingsService.Deserialize("""{ "fontSize": 16, "themeName": "Default Dark" }""", out var recovered);
        recovered.Should().BeFalse();
        s.FontSize.Should().Be(16);
        s.HighlightRulesEnabled.Should().BeTrue();
        s.DisabledBuiltInRules.Should().BeEmpty();
        s.CustomHighlightRules.Should().BeEmpty();
    }

    [Fact]
    public void Settings_RoundTrip()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var original = new ShepherdSettings
        {
            HighlightRulesEnabled = false,
            DisabledBuiltInRules = [PathsId, DiffId],
            CustomHighlightRules = [new CustomHighlightRule { Pattern = @"\bTODO\b", Color = "#F472B6", Bold = true }],
        };
        var json = JsonSerializer.Serialize(original, options);
        json.Should().Contain("\"highlightRulesEnabled\"").And.Contain("\"disabledBuiltInRules\"").And.Contain("\"customHighlightRules\"");

        var s = SettingsService.Deserialize(json, out _);
        s.HighlightRulesEnabled.Should().BeFalse();
        s.DisabledBuiltInRules.Should().Equal(PathsId, DiffId);
        s.CustomHighlightRules.Should().ContainSingle().Which.Should().BeEquivalentTo(original.CustomHighlightRules[0]);
    }

    // ── Row cache ───────────────────────────────────────────────

    [Fact]
    public void RowCache_HitsForSameText_MissesForNewText()
    {
        var cache = new HighlightRowCache { Rules = Defaults };
        var a = Row("⏺ Bash(ls)");
        var b = Row("error here");

        cache.GetRowStyles(a).ToArray().Should().NotBeEmpty();
        cache.GetRowStyles(a);
        cache.GetRowStyles(b);
        cache.GetRowStyles(a);

        cache.Misses.Should().Be(2);
        cache.Hits.Should().Be(2);
    }

    [Fact]
    public void RowCache_BlankOrAppColoredRow_SkipsEvaluation()
    {
        var cache = new HighlightRowCache { Rules = Defaults };
        cache.GetRowStyles(Row("")).IsEmpty.Should().BeTrue();
        cache.GetRowStyles(Row("\u001b[31merror\u001b[0m")).IsEmpty.Should().BeTrue();
        cache.Misses.Should().Be(0);
    }

    [Fact]
    public void RowCache_RuleChange_ClearsCache()
    {
        var cache = new HighlightRowCache { Rules = Defaults };
        var row = Row("error here");
        cache.GetRowStyles(row);
        cache.Rules = Build(true, [ErrorsId], null);
        cache.GetRowStyles(row).IsEmpty.Should().BeTrue();
        cache.Misses.Should().Be(2);
    }

    [Fact]
    public void RowCache_WhenFull_KeepsRecentlyUsedRows()
    {
        // The rows on screen are used every frame: filling the cache with scrollback rows must
        // not evict them all at once (that re-ran every rule on every visible row).
        var cache = new HighlightRowCache(capacity: 8) { Rules = Defaults };
        var onScreen = Row("error on screen");
        cache.GetRowStyles(onScreen);

        for (int i = 0; i < 20; i++)
        {
            cache.GetRowStyles(Row($"error in scrollback {i}"));
            cache.GetRowStyles(onScreen);
        }

        cache.Misses.Should().Be(21, "only the new rows are evaluated");
        cache.Count.Should().BeLessThanOrEqualTo(8);
    }
}

/// <summary>Highlighting must keep large scrolls smooth.</summary>
// Wall-clock budgets: run alone so a busy parallel test run can't blow them.
[Collection("RealTimeTimers")]
public class HighlightPerformanceTests(ITestOutputHelper output)
{
    private static readonly string[] Samples =
    [
        "⏺ Bash(dotnet test tests/ShepherdTerm.Tests --filter \"Category!=Live\")",
        "  ⎿  Passed!  - Failed:     0, Passed:  1310, Skipped:     3, Total:  1313, Duration: 25 s",
        "      42 +    var styles = _highlightCache.GetRowStyles(_rowCells.AsSpan(0, _cols));",
        "      43 -    return;",
        "@@ -120,7 +120,9 @@ public sealed class HighlightRuleSet",
        @"C:\Users\me\src\ShepherdTerm\src\ShepherdTerm\Controls\TerminalControl.cs(512,17): error CS1002: ; expected",
        "warning: LF will be replaced by CRLF in src/ShepherdTerm/Views/SettingsWindow.xaml",
        "✻ Thinking… (37s · ↓ 1.2k tokens · esc to interrupt)",
        "See https://learn.microsoft.com/dotnet/standard/base-types/regular-expressions for details.",
        "Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor incididunt ut labore",
    ];

    private static TerminalCell[][] MakeRows(int count, int cols)
    {
        var rows = new TerminalCell[count][];
        for (int r = 0; r < count; r++)
        {
            // Unique text per row so every row is a cache miss on the first pass.
            var text = $"{Samples[r % Samples.Length]} #{r}".PadRight(cols)[..cols];
            rows[r] = text.Select(ch => new TerminalCell { Character = ch, Width = 1, Attribute = TerminalAttribute.Default }).ToArray();
        }
        return rows;
    }

    [Fact]
    public void TwoHundredRows_AllDefaultRules_WithinBudget()
    {
        var rules = Build(true, null, null);
        rules.Rules.Count.Should().BeGreaterThanOrEqualTo(10);
        var rows = MakeRows(200, 160);

        // Warm-up: JIT and regex compilation happen once per process, not per frame.
        var warm = new HighlightRowCache { Rules = rules };
        foreach (var row in MakeRows(20, 160)) warm.GetRowStyles(row);

        var cache = new HighlightRowCache { Rules = rules };
        var sw = Stopwatch.StartNew();
        foreach (var row in rows) cache.GetRowStyles(row);
        var cold = sw.Elapsed;

        sw.Restart();
        for (int pass = 0; pass < 10; pass++)
            foreach (var row in rows) cache.GetRowStyles(row);
        var cachedPerPass = sw.Elapsed / 10;

        output.WriteLine($"{rules.Rules.Count} rules, 200 rows x 160 cols: uncached {cold.TotalMilliseconds:F2} ms, cached {cachedPerPass.TotalMilliseconds:F3} ms/pass, timeouts {rules.TimeoutCount}");
        cache.Misses.Should().Be(200);
        rules.TimeoutCount.Should().Be(0);
        cold.TotalMilliseconds.Should().BeLessThan(150, "200 new rows (a full-screen scroll jump) must evaluate well within a few frames");
        cachedPerPass.TotalMilliseconds.Should().BeLessThan(10, "re-drawing known rows only hashes the row text");
    }
}
