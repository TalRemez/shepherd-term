using System.Text;
using FluentAssertions;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>The quick-key notation parser (whitelist only), the settings defaults and the per-pane agent presence.</summary>
public class AgentQuickKeyTests
{
    private static string[] Chunks(string notation)
    {
        AgentQuickKeyParser.TryParse(notation, out var seq, out var error).Should().BeTrue(error);
        return seq.Chunks.Select(c => Encoding.UTF8.GetString(c)).ToArray();
    }

    [Fact]
    public void Parse_CtrlB_IsOneSTX()
    {
        Chunks("Ctrl+B").Should().Equal("\u0002");
    }

    [Fact]
    public void Parse_CtrlXCtrlS_IsTwoSeparatePresses()
    {
        Chunks("Ctrl+X Ctrl+S").Should().Equal("\u0018", "\u0013");
    }

    [Fact]
    public void Parse_EscAndShiftTab()
    {
        Chunks("Esc").Should().Equal("\u001b");
        Chunks("Shift+Tab").Should().Equal("\u001b[Z");
    }

    [Theory]
    [InlineData("ctrl+b", "\u0002")]
    [InlineData("CTRL+c", "\u0003")]
    [InlineData("enter", "\r")]
    [InlineData("Return", "\r")]
    [InlineData("Tab", "\t")]
    [InlineData("Up", "\u001b[A")]
    [InlineData("Down", "\u001b[B")]
    [InlineData("Backspace", "\u007f")]
    [InlineData("PageUp", "\u001b[5~")]
    [InlineData("F5", "\u001b[15~")]
    [InlineData("Alt+Enter", "\u001b\r")]
    [InlineData("Alt+B", "\u001bb")]
    [InlineData("y", "y")]
    [InlineData("1", "1")]
    [InlineData("/", "/")]
    [InlineData("Shift+A", "A")]
    public void Parse_NamedKeys(string notation, string expected)
    {
        Chunks(notation).Should().Equal(expected);
    }

    [Fact]
    public void Parse_Text_TypesTheTextAsOneChunk()
    {
        Chunks("text:/compact Enter").Should().Equal("/compact", "\r");
        Chunks("text:\"run the tests\" Enter").Should().Equal("run the tests", "\r");
    }

    [Theory]
    [InlineData("\\x1b[31m")]
    [InlineData("ESC[2J")]
    [InlineData("\u001b[2J")]
    [InlineData("\u001b")]
    [InlineData("Ctrl+1")]
    [InlineData("Ctrl+Alt+Del")]
    [InlineData("Ctrl+BB")]
    [InlineData("Hyper+X")]
    [InlineData("é")]
    [InlineData("\u0007")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("text:")]
    [InlineData("text:\"unterminated")]
    public void Parse_AnythingOutsideTheWhitelist_IsRejected(string notation)
    {
        AgentQuickKeyParser.TryParse(notation, out var seq, out var error).Should().BeFalse();
        seq.Chunks.Should().BeEmpty();
        error.Should().NotBeEmpty();
    }

    [Fact]
    public void Parse_OneBadTokenRejectsTheWholeSequence()
    {
        AgentQuickKeyParser.TryParse("Ctrl+X \u001b[2J", out var seq, out _).Should().BeFalse();
        seq.Chunks.Should().BeEmpty();
    }

    [Fact]
    public void Parse_Text_StripsControlCharacters()
    {
        // Nothing smuggled through text: (ESC, BEL, CR are removed / become spaces).
        var chunks = Chunks("text:\"a\u001b[2Jb\u0007c\"");
        chunks.Should().ContainSingle();
        chunks[0].Should().NotContain("\u001b").And.NotContain("\u0007");
    }

