using CliProgram = ShepherdTerm.Cli.Program;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Layouts;
using ShepherdTerm.Core.Services.Resume;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Separate Shepherd Term instances (<c>STERM_INSTANCE</c>/<c>--instance</c>, <c>STERM_HOME</c>/<c>--home</c>):
/// data folder, pipe and mutex names. Everything resolves from injected arguments and environment;
/// nothing here starts a server or touches a real folder.
/// </summary>
public class ShepherdInstanceTests
{
    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static Func<string, string?> Env(params (string Name, string Value)[] vars)
    {
        var map = vars.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);
        return name => map.GetValueOrDefault(name);
    }

    [Fact]
    public void Resolve_NothingSet_IsTheDefaultInstance()
    {
        var instance = ShepherdInstance.Resolve([], Env());

        instance.Name.Should().BeNull();
        instance.IsDefaultInstance.Should().BeTrue();
        instance.IsDefaultHome.Should().BeTrue();
        instance.Home.Should().Be(Path.Combine(LocalAppData, "ShepherdTerm"));
        instance.AppPipeName.Should().Be("sterm");
        instance.DaemonPipeName.Should().Be("sterm-daemon");
        instance.DaemonMutexName.Should().Be(@"Global\StermDaemon");
        instance.ShellEnvironment().Should().BeEmpty();
    }

    [Fact]
    public void Resolve_ShepherdTermHome_MovesTheDataFolderButKeepsTheDefaultPipes()
    {
        var home = Path.Combine(Path.GetTempPath(), "sterm-home-test");
        var instance = ShepherdInstance.Resolve([], Env(("STERM_HOME", home)));

        instance.Home.Should().Be(home);
        instance.IsDefaultHome.Should().BeFalse();
        instance.PathFor("layouts").Should().Be(Path.Combine(home, "layouts"));
        instance.AppPipeName.Should().Be("sterm");
        instance.DaemonPipeName.Should().Be("sterm-daemon");
        instance.ShellEnvironment().Should().Equal(new Dictionary<string, string> { ["STERM_HOME"] = home, ["CMUX_HOME"] = home });
    }

    [Fact]
    public void Resolve_Instance_SuffixesAppPipeDaemonPipeAndMutex()
    {
        var instance = ShepherdInstance.Resolve([], Env(("STERM_INSTANCE", "demo")));

        instance.Name.Should().Be("demo");
        instance.AppPipeName.Should().Be("sterm-demo");
        instance.DaemonPipeName.Should().Be("sterm-daemon-demo");
        instance.DaemonMutexName.Should().Be(@"Global\StermDaemon-sterm-daemon-demo");
    }

    [Fact]
    public void Resolve_InstanceWithoutHome_GetsItsOwnFolderNotTheDefaultOne()
    {
        var instance = ShepherdInstance.Resolve([], Env(("STERM_INSTANCE", "demo")));
        instance.Home.Should().Be(Path.Combine(LocalAppData, "ShepherdTerm-demo"));
        instance.IsDefaultHome.Should().BeFalse();
    }

    [Fact]
    public void Resolve_CommandLineOptions_WinOverTheEnvironment()
    {
        var home = Path.Combine(Path.GetTempPath(), "sterm-demo-home");
        var instance = ShepherdInstance.Resolve(["--instance", "demo", "--home", home],
            Env(("STERM_INSTANCE", "other"), ("STERM_HOME", @"C:\elsewhere")));

        instance.Name.Should().Be("demo");
        instance.Home.Should().Be(home);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData(@"..\x")]
    [InlineData("a/b")]
    [InlineData("-leading")]
    public void Resolve_InvalidInstanceName_Throws(string name)
    {
        // Falling back to the default instance would make a "separate" instance use the real pipes.
        var act = () => ShepherdInstance.Resolve([], Env(("STERM_INSTANCE", name)));
        act.Should().Throw<ArgumentException>().WithMessage("*instance name*");
    }

    [Fact]
    public void Resolve_BlankValues_AreIgnored()
    {
        ShepherdInstance.Resolve([], Env(("STERM_INSTANCE", "  "), ("STERM_HOME", ""))).IsDefaultInstance.Should().BeTrue();
    }

    [Fact]
    public void ShellEnvironment_SeparateInstance_PointsPaneShellsAtIt()
    {
        var home = Path.Combine(Path.GetTempPath(), "sterm-demo-home");
        var instance = ShepherdInstance.Resolve(["--instance", "demo", "--home", home], Env());

        var env = StermPaneEnvironment.For("ws", "s", "p", instance.ShellEnvironment());

        env["STERM_INSTANCE"].Should().Be("demo");
        env["STERM_PIPE_TAG"].Should().Be("demo");
        env["STERM_HOME"].Should().Be(home);
        env["STERM_PANE_ID"].Should().Be("p");
    }

    [Fact]
    public void ShellEnvironment_DefaultInstance_AddsNothing()
    {
        var env = StermPaneEnvironment.For("ws", "s", "p", ShepherdInstance.Resolve([], Env()).ShellEnvironment());
        env.Keys.Should().NotContain(["STERM_INSTANCE", "STERM_PIPE_TAG", "STERM_HOME"]);
    }

    // ── Leading global options ──────────────────────────────────

    [Fact]
    public void ReadGlobalOptions_OnlyBeforeTheCommand()
    {
        var (instance, home, rest) = ShepherdInstance.ReadGlobalOptions(["send", "--instance", "x", "--text", "--home"]);
        instance.Should().BeNull();
        home.Should().BeNull();
        rest.Should().Equal("send", "--instance", "x", "--text", "--home");
    }

    [Fact]
    public void ReadGlobalOptions_StripsThemAndKeepsOtherOptionsWithTheirValues()
    {
        var (instance, home, rest) = ShepherdInstance.ReadGlobalOptions(["--pipe", "p1", "--instance", "demo", "--home", @"C:\h", "--idle-minutes", "5"]);
        instance.Should().Be("demo");
        home.Should().Be(@"C:\h");
        rest.Should().Equal("--pipe", "p1", "--idle-minutes", "5");
    }

    [Fact]
    public void Cli_GlobalOptions_AreStrippedBeforeTheCommand()
    {
        // --home only (no --instance): PipeTag is left alone, so this doesn't race other CLI tests.
        CliProgram.ApplyGlobalOptions(["--home", @"C:\h", "status"]).Should().Equal("status");
        CliProgram.ApplyGlobalOptions(["status", "--home", "x"]).Should().Equal("status", "--home", "x");
    }

    [Fact]
    public void Cli_DefaultPipeTag_PipeTagThenInstanceThenDefault()
    {
        CliProgram.DefaultPipeTag(Env(("STERM_PIPE_TAG", "a"), ("STERM_INSTANCE", "b"))).Should().Be("a");
        CliProgram.DefaultPipeTag(Env(("STERM_INSTANCE", "b"))).Should().Be("b");
        CliProgram.DefaultPipeTag(Env()).Should().BeNull();
        NamedPipeServer.PipeNameForTag("b").Should().Be("sterm-b");
        NamedPipeServer.PipeNameForTag(null).Should().Be("sterm");
    }

    // ── Daemon ──────────────────────────────────────────────────

    [Fact]
    public void DaemonMutex_CustomPipe_KeepsTheHistoricalNameScheme()
    {
        ShepherdInstance.DaemonMutexNameFor("sterm-daemon").Should().Be(@"Global\StermDaemon");
        ShepherdInstance.DaemonMutexNameFor("sterm-test-123").Should().Be(@"Global\StermDaemon-sterm-test-123");
    }

    [Fact]
    public void DaemonLaunchArguments_DefaultInstance_None()
    {
        DaemonClient.DaemonLaunchArguments("sterm-daemon", ShepherdInstance.Resolve([], Env())).Should().BeEmpty();
    }

    [Fact]
    public void DaemonLaunchArguments_SeparateInstance_PassPipeInstanceAndHome()
    {
        var home = Path.Combine(Path.GetTempPath(), "sterm-demo-home");
        var instance = ShepherdInstance.Resolve(["--instance", "demo", "--home", home], Env());
        DaemonClient.DaemonLaunchArguments(instance.DaemonPipeName, instance)
            .Should().Equal("--pipe", "sterm-daemon-demo", "--instance", "demo", "--home", home);
    }

    [Fact]
    public void GhosttyConfig_OwnHome_ReadsOnlyTheInstancesConfig()
    {
        var home = Path.Combine(Path.GetTempPath(), "sterm-demo-home");
        GhosttyConfigReader.ConfigPathsFor(ShepherdInstance.Resolve(["--home", home], Env()))
            .Should().Equal(Path.Combine(home, "ghostty", "config"));
    }

    [Fact]
    public void GhosttyConfig_DefaultHome_ReadsTheUsersConfig()
    {
        var paths = GhosttyConfigReader.ConfigPathsFor(ShepherdInstance.Resolve([], Env()));
        paths.Should().HaveCount(2);
        paths[0].Should().EndWith(Path.Combine(".config", "ghostty", "config"));
    }

    // ── Default paths are unchanged ─────────────────────────────

    [Fact]
    public void DefaultPaths_WithoutShepherdTermHome_StayUnderLocalAppDataShepherdTerm()
    {
        // The test process itself is the default instance unless someone runs the tests inside a
        // separate one; then this check doesn't apply.
        if (Environment.GetEnvironmentVariable("STERM_HOME") is { Length: > 0 }
            || Environment.GetEnvironmentVariable("STERM_INSTANCE") is { Length: > 0 })
            return;

        var root = Path.Combine(LocalAppData, "ShepherdTerm");
        ShepherdInstance.Current.Should().Be(new ShepherdInstance(null, root));
        ShepherdPaths.Home.Should().Be(root);
        SettingsService.DefaultPath.Should().Be(Path.Combine(root, "settings.json"));
        SessionPersistenceService.DefaultStatePath.Should().Be(Path.Combine(root, "session.json"));
        LayoutPresetStore.DefaultDirectory.Should().Be(Path.Combine(root, "layouts"));
        PaneAgentSessionStore.DefaultPath.Should().Be(Path.Combine(root, "pane-agents.json"));
        TeamsWebhookUrlResolver.DefaultEnvFilePath.Should().Be(Path.Combine(root, "sterm.env"));
        TeamsQuestionStore.DefaultPath.Should().Be(Path.Combine(root, "teams-ask-state.json"));
        TeamsAskLog.DefaultPath.Should().Be(Path.Combine(root, "logs", "teams-inbound.log"));
        RestoreLog.DefaultPath.Should().Be(Path.Combine(root, "logs", "restore.log"));
        AgentTimelineLog.DefaultDirectory.Should().Be(Path.Combine(root, "logs", "agent-timeline"));
    }
}
