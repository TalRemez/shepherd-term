using System.Text.Json.Nodes;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Integration;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// <see cref="ClaudeSettingsInstaller"/> on temp files only (never the real ~/.claude/settings.json).
/// </summary>
public sealed class ClaudeSettingsInstallerTests : IDisposable
{
    private const string Exe = @"C:\Users\me\AppData\Local\Programs\ShepherdTerm\sterm.exe";
    private const string OurCommand = "\"C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sterm-test-claude-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;
    private DateTime _now = new(2026, 12, 29, 12, 0, 0);

    public ClaudeSettingsInstallerTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private ClaudeSettingsInstaller Installer() => new(_path, () => _now);

    private JsonObject ReadJson() => (JsonObject)JsonNode.Parse(File.ReadAllText(_path))!;

    private string[] Backups() => Directory.GetFiles(_dir, "settings.json" + IntegrationFile.BackupMarker + "*");

    /// <summary>The hooks block a user wrote by hand before the installer existed (same shape as the README's).</summary>
    private const string HandWrittenHooks = """
        "hooks": {
          "SessionStart": [
            { "hooks": [ { "type": "command", "command": "\"C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude", "async": true, "timeout": 10 } ] }
          ],
          "UserPromptSubmit": [
            { "hooks": [ { "type": "command", "command": "\"C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude", "async": true, "timeout": 10 } ] }
          ],
          "Notification": [
            { "hooks": [ { "type": "command", "command": "\"C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude", "async": true, "timeout": 10 } ] }
          ],
          "Stop": [
            { "hooks": [ { "type": "command", "command": "\"C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude", "async": true, "timeout": 10 } ] }
          ],
          "SessionEnd": [
            { "hooks": [ { "type": "command", "command": "\"C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude", "async": true, "timeout": 10 } ] }
          ]
        }
        """;

    private static List<JsonObject> OurEntries(JsonObject root, string eventName) =>
        ((JsonArray)root["hooks"]![eventName]!)
            .SelectMany(g => (JsonArray)g!["hooks"]!)
            .OfType<JsonObject>()
            .Where(e => ClaudeSettingsInstaller.IsStermHookCommand((string?)e["command"]))
            .ToList();

    [Fact]
    public void HookCommand_UsesForwardSlashes_AndQuotes()
    {
        ClaudeSettingsInstaller.HookCommand(Exe).Should().Be(OurCommand);
    }

    [Fact]
    public void Install_FreshFile_WritesFiveAsyncHooks()
    {
        File.Exists(_path).Should().BeFalse();
        var result = Installer().Install(Exe);

        result.Success.Should().BeTrue();
        result.Changed.Should().BeTrue();
        result.BackupPath.Should().BeNull("there was no file to back up");
        var root = ReadJson();
        foreach (var eventName in ClaudeSettingsInstaller.Events)
        {
            var entry = OurEntries(root, eventName).Should().ContainSingle().Subject;
            ((string?)entry["type"]).Should().Be("command");
            ((string?)entry["command"]).Should().Be(OurCommand);
            ((bool?)entry["async"]).Should().BeTrue();
            ((int?)entry["timeout"]).Should().Be(10);
        }
        ((JsonObject)root["hooks"]!).Select(p => p.Key).Should().BeEquivalentTo(ClaudeSettingsInstaller.Events);
        Installer().GetStatus(Exe).State.Should().Be(ClaudeHookState.Installed);
    }

