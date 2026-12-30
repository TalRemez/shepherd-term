using System.Text.Json.Nodes;
using ShepherdTerm.Cli;
using ShepherdTerm.Core.Config;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// <c>sterm integrate</c>: argument parsing and the printed result. Every run passes temp paths
/// (<c>--settings-path</c>, <c>--sterm-settings</c>) so the real ~/.claude/settings.json and
/// %LOCALAPPDATA%\ShepherdTerm\settings.json are never touched.
/// </summary>
public sealed class CliIntegrateTests : IDisposable
{
    private const string Exe = @"C:\Users\me\AppData\Local\Programs\ShepherdTerm\sterm.exe";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sterm-test-integrate-" + Guid.NewGuid().ToString("N"));
    private readonly string _claude;
    private readonly string _sterm;
    private readonly string _codex;

    public CliIntegrateTests()
    {
        Directory.CreateDirectory(_dir);
        _claude = Path.Combine(_dir, "claude", "settings.json");
        _sterm = Path.Combine(_dir, "ShepherdTerm", "settings.json");
        _codex = Path.Combine(_dir, "codex", "config.toml");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private (int Code, string Out, string Err) Run(params string[] args)
    {
        var target = args.Length > 0 ? args[0] : "";
        var paths = target == "codex"
            ? new[] { "--settings-path", _codex }
            : ["--settings-path", _claude, "--sterm-settings", _sterm];
        var output = new StringWriter();
        var errors = new StringWriter();
        var code = IntegrateCommand.Run(args.Length == 0 ? args : [.. args, .. paths], output, errors, processPath: Exe,
            now: () => new DateTime(2026, 12, 29, 12, 0, 0));
        return (code, output.ToString(), errors.ToString());
    }

    // ── Parsing ─────────────────────────────────────────────────

    [Fact]
    public void Parse_ClaudeWithFlags()
    {
        IntegrateCommand.Parse(["claude", "--bell", "--settings-path", @"C:\t\s.json", "--sterm-settings", @"C:\t\c.json"], out var error)
            .Should().Be(new IntegrateOptions
            {
                Target = "claude",
                Bell = true,
                SettingsPath = @"C:\t\s.json",
                AppSettingsPath = @"C:\t\c.json",
            });
        error.Should().BeNull();
    }

    [Theory]
    [InlineData(new[] { "claude", "--status" }, true, false, null)]
    [InlineData(new[] { "claude", "--remove" }, false, true, null)]
    [InlineData(new[] { "Claude", "--no-bell" }, false, false, false)]
    [InlineData(new[] { "claude", "--remove", "--no-bell" }, false, true, false)]
    [InlineData(new[] { "codex" }, false, false, null)]
    public void Parse_Valid(string[] args, bool status, bool remove, bool? bell)
    {
        var options = IntegrateCommand.Parse(args, out var error)!;
        error.Should().BeNull();
        (options.Status, options.Remove, options.Bell).Should().Be((status, remove, bell));
    }

    [Theory]
    [InlineData(new string[0], "Which agent")]
    [InlineData(new[] { "gemini" }, "Unknown agent")]
    [InlineData(new[] { "claude", "--frobnicate" }, "Unknown option")]
    [InlineData(new[] { "claude", "codex" }, "Unknown option")]
    [InlineData(new[] { "codex", "--bell" }, "Claude Code only")]
    [InlineData(new[] { "claude", "--status", "--remove" }, "--status")]
    [InlineData(new[] { "claude", "--remove", "--bell" }, "contradict")]
    [InlineData(new[] { "claude", "--settings-path" }, "needs a value")]
    public void Parse_Invalid(string[] args, string message)
    {
        IntegrateCommand.Parse(args, out var error).Should().BeNull();
        error.Should().Contain(message);
    }

    [Fact]
    public void Run_UsageError_Returns2()
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        IntegrateCommand.Run(["gemini"], output, errors, Exe).Should().Be(2);
        errors.ToString().Should().Contain("Unknown agent").And.Contain("Usage:");
    }

    // ── Claude ──────────────────────────────────────────────────

