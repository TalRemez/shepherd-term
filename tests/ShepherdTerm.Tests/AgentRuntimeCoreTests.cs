using FluentAssertions;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Platform;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Agent;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// The pure parts of the agent chat runtime (moved to Core for the Avalonia port): shell command
/// building per OS, the pane comment prefix, handler-command parsing and the settings JSON helpers.
/// Nothing here starts a process or touches the network.
/// </summary>
public sealed class AgentRuntimeCoreTests
{
    private const string System32 = @"C:\Windows\System32";

    private static Func<string, bool> Exists(params string[] paths) =>
        p => paths.Contains(p, StringComparer.Ordinal);

    private static Func<string, string?> Env(string? shell) =>
        name => name == "SHELL" ? shell : null;

    // ── Windows: unchanged rules ─────────────────────────────────

    [Fact]
    public void Build_Windows_NoConfiguredShell_UsesCmdFromSystem32()
    {
        var launch = AgentShellCommand.Build("dir", null, "-ignored", OsKind.Windows, Exists(), Env(null), System32);

        launch.FileName.Should().Be(Path.Combine(System32, "cmd.exe"));
        launch.Arguments.Should().Be("/d /c \"dir\"");
        launch.ArgumentList.Should().BeEmpty();
    }

    [Fact]
    public void Build_Windows_ConfiguredShellMissing_FallsBackToCmd()
    {
        var launch = AgentShellCommand.Build("dir", @"C:\nope\pwsh.exe", "", OsKind.Windows, Exists(), Env(null), System32);

        launch.FileName.Should().Be(Path.Combine(System32, "cmd.exe"));
    }

    [Fact]
    public void Build_Windows_Pwsh_UsesNoProfileCommandAndEscapesQuotes()
    {
        const string pwsh = @"C:\Program Files\PowerShell\7\pwsh.exe";
        var launch = AgentShellCommand.Build("echo \"hi\" C:\\x", pwsh, "-NoExit", OsKind.Windows, Exists(pwsh), Env(null), System32);

        launch.FileName.Should().Be(pwsh);
        launch.Arguments.Should().Be("-NoExit -NoLogo -NoProfile -Command \"echo \\\"hi\\\" C:\\\\x\"");
    }

    [Fact]
    public void Build_Windows_WindowsPowerShell_UsesNoProfileCommand()
    {
        const string ps = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";
        var launch = AgentShellCommand.Build("Get-Date", ps, null, OsKind.Windows, Exists(ps), Env(null), System32);

        launch.Arguments.Should().Be("-NoLogo -NoProfile -Command \"Get-Date\"");
    }

    [Fact]
    public void Build_Windows_Cmd_PassesCommandUnescaped()
    {
        const string cmd = @"C:\Windows\System32\cmd.exe";
        var launch = AgentShellCommand.Build("echo \"a\"", cmd, "", OsKind.Windows, Exists(cmd), Env(null), System32);

        launch.Arguments.Should().Be("/d /c \"echo \"a\"\"");
    }

    [Fact]
    public void Build_Windows_Wsl_RunsShLogin()
    {
        const string wsl = @"C:\Windows\System32\wsl.exe";
        var launch = AgentShellCommand.Build("ls", wsl, "", OsKind.Windows, Exists(wsl), Env(null), System32);

        launch.Arguments.Should().Be("sh -lc \"ls\"");
    }

    [Fact]
    public void Build_Windows_GitBash_UsesDashC()
    {
        const string bash = @"C:\Program Files\Git\bin\bash.exe";
        var launch = AgentShellCommand.Build("ls -la", bash, "--login", OsKind.Windows, Exists(bash), Env(null), System32);

        launch.Arguments.Should().Be("--login -c \"ls -la\"");
    }

    // ── macOS / Linux ────────────────────────────────────────────