    [Fact]
    public void Install_KeepsUnrelatedKeys_AndOtherEventsAndMatchers()
    {
        File.WriteAllText(_path, """
            {
              "model": "opus",
              "env": { "FOO": "bar" },
              "permissions": { "allow": ["Bash(git *)"] },
              "hooks": {
                "PreToolUse": [
                  { "matcher": "Bash", "hooks": [ { "type": "command", "command": "my-linter.exe" } ] }
                ],
                "Notification": [
                  { "matcher": "permission_prompt", "hooks": [ { "type": "command", "command": "say-something.exe" } ] }
                ],
                "Stop": [
                  { "hooks": [ { "type": "command", "command": "beep.exe", "timeout": 5 } ] }
                ]
              }
            }
            """);

        Installer().Install(Exe).Success.Should().BeTrue();

        var root = ReadJson();
        ((string?)root["model"]).Should().Be("opus");
        ((string?)root["env"]!["FOO"]).Should().Be("bar");
        ((string?)root["permissions"]!["allow"]![0]).Should().Be("Bash(git *)");
        var pre = (JsonArray)root["hooks"]!["PreToolUse"]!;
        ((string?)pre[0]!["matcher"]).Should().Be("Bash");
        ((string?)pre[0]!["hooks"]![0]!["command"]).Should().Be("my-linter.exe");
        var notification = (JsonArray)root["hooks"]!["Notification"]!;
        notification.Should().HaveCount(2);
        ((string?)notification[0]!["matcher"]).Should().Be("permission_prompt");
        ((string?)notification[0]!["hooks"]![0]!["command"]).Should().Be("say-something.exe");
        var stop = (JsonArray)root["hooks"]!["Stop"]!;
        ((string?)stop[0]!["hooks"]![0]!["command"]).Should().Be("beep.exe");
        ((int?)stop[0]!["hooks"]![0]!["timeout"]).Should().Be(5);
        foreach (var eventName in ClaudeSettingsInstaller.Events)
            OurEntries(root, eventName).Should().ContainSingle();
    }

    [Fact]
    public void Status_TheUsersExistingHandWrittenEntries_AreInstalled()
    {
        File.WriteAllText(_path, "{ \"theme\": \"dark\", \"preferredNotifChannel\": \"terminal_bell\", " + HandWrittenHooks + " }");

        var status = Installer().GetStatus(Exe);

        status.State.Should().Be(ClaudeHookState.Installed);
        status.InstalledEvents.Should().Be(5);
        status.TerminalBell.Should().BeTrue();
        status.Describe().Should().Be("Hooks installed ✓ (5 events, async)");
    }

    [Fact]
    public void Install_OverTheUsersExistingEntries_ChangesNothing()
    {
        var original = "{ \"theme\": \"dark\", " + HandWrittenHooks + " }";
        File.WriteAllText(_path, original);

        var result = Installer().Install(Exe);

        result.Success.Should().BeTrue();
        result.Changed.Should().BeFalse();
        File.ReadAllText(_path).Should().Be(original, "an installed file isn't rewritten");
        Backups().Should().BeEmpty();
    }

    [Fact]
    public void Install_Twice_IsIdempotent()
    {
        File.WriteAllText(_path, """{ "model": "opus" }""");
        Installer().Install(Exe).Changed.Should().BeTrue();
        var afterFirst = File.ReadAllText(_path);
        _now = _now.AddMinutes(1);

        var second = Installer().Install(Exe);

        second.Success.Should().BeTrue();
        second.Changed.Should().BeFalse();
        second.Message.Should().Contain("already installed");
        File.ReadAllText(_path).Should().Be(afterFirst);
        foreach (var eventName in ClaudeSettingsInstaller.Events)
            OurEntries(ReadJson(), eventName).Should().ContainSingle();
        Backups().Should().HaveCount(1, "only the first install wrote");
    }

    [Fact]
    public void Install_RemovesDuplicateShepherdTermEntries()
    {
        File.WriteAllText(_path, $$"""
            { "hooks": { "Stop": [
              { "hooks": [ { "type": "command", "command": "{{OurCommand.Replace("\"", "\\\"")}}", "async": true, "timeout": 10 } ] },
              { "hooks": [ { "type": "command", "command": "sterm hook", "async": true } ] }
            ] } }
            """);

        Installer().Install(Exe);

        var stop = (JsonArray)ReadJson()["hooks"]!["Stop"]!;
        stop.Should().ContainSingle("the emptied duplicate group is dropped");
        OurEntries(ReadJson(), "Stop").Should().ContainSingle();
    }