    [Fact]
    public void Status_NotInstalled()
    {
        var (code, output, _) = Run("claude", "--status");
        code.Should().Be(0);
        output.Should().Contain("Hooks: Not installed").And.Contain("Terminal bell: off");
        File.Exists(_claude).Should().BeFalse("--status changes nothing");
    }

    [Fact]
    public void Install_ThenStatus_ShowsInstalled()
    {
        var (code, output, _) = Run("claude");
        code.Should().Be(0);
        output.Should().Contain("Claude Code hooks installed (5 events, async) for C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe");

        var status = Run("claude", "--status");
        status.Out.Should().Contain("Hooks: Hooks installed (ok) (5 events, async)");
    }

    [Fact]
    public void InstallWithBell_RemembersThePreviousChannel_AndRemoveRestoresIt()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_claude)!);
        File.WriteAllText(_claude, """{ "preferredNotifChannel": "iterm2" }""");
        Directory.CreateDirectory(Path.GetDirectoryName(_sterm)!);
        File.WriteAllText(_sterm, """{ "fontSize": 18 }""");

        var install = Run("claude", "--bell");

        install.Code.Should().Be(0);
        install.Out.Should().Contain("ring the terminal bell").And.Contain("Backup:");
        ((string?)JsonNode.Parse(File.ReadAllText(_claude))!["preferredNotifChannel"]).Should().Be("terminal_bell");
        var memo = SettingsService.ReadFile(_sterm);
        memo.ClaudeNotifChannelRemembered.Should().BeTrue();
        memo.ClaudePreviousNotifChannel.Should().Be("iterm2");
        memo.FontSize.Should().Be(18, "the rest of Shepherd Term's settings is untouched");
        Run("claude", "--status").Out.Should().Contain("Terminal bell: on");

        var remove = Run("claude", "--remove");

        remove.Code.Should().Be(0);
        remove.Out.Should().Contain("Claude Code hooks removed").And.Contain("restored to \"iterm2\"");
        var root = JsonNode.Parse(File.ReadAllText(_claude))!;
        ((string?)root["preferredNotifChannel"]).Should().Be("iterm2");
        root["hooks"]?.AsObject().Count.Should().Be(0);
        SettingsService.ReadFile(_sterm).ClaudeNotifChannelRemembered.Should().BeFalse();
    }

    [Fact]
    public void Remove_KeepsABellTheUserChoseThemselves()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_claude)!);
        File.WriteAllText(_claude, """{ "preferredNotifChannel": "terminal_bell" }""");
        Run("claude");

        Run("claude", "--remove").Code.Should().Be(0);

        ((string?)JsonNode.Parse(File.ReadAllText(_claude))!["preferredNotifChannel"]).Should().Be("terminal_bell");
    }

    [Fact]
    public void InvalidJson_IsRefused_Exit1_FileUnchanged()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_claude)!);
        File.WriteAllText(_claude, "{ broken");

        var (code, _, err) = Run("claude", "--bell");

        code.Should().Be(1);
        err.Should().Contain("isn't valid JSON");
        File.ReadAllText(_claude).Should().Be("{ broken");
        Run("claude", "--status").Code.Should().Be(1);
    }

    [Fact]
    public void DevBuildPath_PrintsANote()
    {
        var output = new StringWriter();
        IntegrateCommand.Run(["claude", "--settings-path", _claude, "--sterm-settings", _sterm], output, new StringWriter(),
            processPath: @"C:\src\ShepherdTerm\src\ShepherdTerm.Cli\bin\Debug\net10.0-windows\sterm.exe").Should().Be(0);
        output.ToString().Should().Contain("is a build output");
    }

    // ── Codex ───────────────────────────────────────────────────

    [Fact]
    public void Codex_InstallStatusRemove()
    {
        Run("codex").Code.Should().Be(0);
        File.ReadAllText(_codex).Should().Contain("notify = [\"C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe\", \"hook\", \"--agent\", \"codex\"]");
        Run("codex", "--status").Out.Should().Contain("Notify: Notify installed (ok)");
        Run("codex", "--remove").Out.Should().Contain("Codex notify removed");
        File.ReadAllText(_codex).Should().BeEmpty();
    }
}
