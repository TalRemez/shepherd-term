using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Updates that don't wait for a reply (<c>sterm notify --update</c>, OSC "[update] …") and the
/// text hygiene for anything typed into a pane (<see cref="TypedText"/>).
/// </summary>
public class NotificationUpdateTests
{
    // --- Marking: CLI, OSC, NotificationService ---

    [Fact]
    public void NotificationService_UpdateFlag_SetsIsUpdate_NotForAsk()
    {
        var service = new NotificationService();
        TerminalNotification? added = null;
        service.NotificationAdded += n => added = n;

        service.AddNotification("ws", "s", "p", "Build", null, "done", NotificationSource.Cli, update: true);
        added!.IsUpdate.Should().BeTrue();
        added.Ask.Should().BeFalse();

        service.AddNotification("ws", "s", "p", "Q", null, "?", NotificationSource.Cli, ask: true, update: true);
        added.IsUpdate.Should().BeFalse("a question is something the agent waits on");
    }

    [Theory]
    [InlineData("[update] Claude", "Tests passed", true, "Claude", "Tests passed")]
    [InlineData("Terminal", "[UPDATE] Tests passed", true, "Terminal", "Tests passed")]
    [InlineData("  [update]", "x", true, "", "x")]
    [InlineData("Claude", "Needs input [update]", false, "Claude", "Needs input [update]")]
    [InlineData("Claude", "Allow edit?", false, "Claude", "Allow edit?")]
    public void UpdateMarker_OnlyAtTheStart(string title, string body, bool expected, string expectedTitle, string expectedBody)
    {
        NotificationUpdateMarker.TryStrip(title, body, out var t, out var b).Should().Be(expected);
        t.Should().Be(expectedTitle);
        b.Should().Be(expectedBody);
    }

    [Fact]
    public void Cli_NotifyUpdate_TextBecomesBody_TitleDefaultsToUpdate()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--update", "tests passed, starting the build"], ask: false, _ => null);

        args["update"].Should().Be("true");
        args["body"].Should().Be("tests passed, starting the build");
        args["title"].Should().Be("Update");
        args.Should().NotContainKey("ask");
    }

    [Fact]
    public void Cli_NotifyUpdate_KeepsExplicitTitleAndBody()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--title", "Claude", "--body", "Build started", "--update"], ask: false, _ => null);

        args["update"].Should().Be("true");
        args["title"].Should().Be("Claude");
        args["body"].Should().Be("Build started");
    }

    [Fact]
    public void Cli_PlainNotify_HasNoUpdateFlag()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--title", "T", "--body", "B"], ask: false, _ => null);
        args.Should().NotContainKey("update");
    }

    [Fact]
    public void Cli_Ask_IgnoresUpdate()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--body", "Proceed?", "--update"], ask: true, _ => null);
        args.Should().NotContainKey("update");
    }

    // --- TypedText ---

    [Fact]
    public void TypedText_StripsControlCharacters_NewlinesBecomeSpaces()
    {
        TypedText.Sanitize("ok\u001b[2J\u0003 then\r\nmore\tdone ").Should().Be("ok[2J then more done");
        TypedText.Sanitize(null).Should().BeEmpty();
    }

    [Fact]
    public void TypedText_NormalizesSmartPunctuation()
    {
        var curly = new string([(char)0x201C, 'h', 'i', (char)0x201D, ' ', (char)0x2014, ' ', 'i', 't', (char)0x2019, 's', (char)0x2026]);
        TypedText.Sanitize(curly).Should().Be("\"hi\" - it's...");
    }
}