    [Fact]
    public void Remove_RemovesOnlyShepherdTermEntries()
    {
        File.WriteAllText(_path, """
            {
              "model": "opus",
              "hooks": {
                "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "my-linter.exe" } ] } ],
                "Stop": [ { "hooks": [
                  { "type": "command", "command": "beep.exe" },
                  { "type": "command", "command": "sterm hook --agent claude", "async": true }
                ] } ],
                "PostToolUse": [ { "hooks": [ { "type": "command", "command": "\"D:\\tools\\sterm.exe\" hook" } ] } ],
                "SessionStart": [ { "hooks": [ { "type": "command", "command": "sterm state working" } ] } ]
              }
            }
            """);
        Installer().Install(Exe);

        var result = Installer().Remove();

        result.Success.Should().BeTrue();
        result.Changed.Should().BeTrue();
        var root = ReadJson();
        ((string?)root["model"]).Should().Be("opus");
        var hooks = (JsonObject)root["hooks"]!;
        hooks.Select(p => p.Key).Should().BeEquivalentTo(["PreToolUse", "Stop", "SessionStart"]);
        ((string?)hooks["PreToolUse"]![0]!["hooks"]![0]!["command"]).Should().Be("my-linter.exe");
        ((JsonArray)hooks["Stop"]![0]!["hooks"]!).Select(e => (string?)e!["command"]).Should().Equal("beep.exe");
        ((string?)hooks["SessionStart"]![0]!["hooks"]![0]!["command"]).Should().Be("sterm state working", "not a sterm hook command: the user's own");
        Installer().GetStatus(Exe).State.Should().Be(ClaudeHookState.Custom);
    }

    [Fact]
    public void Remove_WithNothingInstalled_DoesNotWrite()
    {
        const string original = """{ "model": "opus" }""";
        File.WriteAllText(_path, original);
        var result = Installer().Remove();
        result.Success.Should().BeTrue();
        result.Changed.Should().BeFalse();
        File.ReadAllText(_path).Should().Be(original);
        Backups().Should().BeEmpty();
    }

    [Fact]
    public void Status_OtherShepherdTermExe_IsDifferentPath_AndRepairFixesIt()
    {
        File.WriteAllText(_path, "{ " + HandWrittenHooks.Replace("C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe", "C:/src/ShepherdTerm/src/ShepherdTerm.Cli/bin/Debug/net10.0-windows/sterm.exe") + " }");

        var status = Installer().GetStatus(Exe);
        status.State.Should().Be(ClaudeHookState.DifferentPath);
        status.OtherPath.Should().Be("C:/src/ShepherdTerm/src/ShepherdTerm.Cli/bin/Debug/net10.0-windows/sterm.exe");
        status.CanRepair.Should().BeTrue();
        status.Describe().Should().StartWith("Installed, but pointing at a different sterm.exe");

        Installer().Install(Exe).Changed.Should().BeTrue();

        Installer().GetStatus(Exe).State.Should().Be(ClaudeHookState.Installed);
        foreach (var eventName in ClaudeSettingsInstaller.Events)
            ((string?)OurEntries(ReadJson(), eventName).Single()["command"]).Should().Be(OurCommand);
    }

    [Fact]
    public void Status_SyncOrMissingEvents_IsPartial()
    {
        File.WriteAllText(_path, $$"""
            { "hooks": { "Stop": [ { "hooks": [ { "type": "command", "command": "{{OurCommand.Replace("\"", "\\\"")}}" } ] } ] } }
            """);
        var status = Installer().GetStatus(Exe);
        status.State.Should().Be(ClaudeHookState.Partial);
        status.InstalledEvents.Should().Be(0, "a synchronous hook blocks Claude: it doesn't count");
        Installer().Install(Exe);
        Installer().GetStatus(Exe).State.Should().Be(ClaudeHookState.Installed);
    }