    [Theory]
    [InlineData(OsKind.MacOS)]
    [InlineData(OsKind.Linux)]
    public void Build_Unix_NoConfiguredShell_UsesUserShellWithDashC(OsKind os)
    {
        var launch = AgentShellCommand.Build("echo \"$HOME\"; ls", "", "", os, Exists("/bin/zsh"), Env("/bin/zsh"));

        launch.FileName.Should().Be("/bin/zsh");
        launch.Arguments.Should().BeEmpty();
        launch.ArgumentList.Should().Equal("-l", "-c", "echo \"$HOME\"; ls");
    }

    [Fact]
    public void Build_Unix_ShellVariableMissing_FallsBackToDefaultShellOfTheOs()
    {
        var mac = AgentShellCommand.Build("pwd", null, null, OsKind.MacOS, Exists("/bin/zsh", "/bin/bash"), Env(null));
        var linux = AgentShellCommand.Build("pwd", null, null, OsKind.Linux, Exists("/bin/zsh", "/bin/bash"), Env(null));

        mac.FileName.Should().Be("/bin/zsh");
        linux.FileName.Should().Be("/bin/bash");
        linux.ArgumentList.Should().Equal("-l", "-c", "pwd");
    }

    [Fact]
    public void Build_Unix_ConfiguredShell_UsesItAndItsArguments()
    {
        var launch = AgentShellCommand.Build("pwd", "/usr/local/bin/fish", "--private", OsKind.MacOS, Exists("/usr/local/bin/fish", "/bin/zsh"), Env("/bin/zsh"));

        launch.FileName.Should().Be("/usr/local/bin/fish");
        launch.ArgumentList.Should().Equal("--private", "-c", "pwd");
    }

    [Fact]
    public void Build_Unix_WindowsShellPathFromOldSettings_IsIgnored()
    {
        var launch = AgentShellCommand.Build("pwd", @"C:\Windows\System32\cmd.exe", "/k", OsKind.Linux, Exists("/bin/bash"), Env("/bin/bash"));

        launch.FileName.Should().Be("/bin/bash");
        launch.ArgumentList.Should().Equal("-l", "-c", "pwd");
    }

    [Fact]
    public void Build_Unix_Pwsh_UsesNoProfileCommand()
    {
        var launch = AgentShellCommand.Build("Get-Date", "/usr/local/bin/pwsh", "", OsKind.MacOS, Exists("/usr/local/bin/pwsh"), Env(null));

        launch.ArgumentList.Should().Equal("-NoLogo", "-NoProfile", "-Command", "Get-Date");
    }

    // ── Comment prefix ───────────────────────────────────────────

    [Theory]
    [InlineData(OsKind.Windows, @"C:\Windows\System32\cmd.exe", "rem")]
    [InlineData(OsKind.Windows, @"C:\Windows\System32\CMD.EXE", "rem")]
    [InlineData(OsKind.Windows, @"C:\Program Files\PowerShell\7\pwsh.exe", "#")]
    [InlineData(OsKind.Windows, "", "#")]
    [InlineData(OsKind.Windows, null, "#")]
    [InlineData(OsKind.MacOS, "/bin/zsh", "#")]
    [InlineData(OsKind.Linux, "/bin/bash", "#")]
    [InlineData(OsKind.Linux, @"C:\Windows\System32\cmd.exe", "#")]
    public void CommentPrefix_PerShellAndOs(OsKind os, string? shell, string expected)
    {
        AgentShellCommand.CommentPrefix(shell, os).Should().Be(expected);
    }

    // ── Handler commands ─────────────────────────────────────────

