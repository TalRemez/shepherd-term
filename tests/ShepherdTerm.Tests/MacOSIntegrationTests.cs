using FluentAssertions;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Platform;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal.Pty;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>macOS integration logic that runs on every OS (settings, login environment, shell, openers).</summary>
public class MacOSIntegrationTests
{
    [Fact]
    public void OptionAsMeta_IsOnByDefault_AndAnOldSettingsFileKeepsTheDefault()
    {
        new ShepherdSettings().OptionAsMeta.Should().BeTrue();
        SettingsService.Deserialize("{\"fontSize\": 15}", out _).OptionAsMeta.Should().BeTrue();
        SettingsService.Deserialize("{\"optionAsMeta\": false}", out _).OptionAsMeta.Should().BeFalse();
    }

    // ── Login shell and PATH (Finder-launched app) ───────────────

    private static Func<string, string?> Env(params (string Name, string Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Name == name).Value;

    private static Func<string, bool> Files(params string[] files) => files.Contains;

    private sealed class FakeRunner
    {
        public List<(string Program, IReadOnlyList<string> Args)> Calls { get; } = [];
        public Func<string, IReadOnlyList<string>, string?> Reply { get; set; } = (_, _) => null;

        public string? Run(string program, IReadOnlyList<string> args, TimeSpan timeout)
        {
            timeout.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(5), "startup must never wait long");
            Calls.Add((program, args));
            return Reply(program, args);
        }
    }

    [Theory]
    [InlineData("UserShell: /bin/zsh\n", "/bin/zsh")]
    [InlineData("dsAttrTypeNative:foo: bar\nUserShell: /opt/homebrew/bin/fish\n", "/opt/homebrew/bin/fish")]
    [InlineData("UserShell: zsh", null)]
    [InlineData("No such key: UserShell", null)]
    [InlineData("", null)]
    public void Dscl_UserShellIsParsed(string output, string? expected) =>
        LoginEnvironment.ParseDsclUserShell(output).Should().Be(expected);

    [Fact]
    public void LoginShell_PrefersShellVariable_WithoutRunningAnything()
    {
        var runner = new FakeRunner();
        LoginEnvironment.ResolveLoginShell(OsKind.MacOS, Env(("SHELL", "/opt/homebrew/bin/bash"), ("USER", "alice")),
            Files("/opt/homebrew/bin/bash", "/bin/zsh"), runner.Run).Should().Be("/opt/homebrew/bin/bash");
        runner.Calls.Should().BeEmpty();
    }

    [Fact]
    public void LoginShell_WithoutShellVariable_AsksTheDirectoryService()
    {
        var runner = new FakeRunner { Reply = (_, _) => "UserShell: /opt/homebrew/bin/fish\n" };
        var shell = ShellDetector.DefaultUnixShell(OsKind.MacOS, Env(("USER", "alice")), Files("/opt/homebrew/bin/fish", "/bin/zsh"), runner.Run);
        shell.Program.Should().Be("/opt/homebrew/bin/fish");
        shell.Arguments.Should().BeEmpty("fish is not started with -l here (only zsh/bash)");
        var call = runner.Calls.Should().ContainSingle().Subject;
        call.Program.Should().Be("/usr/bin/dscl");
        call.Args.Should().Equal(".", "-read", "/Users/alice", "UserShell");
    }

    [Fact]
    public void LoginShell_DirectoryFailsOrNamesAMissingShell_FallsBackToZshAsLoginShell()
    {
        var runner = new FakeRunner { Reply = (_, _) => "UserShell: /usr/local/bin/gone\n" };
        var shell = UnixShellCommand.Resolve(null, OsKind.MacOS, Env(("USER", "alice")), Files("/bin/zsh", "/bin/bash"), runner.Run);
        shell.Should().BeEquivalentTo(new UnixCommand("/bin/zsh", ["-l"]));
        UnixShellCommand.Resolve(null, OsKind.MacOS, Env(("USER", "alice")), Files("/bin/zsh"), new FakeRunner().Run).Program.Should().Be("/bin/zsh");
    }

    [Theory]
    [InlineData("../etc")]
    [InlineData("a/b")]
    [InlineData("")]
    [InlineData("two words")]
    public void LoginShell_OddUserNames_AreNotLookedUp(string user)
    {
        var runner = new FakeRunner { Reply = (_, _) => "UserShell: /bin/bash\n" };
        LoginEnvironment.ResolveLoginShell(OsKind.MacOS, Env(("USER", user)), Files("/bin/zsh", "/bin/bash"), runner.Run).Should().Be("/bin/zsh");
        runner.Calls.Should().BeEmpty();
    }