    [Fact]
    public void Status_NoFile_IsNotInstalled()
    {
        Installer().GetStatus(Exe).Should().Be(new ClaudeIntegrationStatus(ClaudeHookState.NotInstalled, 0, null, false, false));
    }

    [Theory]
    [InlineData("{ \"model\": ")]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    public void InvalidJson_IsRefused_WithoutWriting(string content)
    {
        File.WriteAllText(_path, content);

        Installer().GetStatus(Exe).State.Should().Be(ClaudeHookState.Unreadable);
        var install = Installer().Install(Exe);
        install.Success.Should().BeFalse();
        install.Changed.Should().BeFalse();
        Installer().Remove().Success.Should().BeFalse();
        Installer().EnableTerminalBell(out _, out _).Success.Should().BeFalse();

        File.ReadAllText(_path).Should().Be(content);
        Backups().Should().BeEmpty();
        Directory.GetFiles(_dir).Should().ContainSingle("no temp file left behind either");
    }

    [Fact]
    public void HooksWithUnexpectedShape_IsRefused_WithoutWriting()
    {
        const string original = """{ "hooks": { "Stop": "oops" } }""";
        File.WriteAllText(_path, original);
        Installer().Install(Exe).Success.Should().BeFalse();
        File.ReadAllText(_path).Should().Be(original);
    }

    [Fact]
    public void CommentsAndTrailingCommas_AreAccepted_AndPlainJsonIsWritten()
    {
        File.WriteAllText(_path, """
            {
              // my settings
              "model": "opus", /* inline */
              "env": { "A": "1", },
            }
            """);

        var result = Installer().Install(Exe);

        result.Success.Should().BeTrue();
        result.Message.Should().Contain("comments");
        var written = File.ReadAllText(_path);
        written.Should().NotContain("//").And.NotContain("/*");
        var act = () => System.Text.Json.JsonDocument.Parse(written); // strict parse
        act.Should().NotThrow();
        ((string?)ReadJson()["model"]).Should().Be("opus");
        File.ReadAllText(Backups().Single()).Should().Contain("// my settings");
    }

    [Fact]
    public void Write_MakesTimestampedBackupOfThePreviousFile()
    {
        const string original = """{ "model": "opus" }""";
        File.WriteAllText(_path, original);

        var result = Installer().Install(Exe);

        result.BackupPath.Should().Be(_path + ".sterm-bak-20261229-120000");
        File.ReadAllText(result.BackupPath!).Should().Be(original);
    }

    [Fact]
    public void Write_IsAtomic_NoTempFileLeft_AndNoPartialContent()
    {
        File.WriteAllText(_path, """{ "model": "opus" }""");

        Installer().Install(Exe);

        Directory.GetFiles(_dir).Select(Path.GetFileName).Should().BeEquivalentTo(["settings.json", "settings.json.sterm-bak-20261229-120000"]);
        var act = () => System.Text.Json.JsonDocument.Parse(File.ReadAllText(_path));
        act.Should().NotThrow();
    }

    [Fact]
    public void Write_KeepsNonAsciiAndQuotesReadable()
    {
        File.WriteAllText(_path, """{ "companyAnnouncements": ["Café — ünïcode"] }""");
        Installer().Install(Exe);
        var text = File.ReadAllText(_path);
        text.Should().Contain("Café — ünïcode");
        text.Should().Contain("\\\"C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe\\\" hook --agent claude");
    }