    [Theory]
    [InlineData("/agent fix the build", "fix the build", "/agent")]
    [InlineData("  /AGENT   what now  ", "what now", "/AGENT")]
    [InlineData("/assistant hello", "hello", "/assistant")]
    [InlineData("assistant: hello", "hello", "assistant:")]
    [InlineData("@assistant hello", "hello", "@assistant")]
    [InlineData("/bot ping", "ping", "/bot")]
    [InlineData("/helper go", "go", "/helper")]
    [InlineData("/agent", "", "/agent")]
    public void TryParseHandlerCommand_HandlerLines_ReturnPrompt(string line, string prompt, string token)
    {
        var settings = new AgentSettings { AdditionalHandlers = "bot, helper" };

        AgentRuntimeService.TryParseHandlerCommand(line, settings, out var parsedPrompt, out var parsedToken).Should().BeTrue();
        parsedPrompt.Should().Be(prompt);
        parsedToken.Should().Be(token);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ls -la")]
    [InlineData("/agents list")]
    [InlineData("helper go")]
    [InlineData("git commit -m '/agent'")]
    public void TryParseHandlerCommand_OtherLines_AreNotIntercepted(string line)
    {
        AgentRuntimeService.TryParseHandlerCommand(line, new AgentSettings(), out _, out _).Should().BeFalse();
    }

    [Fact]
    public void GetHandlers_NormalisesAndDeduplicates()
    {
        var settings = new AgentSettings { Handler = "agent", AgentName = "Agent", AdditionalHandlers = "/bot;bot\n/x" };

        AgentRuntimeService.GetHandlers(settings).Should().Equal("/agent", "/bot", "/x");
    }

    [Fact]
    public void GetHandlers_NothingConfigured_DefaultsToAgent()
    {
        var settings = new AgentSettings { Handler = "", AgentName = "", AdditionalHandlers = "" };

        AgentRuntimeService.GetHandlers(settings).Should().Equal("/agent");
    }

    // ── Settings JSON ────────────────────────────────────────────

    [Fact]
    public void McpServersJson_ParsesAndValidates()
    {
        // The Settings JSON box round-trips the default (PascalCase) names.
        const string json = """[{"Enabled":true,"Name":"files","Command":"npx","Arguments":"-y server","WorkingDirectory":""}]""";

        AgentSettingsJson.TryParseMcpServersJson(json, out var servers, out var error).Should().BeTrue(error);
        AgentSettingsJson.ValidateMcpServers(servers, out error).Should().BeTrue(error);
        servers.Should().ContainSingle(s => s.Name == "files" && s.Command == "npx");
    }

    [Fact]
    public void McpServersJson_DuplicateNames_Rejected()
    {
        var servers = new[]
        {
            new AgentMcpServerConfig { Name = "a", Command = "x" },
            new AgentMcpServerConfig { Name = "A", Command = "y" },
        };

        AgentSettingsJson.ValidateMcpServers(servers, out var error).Should().BeFalse();
        error.Should().Contain("Duplicate");
    }

    [Fact]
    public void CustomToolsJson_NotAnArray_Rejected()
    {
        AgentSettingsJson.TryParseCustomToolsJson("""{"name":"x"}""", out _, out var error).Should().BeFalse();
        error.Should().Contain("array");
    }

    [Fact]
    public void SubmitProfiles_UnknownKey_Rejected()
    {
        var profiles = new[] { new AgentSubmitProfileConfig { Name = "p", SubmitOrder = "enter,tab" } };

        AgentSettingsJson.ValidateSubmitProfiles(profiles, out var error).Should().BeFalse();
        error.Should().Contain("tab");
    }

    // ── Runtime wiring (no network: the pane command path only) ──

    [Fact]
    public void TryHandlePaneCommand_NonHandlerLine_IsNotHandled()
    {
        using var tmp = new TempDir();
        using var runtime = new AgentRuntimeService(new AgentConversationStoreService(tmp.Path), () => null);
        var written = new List<string>();

        runtime.TryHandlePaneCommand("ls -la", new AgentPaneContext
        {
            WorkspaceId = "w", SurfaceId = "s", PaneId = "p", WriteToPane = written.Add,
        }).Should().BeFalse();
        written.Should().BeEmpty();
    }
}
