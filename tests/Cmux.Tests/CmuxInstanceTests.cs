using CliProgram = Cmux.Cli.Program;
using Cmux.Core.Config;
using Cmux.Core.IPC;
using Cmux.Core.Services;
using Cmux.Core.Services.Layouts;
using Cmux.Core.Services.Resume;
using Cmux.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

/// <summary>
/// Separate cmux instances (<c>CMUX_INSTANCE</c>/<c>--instance</c>, <c>CMUX_HOME</c>/<c>--home</c>):
/// data folder, pipe and mutex names. Everything resolves from injected arguments and environment;
/// nothing here starts a server or touches a real folder.
/// </summary>
public class CmuxInstanceTests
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
        var instance = CmuxInstance.Resolve([], Env());

        instance.Name.Should().BeNull();
        instance.IsDefaultInstance.Should().BeTrue();
        instance.IsDefaultHome.Should().BeTrue();
        instance.Home.Should().Be(Path.Combine(LocalAppData, "cmux"));
        instance.AppPipeName.Should().Be("cmux");
        instance.DaemonPipeName.Should().Be("cmux-daemon");
        instance.DaemonMutexName.Should().Be(@"Global\CmuxDaemon");
        instance.ShellEnvironment().Should().BeEmpty();
    }

    [Fact]
    public void Resolve_CmuxHome_MovesTheDataFolderButKeepsTheDefaultPipes()
    {
        var home = Path.Combine(Path.GetTempPath(), "cmux-home-test");
        var instance = CmuxInstance.Resolve([], Env(("CMUX_HOME", home)));

        instance.Home.Should().Be(home);
        instance.IsDefaultHome.Should().BeFalse();
        instance.PathFor("layouts").Should().Be(Path.Combine(home, "layouts"));
        instance.AppPipeName.Should().Be("cmux");
        instance.DaemonPipeName.Should().Be("cmux-daemon");
        instance.ShellEnvironment().Should().Equal(new Dictionary<string, string> { ["CMUX_HOME"] = home });
    }

    [Fact]
    public void Resolve_Instance_SuffixesAppPipeDaemonPipeAndMutex()
    {
        var instance = CmuxInstance.Resolve([], Env(("CMUX_INSTANCE", "demo")));

        instance.Name.Should().Be("demo");
        instance.AppPipeName.Should().Be("cmux-demo");
        instance.DaemonPipeName.Should().Be("cmux-daemon-demo");
        instance.DaemonMutexName.Should().Be(@"Global\CmuxDaemon-cmux-daemon-demo");
    }

    [Fact]
    public void Resolve_InstanceWithoutHome_GetsItsOwnFolderNotTheDefaultOne()
    {
        var instance = CmuxInstance.Resolve([], Env(("CMUX_INSTANCE", "demo")));
        instance.Home.Should().Be(Path.Combine(LocalAppData, "cmux-demo"));
        instance.IsDefaultHome.Should().BeFalse();
    }

    [Fact]
    public void Resolve_CommandLineOptions_WinOverTheEnvironment()
    {
        var home = Path.Combine(Path.GetTempPath(), "cmux-demo-home");
        var instance = CmuxInstance.Resolve(["--instance", "demo", "--home", home],
            Env(("CMUX_INSTANCE", "other"), ("CMUX_HOME", @"C:\elsewhere")));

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
        var act = () => CmuxInstance.Resolve([], Env(("CMUX_INSTANCE", name)));
        act.Should().Throw<ArgumentException>().WithMessage("*instance name*");
    }

    [Fact]
    public void Resolve_BlankValues_AreIgnored()
    {
        CmuxInstance.Resolve([], Env(("CMUX_INSTANCE", "  "), ("CMUX_HOME", ""))).IsDefaultInstance.Should().BeTrue();
    }

    [Fact]
    public void ShellEnvironment_SeparateInstance_PointsPaneShellsAtIt()
    {
        var home = Path.Combine(Path.GetTempPath(), "cmux-demo-home");
        var instance = CmuxInstance.Resolve(["--instance", "demo", "--home", home], Env());

        var env = CmuxPaneEnvironment.For("ws", "s", "p", instance.ShellEnvironment());

        env["CMUX_INSTANCE"].Should().Be("demo");
        env["CMUX_PIPE_TAG"].Should().Be("demo");
        env["CMUX_HOME"].Should().Be(home);
        env["CMUX_PANE_ID"].Should().Be("p");
    }

    [Fact]
    public void ShellEnvironment_DefaultInstance_AddsNothing()
    {
        var env = CmuxPaneEnvironment.For("ws", "s", "p", CmuxInstance.Resolve([], Env()).ShellEnvironment());
        env.Keys.Should().NotContain(["CMUX_INSTANCE", "CMUX_PIPE_TAG", "CMUX_HOME"]);
    }

    // ── Leading global options ──────────────────────────────────

    [Fact]
    public void ReadGlobalOptions_OnlyBeforeTheCommand()
    {
        var (instance, home, rest) = CmuxInstance.ReadGlobalOptions(["send", "--instance", "x", "--text", "--home"]);
        instance.Should().BeNull();
        home.Should().BeNull();
        rest.Should().Equal("send", "--instance", "x", "--text", "--home");
    }

    [Fact]
    public void ReadGlobalOptions_StripsThemAndKeepsOtherOptionsWithTheirValues()
    {
        var (instance, home, rest) = CmuxInstance.ReadGlobalOptions(["--pipe", "p1", "--instance", "demo", "--home", @"C:\h", "--idle-minutes", "5"]);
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
        CliProgram.DefaultPipeTag(Env(("CMUX_PIPE_TAG", "a"), ("CMUX_INSTANCE", "b"))).Should().Be("a");
        CliProgram.DefaultPipeTag(Env(("CMUX_INSTANCE", "b"))).Should().Be("b");
        CliProgram.DefaultPipeTag(Env()).Should().BeNull();
        NamedPipeServer.PipeNameForTag("b").Should().Be("cmux-b");
        NamedPipeServer.PipeNameForTag(null).Should().Be("cmux");
    }

    // ── Daemon ──────────────────────────────────────────────────

    [Fact]
    public void DaemonMutex_CustomPipe_KeepsTheHistoricalNameScheme()
    {
        CmuxInstance.DaemonMutexNameFor("cmux-daemon").Should().Be(@"Global\CmuxDaemon");
        CmuxInstance.DaemonMutexNameFor("cmux-test-123").Should().Be(@"Global\CmuxDaemon-cmux-test-123");
    }

    [Fact]
    public void DaemonLaunchArguments_DefaultInstance_None()
    {
        DaemonClient.DaemonLaunchArguments("cmux-daemon", CmuxInstance.Resolve([], Env())).Should().BeEmpty();
    }

    [Fact]
    public void DaemonLaunchArguments_SeparateInstance_PassPipeInstanceAndHome()
    {
        var home = Path.Combine(Path.GetTempPath(), "cmux-demo-home");
        var instance = CmuxInstance.Resolve(["--instance", "demo", "--home", home], Env());
        DaemonClient.DaemonLaunchArguments(instance.DaemonPipeName, instance)
            .Should().Equal("--pipe", "cmux-daemon-demo", "--instance", "demo", "--home", home);
    }

    [Fact]
    public void GhosttyConfig_OwnHome_ReadsOnlyTheInstancesConfig()
    {
        var home = Path.Combine(Path.GetTempPath(), "cmux-demo-home");
        GhosttyConfigReader.ConfigPathsFor(CmuxInstance.Resolve(["--home", home], Env()))
            .Should().Equal(Path.Combine(home, "ghostty", "config"));
    }

    [Fact]
    public void GhosttyConfig_DefaultHome_ReadsTheUsersConfig()
    {
        var paths = GhosttyConfigReader.ConfigPathsFor(CmuxInstance.Resolve([], Env()));
        paths.Should().HaveCount(2);
        paths[0].Should().EndWith(Path.Combine(".config", "ghostty", "config"));
    }

    // ── Default paths are unchanged ─────────────────────────────

    [Fact]
    public void DefaultPaths_WithoutCmuxHome_StayUnderLocalAppDataCmux()
    {
        // The test process itself is the default instance unless someone runs the tests inside a
        // separate one; then this check doesn't apply.
        if (Environment.GetEnvironmentVariable("CMUX_HOME") is { Length: > 0 }
            || Environment.GetEnvironmentVariable("CMUX_INSTANCE") is { Length: > 0 })
            return;

        var root = Path.Combine(LocalAppData, "cmux");
        CmuxInstance.Current.Should().Be(new CmuxInstance(null, root));
        CmuxPaths.Home.Should().Be(root);
        SettingsService.DefaultPath.Should().Be(Path.Combine(root, "settings.json"));
        SessionPersistenceService.DefaultStatePath.Should().Be(Path.Combine(root, "session.json"));
        LayoutPresetStore.DefaultDirectory.Should().Be(Path.Combine(root, "layouts"));
        PaneAgentSessionStore.DefaultPath.Should().Be(Path.Combine(root, "pane-agents.json"));
        TeamsWebhookUrlResolver.DefaultEnvFilePath.Should().Be(Path.Combine(root, "cmux.env"));
        TeamsQuestionStore.DefaultPath.Should().Be(Path.Combine(root, "teams-ask-state.json"));
        TeamsAskLog.DefaultPath.Should().Be(Path.Combine(root, "logs", "teams-inbound.log"));
        RestoreLog.DefaultPath.Should().Be(Path.Combine(root, "logs", "restore.log"));
        AgentTimelineLog.DefaultDirectory.Should().Be(Path.Combine(root, "logs", "agent-timeline"));
    }
}