    [Fact]
    public void LoginShell_OnLinux_NeverRunsDscl()
    {
        var runner = new FakeRunner { Reply = (_, _) => "UserShell: /bin/zsh\n" };
        LoginEnvironment.ResolveLoginShell(OsKind.Linux, Env(("USER", "alice")), Files("/bin/bash", "/bin/zsh"), runner.Run).Should().Be("/bin/bash");
        runner.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/usr/bin:/bin:/usr/sbin:/sbin", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    [InlineData("/usr/bin:/bin:/usr/sbin:/sbin:/opt/homebrew/bin", false)]
    [InlineData("/Users/alice/.cargo/bin:/usr/bin:/bin", false)]
    public void Path_FromLaunchd_LooksMinimal(string? path, bool expected) =>
        LoginEnvironment.PathLooksMinimal(path).Should().Be(expected);

    [Fact]
    public void PathProbe_SkipsProfileNoise_AndMerges()
    {
        var output = "Welcome!\nnvm: using node 20\n" + LoginEnvironment.PathMarker + "\n/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin\n";
        var login = LoginEnvironment.ParsePathProbe(output);
        login.Should().Be("/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin");
        LoginEnvironment.MergePath(login!, "/usr/bin:/bin:/usr/sbin:/sbin")
            .Should().Be("/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin");
        LoginEnvironment.ParsePathProbe("no marker here").Should().BeNull();
        LoginEnvironment.ParsePathProbe(LoginEnvironment.PathMarker + "\n").Should().BeNull();
    }

    [Fact]
    public void Apply_FinderLaunch_SetsShellAndTheLoginPath()
    {
        var vars = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin", ["USER"] = "alice" };
        var runner = new FakeRunner
        {
            Reply = (program, args) => program == "/usr/bin/dscl"
                ? "UserShell: /bin/zsh\n"
                : LoginEnvironment.PathMarker + "\n/opt/homebrew/bin:/usr/bin:/bin\n",
        };
        var result = LoginEnvironment.Apply(OsKind.MacOS, n => vars.GetValueOrDefault(n), (n, v) => vars[n] = v, Files("/bin/zsh"), runner.Run);

        vars["SHELL"].Should().Be("/bin/zsh");
        vars["PATH"].Should().Be("/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin");
        result.ShellSet.Should().BeTrue();
        result.PathEntriesAdded.Should().Be(1);
        var probe = runner.Calls.Single(c => c.Program == "/bin/zsh");
        probe.Args.Should().Equal("-l", "-c", $"echo {LoginEnvironment.PathMarker}; /usr/bin/printenv PATH");
    }

    [Fact]
    public void Apply_TerminalLaunch_ChangesNothing()
    {
        var vars = new Dictionary<string, string> { ["PATH"] = "/opt/homebrew/bin:/usr/bin:/bin", ["SHELL"] = "/bin/zsh" };
        var runner = new FakeRunner();
        var result = LoginEnvironment.Apply(OsKind.MacOS, n => vars.GetValueOrDefault(n), (n, v) => vars[n] = v, Files("/bin/zsh"), runner.Run);
        runner.Calls.Should().BeEmpty();
        result.ShellSet.Should().BeFalse();
        vars["PATH"].Should().Be("/opt/homebrew/bin:/usr/bin:/bin");
    }

    [Fact]
    public void Apply_ProbeTimesOutOrThrows_LeavesPathAndNeverThrows()
    {
        var vars = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["SHELL"] = "/bin/zsh" };
        var result = LoginEnvironment.Apply(OsKind.MacOS, n => vars.GetValueOrDefault(n), (n, v) => vars[n] = v, Files("/bin/zsh"), new FakeRunner().Run);
        vars["PATH"].Should().Be("/usr/bin:/bin");
        result.Problem.Should().NotBeNull();

        var thrown = LoginEnvironment.Apply(OsKind.MacOS, n => vars.GetValueOrDefault(n), (n, v) => vars[n] = v, Files("/bin/zsh"),
            (_, _, _) => throw new InvalidOperationException("boom"));
        thrown.Problem.Should().Be(nameof(InvalidOperationException));
        vars["PATH"].Should().Be("/usr/bin:/bin");
    }

    [Theory]
    [InlineData(OsKind.Windows)]
    [InlineData(OsKind.Linux)]
    public void Apply_OffMac_DoesNothing(OsKind os)
    {
        var runner = new FakeRunner();
        LoginEnvironment.Apply(os, _ => null, (_, _) => throw new InvalidOperationException("must not set"), _ => true, runner.Run);
        runner.Calls.Should().BeEmpty();
    }
}