    [Fact]
    public void Bell_SetThenRestored_ToThePreviousValue()
    {
        File.WriteAllText(_path, """{ "preferredNotifChannel": "iterm2", "model": "opus" }""");
        var memo = new ShepherdSettings();

        var on = ClaudeBellOption.Apply(Installer(), on: true, memo, out var changed);
        on.Success.Should().BeTrue();
        changed.Should().BeTrue();
        memo.ClaudeNotifChannelRemembered.Should().BeTrue();
        memo.ClaudePreviousNotifChannel.Should().Be("iterm2");
        ((string?)ReadJson()["preferredNotifChannel"]).Should().Be("terminal_bell");
        Installer().GetStatus(Exe).TerminalBell.Should().BeTrue();

        var off = ClaudeBellOption.Apply(Installer(), on: false, memo, out changed);
        off.Success.Should().BeTrue();
        changed.Should().BeTrue();
        ((string?)ReadJson()["preferredNotifChannel"]).Should().Be("iterm2");
        ((string?)ReadJson()["model"]).Should().Be("opus");
        memo.ClaudeNotifChannelRemembered.Should().BeFalse();
        memo.ClaudePreviousNotifChannel.Should().BeNull();
    }

    [Fact]
    public void Bell_WhenTheKeyWasAbsent_IsRemovedAgain()
    {
        File.WriteAllText(_path, """{ "model": "opus" }""");
        var memo = new ShepherdSettings();
        ClaudeBellOption.Apply(Installer(), on: true, memo, out _);
        memo.ClaudeNotifChannelRemembered.Should().BeTrue();
        memo.ClaudePreviousNotifChannel.Should().BeNull();

        ClaudeBellOption.Apply(Installer(), on: false, memo, out _);

        ReadJson().ContainsKey("preferredNotifChannel").Should().BeFalse();
    }

    [Fact]
    public void Bell_AlreadyOn_ChangesNothing_AndRemembersNothing()
    {
        const string original = """{ "preferredNotifChannel": "terminal_bell" }""";
        File.WriteAllText(_path, original);
        var memo = new ShepherdSettings();

        var result = ClaudeBellOption.Apply(Installer(), on: true, memo, out var changed);

        result.Changed.Should().BeFalse();
        changed.Should().BeFalse();
        memo.ClaudeNotifChannelRemembered.Should().BeFalse();
        File.ReadAllText(_path).Should().Be(original);
    }

    [Fact]
    public void Bell_Restore_LeavesAChannelTheUserPickedSince()
    {
        File.WriteAllText(_path, """{ "preferredNotifChannel": "iterm2" }""");
        var memo = new ShepherdSettings();
        ClaudeBellOption.Apply(Installer(), on: true, memo, out _);
        File.WriteAllText(_path, """{ "preferredNotifChannel": "notifications_disabled" }""");

        var result = ClaudeBellOption.Apply(Installer(), on: false, memo, out _);

        result.Changed.Should().BeFalse();
        ((string?)ReadJson()["preferredNotifChannel"]).Should().Be("notifications_disabled");
    }

    [Theory]
    [InlineData("\"C:/x/sterm.exe\" hook --agent claude", true)]
    [InlineData("\"C:\\x\\sterm.exe\" hook", true)]
    [InlineData("C:/x/sterm.exe hook --agent codex", true)]
    [InlineData("sterm hook", true)]
    [InlineData("STERM HOOK --agent claude", true)]
    [InlineData("sterm state working", false)]
    [InlineData("sterm notify --title x", false)]
    [InlineData("my-hook.exe", false)]
    [InlineData("", false)]
    public void IsStermHookCommand_RecognisesOnlyShepherdTermHook(string command, bool expected)
    {
        ClaudeSettingsInstaller.IsStermHookCommand(command).Should().Be(expected);
    }

    [Fact]
    public void DefaultSettingsPath_HonoursClaudeConfigDir()
    {
        ClaudeSettingsInstaller.DefaultSettingsPath(n => n == "CLAUDE_CONFIG_DIR" ? @"D:\claude" : null)
            .Should().Be(Path.Combine(@"D:\claude", "settings.json"));
        ClaudeSettingsInstaller.DefaultSettingsPath(_ => null)
            .Should().EndWith(Path.DirectorySeparatorChar + Path.Combine(".claude", "settings.json"));
    }
}