    [Fact]
    public void Parse_TooManyPresses_IsRejected()
    {
        var notation = string.Join(' ', Enumerable.Repeat("Esc", AgentQuickKeyParser.MaxPresses + 1));
        AgentQuickKeyParser.TryParse(notation, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void Describe_NamesEveryPress()
    {
        AgentQuickKeyParser.TryParse("ctrl+x ctrl+s", out var seq, out _).Should().BeTrue();
        seq.Describe().Should().Be("Sends Ctrl+X, then Ctrl+S");
    }

    [Fact]
    public void Defaults_Claude_HasTheFourKeys_CodexIsEmpty()
    {
        var s = new ShepherdSettings();
        s.AgentQuickKeysEnabled.Should().BeTrue();
        s.ClaudeQuickKeys.Select(k => k.Label).Should().Equal("Ctrl+B", "Ctrl+X Ctrl+S", "Esc", "Shift+Tab");
        s.CodexQuickKeys.Should().BeEmpty();
        s.QuickKeysFor("Claude").Should().HaveCount(4);
        s.QuickKeysFor("codex").Should().BeEmpty();
        s.QuickKeysFor("aider").Should().BeEmpty();
        s.QuickKeysFor(null).Should().BeEmpty();
    }

    [Fact]
    public void Defaults_ClaudeButtons_SendTheRightBytes()
    {
        var buttons = AgentQuickKeyParser.BuildButtons(new ShepherdSettings().ClaudeQuickKeys);
        buttons.Select(b => string.Concat(b.Sequence.Chunks.Select(c => Encoding.UTF8.GetString(c))))
            .Should().Equal("\u0002", "\u0018\u0013", "\u001b", "\u001b[Z");
        buttons[1].Sequence.Chunks.Should().HaveCount(2);
        buttons.Should().OnlyContain(b => b.ToolTip.Contains("Sends "));
        buttons[0].ToolTip.Should().Contain("background");
    }

    [Fact]
    public void BuildButtons_SkipsInvalidEntries()
    {
        var buttons = AgentQuickKeyParser.BuildButtons(
        [
            new AgentQuickKey("ok", "Esc"),
            new AgentQuickKey("bad", "\u001b[2J"),
            new AgentQuickKey("", "Ctrl+C"),
        ]);
        buttons.Select(b => b.Label).Should().Equal("ok", "Ctrl+C");
    }

    [Fact]
    public void Settings_MissingKeysKeepDefaults_AndEmptyListStaysEmpty()
    {
        var old = SettingsService.Deserialize("{\"fontSize\": 14}", out _);
        old.AgentQuickKeysEnabled.Should().BeTrue();
        old.ClaudeQuickKeys.Should().HaveCount(4);

        var cleared = SettingsService.Deserialize("{\"claudeQuickKeys\": [], \"agentQuickKeysEnabled\": false}", out _);
        cleared.ClaudeQuickKeys.Should().BeEmpty();
        cleared.AgentQuickKeysEnabled.Should().BeFalse();
    }

    [Fact]
    public void List_FormatAndParse_RoundTrip()
    {
        var defaults = ShepherdSettings.DefaultClaudeQuickKeys();
        var text = AgentQuickKeyParser.FormatList(defaults);
        AgentQuickKeyParser.TryParseList(text, out var parsed, out var error).Should().BeTrue(error);
        parsed.Select(k => (k.Label, k.Keys, k.Description)).Should().Equal(defaults.Select(k => (k.Label, k.Keys, k.Description)));
    }

    [Fact]
    public void List_Parse_SkipsCommentsAndUsesKeysAsLabel()
    {
        AgentQuickKeyParser.TryParseList("# mine\n\nCompact | text:/compact Enter\nEsc", out var keys, out _).Should().BeTrue();
        keys.Select(k => (k.Label, k.Keys)).Should().Equal(("Compact", "text:/compact Enter"), ("Esc", "Esc"));
    }

    [Fact]
    public void List_Parse_ReportsTheBadLine()
    {
        AgentQuickKeyParser.TryParseList("Esc\nBad | \\e[2J", out _, out var error).Should().BeFalse();
        error.Should().StartWith("line 2:");
    }

    // ── Presence ────────────────────────────────────────────────

    private sealed class Clock
    {
        public DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public void Presence_HookSessionStart_ShowsAgent_SessionEndHides()
    {
        var p = new PaneAgentPresence();
        var changes = new List<(string, string?)>();
        p.Changed += (pane, agent) => changes.Add((pane, agent));

        p.OnHook("p1", "claude", "SessionStart");
        p.Get("p1").Should().Be("claude");
        p.OnHook("p1", "claude", "Stop");
        p.OnHook("p1", "claude", "SessionEnd");
        p.Get("p1").Should().BeNull();
        changes.Should().Equal(("p1", "claude"), ("p1", (string?)null));
    }

    [Fact]
    public void Presence_PromptMarker_Hides()
    {
        var p = new PaneAgentPresence();
        p.OnAgentProcess("p1", "codex");
        p.OnPromptDrawn("p1");
        p.Get("p1").Should().BeNull();
    }

    [Fact]
    public void Presence_IdleShell_HidesOnlyWhenNoNewerSignal()
    {
        var clock = new Clock();
        var p = new PaneAgentPresence(() => clock.Now);
        var snapshotTaken = clock.Now;
        clock.Now += TimeSpan.FromSeconds(1);
        p.OnHook("p1", "claude", "SessionStart"); // after the scan's snapshot
        p.OnShellIdle("p1", snapshotTaken);
        p.Get("p1").Should().Be("claude");

        p.OnShellIdle("p1", clock.Now + TimeSpan.FromSeconds(1));
        p.Get("p1").Should().BeNull();
    }

    [Fact]
    public void Presence_NoAgentProcess_KeepsHookReportedAgent()
    {
        var clock = new Clock();
        var p = new PaneAgentPresence(() => clock.Now);
        p.OnHook("p1", "claude", "UserPromptSubmit");
        p.OnNoAgentProcess("p1", clock.Now + TimeSpan.FromSeconds(1));
        p.Get("p1").Should().Be("claude");

        p.OnAgentProcess("p2", "claude");
        p.OnNoAgentProcess("p2", clock.Now + TimeSpan.FromSeconds(1));
        p.Get("p2").Should().BeNull();
    }

    [Fact]
    public void Presence_SameAgentAgain_RaisesNoChange()
    {
        var p = new PaneAgentPresence();
        int changes = 0;
        p.Changed += (_, _) => changes++;
        p.OnAgentProcess("p1", "claude");
        p.OnAgentProcess("p1", "Claude");
        p.OnHook("p1", "claude", "Stop");
        changes.Should().Be(1);
        p.OnPromptDrawn("p1");
        p.OnPromptDrawn("p1");
        changes.Should().Be(2);
    }

    [Fact]
    public void Presence_AgentName_MapsDetectedTypes()
    {
        PaneAgentPresence.AgentName(AgentType.ClaudeCode).Should().Be("claude");
        PaneAgentPresence.AgentName(AgentType.Codex).Should().Be("codex");
        PaneAgentPresence.AgentName(AgentType.None).Should().BeNull();
    }
}
