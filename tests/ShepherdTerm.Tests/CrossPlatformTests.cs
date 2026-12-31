using System.Text;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Platform;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Integration;
using ShepherdTerm.Core.Services.Resume;
using ShepherdTerm.Core.Services.Updates;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.Core.Terminal.Pty;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// The macOS/Linux logic of the cross-platform Core, tested on every OS: OS and environment are
/// injected, process tables are captured sample text. Nothing here starts a process.
/// </summary>
public class CrossPlatformTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] vars)
    {
        var map = vars.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        return name => map.GetValueOrDefault(name);
    }

    private static Func<string, bool> Files(params string[] paths)
    {
        var set = paths.ToHashSet(StringComparer.Ordinal);
        return set.Contains;
    }

    // ── HostOs ──────────────────────────────────────────────────

    [Fact]
    public void HostOs_Join_UsesTheSeparatorOfTheRequestedOs()
    {
        HostOs.Join(OsKind.MacOS, "/Users/me", "Library", "Application Support").Should().Be("/Users/me/Library/Application Support");
        HostOs.Join(OsKind.Linux, "/home/me/", ".local", "share").Should().Be("/home/me/.local/share");
        HostOs.Join(OsKind.Linux, "/home/me", "/abs").Should().Be("/abs");
        HostOs.Join(OsKind.Windows, @"C:\Users\me", "AppData").Should().Be(@"C:\Users\me\AppData");
    }

    [Fact]
    public void HostOs_ExecutableNamesAndPathSeparators()
    {
        HostOs.ExecutableName("sterm", OsKind.Windows).Should().Be("sterm.exe");
        HostOs.ExecutableName("sterm", OsKind.MacOS).Should().Be("sterm");
        HostOs.ExecutableName("sterm-daemon", OsKind.Linux).Should().Be("sterm-daemon");
        HostOs.PathListSeparator(OsKind.Windows).Should().Be(';');
        HostOs.PathListSeparator(OsKind.Linux).Should().Be(':');
    }

    [Fact]
    public void HostOs_Current_MatchesTheRuntime()
    {
        HostOs.Current.Should().Be(OperatingSystem.IsWindows() ? OsKind.Windows : OperatingSystem.IsMacOS() ? OsKind.MacOS : OsKind.Linux);
    }

    // ── Unix constants (ioctl / spawn flags differ per OS) ──────

    [Fact]
    public void UnixConstants_Linux()
    {
        var c = UnixConstants.Linux;
        c.TIOCSWINSZ.Should().Be((nuint)0x5414);
        c.TIOCSCTTY.Should().Be((nuint)0x540E);
        c.FIOCLEX.Should().Be((nuint)0x5451);
        c.PosixSpawnSetSid.Should().Be(0x80);
        c.PosixSpawnSetSigDef.Should().Be(0x04);
        c.PosixSpawnSetSigMask.Should().Be(0x08);
        c.EAgain.Should().Be(11);
        c.SigSetMask.Should().Be(2);
        c.SigStop.Should().Be(19);
    }

    [Fact]
    public void UnixConstants_MacOS()
    {
        var c = UnixConstants.MacOS;
        c.TIOCSWINSZ.Should().Be((nuint)0x80087467);
        c.TIOCSCTTY.Should().Be((nuint)0x20007461);
        c.FIOCLEX.Should().Be((nuint)0x20006601);
        c.PosixSpawnSetSid.Should().Be(0x0400);
        c.PosixSpawnSetSigDef.Should().Be(0x04);
        c.PosixSpawnSetSigMask.Should().Be(0x08);
        c.EAgain.Should().Be(35);
        c.SigSetMask.Should().Be(3);
        c.SigStop.Should().Be(17);
        UnixConstants.For(OsKind.MacOS).Should().BeSameAs(UnixConstants.MacOS);
        UnixConstants.For(OsKind.Linux).Should().BeSameAs(UnixConstants.Linux);
    }

    [Fact]
    public void UnixConstants_IoctlNumbers_MatchTheirEncoding()
    {
        // BSD _IOW('t', 103, struct winsize): IOC_IN 0x80000000 | (sizeof 8 << 16) | ('t' << 8) | 103.
        ((nuint)(0x80000000u | (8u << 16) | ((uint)'t' << 8) | 103u)).Should().Be(UnixConstants.MacOS.TIOCSWINSZ);
        // BSD _IO('t', 97) / _IO('f', 1): IOC_VOID 0x20000000.
        ((nuint)(0x20000000u | ((uint)'t' << 8) | 97u)).Should().Be(UnixConstants.MacOS.TIOCSCTTY);
        ((nuint)(0x20000000u | ((uint)'f' << 8) | 1u)).Should().Be(UnixConstants.MacOS.FIOCLEX);
    }

    // ── Pipe names / Unix socket paths ──────────────────────────

    private const string MacTemp = "/var/folders/k3/2x9z8yq55x1b2c3d4e5f6g7h80000gn/T/";

    [Fact]
    public void PipeEndpoint_Windows_NameIsUnchanged()
    {
        PipeEndpoint.StreamNameFor("sterm-daemon-demo", OsKind.Windows, @"C:\Temp\", "0").Should().Be("sterm-daemon-demo");
        PipeEndpoint.SocketPathFor("sterm", OsKind.Windows, @"C:\Temp\", "0").Should().BeNull();
    }

    [Fact]
    public void PipeEndpoint_ShortName_StaysUnderTmpDir()
    {
        PipeEndpoint.StreamNameFor("sterm", OsKind.MacOS, MacTemp, "501").Should().Be("sterm");
        PipeEndpoint.SocketPathFor("sterm", OsKind.MacOS, MacTemp, "501").Should().Be(MacTemp + "CoreFxPipe_sterm");
        PipeEndpoint.StreamNameFor("sterm-daemon", OsKind.Linux, "/tmp/", "1000").Should().Be("sterm-daemon");
        PipeEndpoint.SocketPathFor("sterm-daemon", OsKind.Linux, "/tmp/", "1000").Should().Be("/tmp/CoreFxPipe_sterm-daemon");
    }

    [Fact]
    public void PipeEndpoint_TooLongForMacTmpDir_UsesShortTmpPath()
    {
        var name = "sterm-daemon-test-" + new string('a', 32);
        (Encoding.UTF8.GetByteCount(MacTemp + "CoreFxPipe_" + name) + 1).Should().BeGreaterThan(104, "the test name must overflow sun_path");

        var stream = PipeEndpoint.StreamNameFor(name, OsKind.MacOS, MacTemp, "501");
        stream.Should().Be("/tmp/sterm-501-" + name);
        PipeEndpoint.SocketPathFor(name, OsKind.MacOS, MacTemp, "501").Should().Be(stream);
        PipeEndpoint.FitsSocketPath(stream, OsKind.MacOS).Should().BeTrue();
    }

    [Fact]
    public void PipeEndpoint_VeryLongName_IsHashedAndStillFits()
    {
        var name = "sterm-daemon-" + new string('x', 120);
        var stream = PipeEndpoint.StreamNameFor(name, OsKind.Linux, "/tmp/", "1000");
        stream.Should().StartWith("/tmp/sterm-1000-").And.HaveLength("/tmp/sterm-1000-".Length + 16);
        PipeEndpoint.FitsSocketPath(stream, OsKind.Linux).Should().BeTrue();
        PipeEndpoint.StreamNameFor(name, OsKind.Linux, "/tmp/", "1000").Should().Be(stream, "client and server must agree");
    }

    [Fact]
    public void PipeEndpoint_AbsoluteName_IsUsedAsIs()
    {
        PipeEndpoint.StreamNameFor("/run/user/1000/sterm.sock", OsKind.Linux, "/tmp/", "1000").Should().Be("/run/user/1000/sterm.sock");
    }

    [Fact]
    public void PipeEndpoint_SunPathLimits()
    {
        PipeEndpoint.MaxSocketPathBytes(OsKind.MacOS).Should().Be(104);
        PipeEndpoint.MaxSocketPathBytes(OsKind.Linux).Should().Be(108);
        PipeEndpoint.FitsSocketPath("/" + new string('a', 102), OsKind.MacOS).Should().BeTrue("103 bytes + NUL = 104");
        PipeEndpoint.FitsSocketPath("/" + new string('a', 103), OsKind.MacOS).Should().BeFalse();
        PipeEndpoint.FitsSocketPath("/" + new string('a', 106), OsKind.Linux).Should().BeTrue();
        PipeEndpoint.FitsSocketPath("/" + new string('a', 107), OsKind.Linux).Should().BeFalse();
        PipeEndpoint.FitsSocketPath("/" + new string('é', 52), OsKind.MacOS).Should().BeFalse("UTF-8 bytes count, not chars");
    }

    [Fact]
    public void PipeEndpoint_Options_AddCurrentUserOnlyOnUnixOnly()
    {
        var options = PipeEndpoint.Options(System.IO.Pipes.PipeOptions.Asynchronous);
        if (OperatingSystem.IsWindows())
            options.Should().Be(System.IO.Pipes.PipeOptions.Asynchronous);
        else
            options.Should().HaveFlag(System.IO.Pipes.PipeOptions.CurrentUserOnly);
    }

    [Fact]
    public void PipeEndpoint_Exists_FalseForAPipeNobodyServes()
    {
        PipeEndpoint.Exists("sterm-test-none-" + Guid.NewGuid().ToString("N")).Should().BeFalse();
    }

    [Fact]
    public void NamedMutex_WithGlobalPrefix_WorksOnThisOs()
    {
        // The daemon's single-instance mutex ("Global\StermDaemon[-pipe]") must be creatable everywhere.
        var name = ShepherdInstance.DaemonMutexNameFor("sterm-daemon-test-" + Guid.NewGuid().ToString("N")[..12]);
        using var mutex = new Mutex(false, name);
        mutex.WaitOne(TimeSpan.FromSeconds(1)).Should().BeTrue();
        mutex.ReleaseMutex();
    }

    // ── Data folders ────────────────────────────────────────────

    [Fact]
    public void Instance_MacOS_DefaultHome_IsApplicationSupport()
    {
        var instance = ShepherdInstance.Resolve([], Env(("HOME", "/Users/me")), OsKind.MacOS);
        instance.Home.Should().Be("/Users/me/Library/Application Support/ShepherdTerm");
        instance.IsDefaultHome.Should().BeTrue();
        instance.LegacyHome.Should().BeNull("there is no cmux data to migrate outside Windows");
        instance.ShellEnvironment().Should().BeEmpty();
    }

    [Fact]
    public void Instance_Linux_DefaultHome_FollowsXdgDataHome()
    {
        ShepherdInstance.Resolve([], Env(("HOME", "/home/me")), OsKind.Linux).Home
            .Should().Be("/home/me/.local/share/ShepherdTerm");
        ShepherdInstance.Resolve([], Env(("HOME", "/home/me"), ("XDG_DATA_HOME", "/data/xdg")), OsKind.Linux).Home
            .Should().Be("/data/xdg/ShepherdTerm");
        ShepherdInstance.Resolve([], Env(("HOME", "/home/me"), ("XDG_DATA_HOME", "relative/ignored")), OsKind.Linux).Home
            .Should().Be("/home/me/.local/share/ShepherdTerm", "XDG requires an absolute path");
    }

    [Fact]
    public void Instance_Unix_NamedInstance_GetsItsOwnFolder()
    {
        var mac = ShepherdInstance.Resolve([], Env(("HOME", "/Users/me"), ("STERM_INSTANCE", "demo")), OsKind.MacOS);
        mac.Home.Should().Be("/Users/me/Library/Application Support/ShepherdTerm-demo");
        mac.IsDefaultHome.Should().BeFalse();
        mac.LegacyHome.Should().BeNull();
        mac.AppPipeName.Should().Be("sterm-demo");
        mac.DaemonPipeName.Should().Be("sterm-daemon-demo");
        mac.PathFor("settings.json").Should().Be("/Users/me/Library/Application Support/ShepherdTerm-demo/settings.json");

        ShepherdInstance.Resolve(["--instance", "demo"], Env(("HOME", "/home/me")), OsKind.Linux).Home
            .Should().Be("/home/me/.local/share/ShepherdTerm-demo");
    }

    [Fact]
    public void Instance_Unix_HomeOption_ExpandsTilde()
    {
        var instance = ShepherdInstance.Resolve(["--home", "~/sterm-demo"], Env(("HOME", "/home/me")), OsKind.Linux);
        instance.Home.Should().Be("/home/me/sterm-demo");
        instance.IsDefaultHome.Should().BeFalse();
        instance.ShellEnvironment()[ShepherdInstance.HomeVariable].Should().Be("/home/me/sterm-demo");
    }

    [Fact]
    public void Instance_Windows_InjectedEnvironment_MatchesTheHistoricLayout()
    {
        var instance = ShepherdInstance.Resolve([], Env(("LOCALAPPDATA", @"C:\Users\me\AppData\Local")), OsKind.Windows);
        instance.Home.Should().Be(@"C:\Users\me\AppData\Local\ShepherdTerm");
        instance.IsDefaultHome.Should().BeTrue();
        instance.LegacyHome.Should().Be(@"C:\Users\me\AppData\Local\cmux");
        ShepherdInstance.Resolve([], Env(("LOCALAPPDATA", @"C:\Users\me\AppData\Local"), ("STERM_INSTANCE", "demo")), OsKind.Windows)
            .LegacyHome.Should().Be(@"C:\Users\me\AppData\Local\cmux-demo");
    }

    [Fact]
    public void Ghostty_MacOS_ReadsXdgThenApplicationSupport()
    {
        var instance = ShepherdInstance.Resolve([], Env(("HOME", "/Users/me")), OsKind.MacOS);
        GhosttyConfigReader.ConfigPathsFor(instance, Env(("HOME", "/Users/me"))).Should().Equal(
            "/Users/me/.config/ghostty/config",
            "/Users/me/Library/Application Support/com.mitchellh.ghostty/config");
    }

    [Fact]
    public void Ghostty_Linux_HonoursXdgConfigHome()
    {
        var instance = ShepherdInstance.Resolve([], Env(("HOME", "/home/me")), OsKind.Linux);
        GhosttyConfigReader.ConfigPathsFor(instance, Env(("HOME", "/home/me"))).Should().Equal("/home/me/.config/ghostty/config");
        GhosttyConfigReader.ConfigPathsFor(instance, Env(("HOME", "/home/me"), ("XDG_CONFIG_HOME", "/cfg"))).Should().Equal("/cfg/ghostty/config");
    }

    [Fact]
    public void Ghostty_Unix_OwnHome_ReadsOnlyTheInstancesConfig()
    {
        var instance = ShepherdInstance.Resolve(["--home", "/tmp/demo-home"], Env(("HOME", "/home/me")), OsKind.Linux);
        GhosttyConfigReader.ConfigPathsFor(instance, Env(("HOME", "/home/me"))).Should().Equal("/tmp/demo-home/ghostty/config");
    }

    // ── Shells ──────────────────────────────────────────────────

    [Fact]
    public void DefaultUnixShell_PrefersShell_AsALoginShell()
    {
        var shell = ShellDetector.DefaultUnixShell(OsKind.MacOS, Env(("SHELL", "/opt/homebrew/bin/bash")), Files("/opt/homebrew/bin/bash", "/bin/zsh"));
        shell.Program.Should().Be("/opt/homebrew/bin/bash");
        shell.Arguments.Should().Equal("-l");
    }

    [Fact]
    public void DefaultUnixShell_FallsBackPerOs()
    {
        ShellDetector.DefaultUnixShell(OsKind.MacOS, Env(), Files("/bin/zsh", "/bin/bash", "/bin/sh")).Program.Should().Be("/bin/zsh");
        ShellDetector.DefaultUnixShell(OsKind.Linux, Env(), Files("/bin/zsh", "/bin/bash", "/bin/sh")).Program.Should().Be("/bin/bash");
        ShellDetector.DefaultUnixShell(OsKind.Linux, Env(("SHELL", "/missing/fish")), Files("/bin/sh")).Should()
            .BeEquivalentTo(new UnixCommand("/bin/sh", []), "sh gets no -l");
    }

    [Fact]
    public void DefaultUnixShell_NonLoginShells_GetNoFlag()
    {
        var fish = ShellDetector.DefaultUnixShell(OsKind.Linux, Env(("SHELL", "/usr/bin/fish")), Files("/usr/bin/fish"));
        fish.Program.Should().Be("/usr/bin/fish");
        fish.Arguments.Should().BeEmpty();
    }

    [Fact]
    public void UnixShells_DefaultFirst_ThenEtcShells_WithoutDuplicates()
    {
        const string etcShells = "# List of acceptable shells\n/bin/bash\n/bin/csh\n/bin/zsh\n/usr/local/bin/fish\n/bin/zsh\n";
        var shells = ShellDetector.UnixShells(OsKind.MacOS, Env(("SHELL", "/bin/zsh")),
            Files("/bin/bash", "/bin/csh", "/bin/zsh", "/usr/local/bin/fish"), etcShells);
        shells.Select(s => s.Path).Should().Equal("/bin/zsh", "/bin/bash", "/usr/local/bin/fish");
        shells[0].Name.Should().Be("zsh");
    }

    [Fact]
    public void UnixShellCommand_Split_FollowsPosixQuoting()
    {
        UnixShellCommand.Split("bash -c 'echo a  b' \"x \\\"y\\\"\" plain\\ word").Should()
            .Equal("bash", "-c", "echo a  b", "x \"y\"", "plain word");
        UnixShellCommand.Split("  ").Should().BeEmpty();
        UnixShellCommand.Split("a ''").Should().Equal("a", "");
    }

    [Fact]
    public void UnixShellCommand_Resolve_NullIsTheDefaultLoginShell()
    {
        var command = UnixShellCommand.Resolve(null, OsKind.MacOS, Env(("SHELL", "/bin/zsh")), Files("/bin/zsh"));
        command.Should().BeEquivalentTo(new UnixCommand("/bin/zsh", ["-l"]));
    }

    [Fact]
    public void UnixShellCommand_Resolve_LooksUpTheProgramOnTheShellsPath()
    {
        var env = Env(("PATH", "/usr/local/bin:/usr/bin:/bin"));
        var command = UnixShellCommand.Resolve("fish --private", OsKind.Linux, env, Files("/usr/bin/fish"));
        command.Program.Should().Be("/usr/bin/fish");
        command.Arguments.Should().Equal("--private");

        UnixShellCommand.Resolve("bash", OsKind.Linux, env, Files("/bin/bash")).Should()
            .BeEquivalentTo(new UnixCommand("/bin/bash", ["-l"]), "a bare bash is a login shell");
    }

    [Fact]
    public void UnixShellCommand_Resolve_ExistingPathWithSpaces_IsOneProgram()
    {
        const string program = "/Applications/My Tools/bin/zsh";
        UnixShellCommand.Resolve(program, OsKind.MacOS, Env(), Files(program)).Should()
            .BeEquivalentTo(new UnixCommand(program, ["-l"]));
    }

    [Fact]
    public void UnixShellCommand_FindProgram()
    {
        UnixShellCommand.FindProgram("zsh", "/a:/b/", Files("/b/zsh")).Should().Be("/b/zsh");
        UnixShellCommand.FindProgram("./tool", "/a", Files()).Should().Be("./tool");
        UnixShellCommand.FindProgram("nope", "/a", Files()).Should().BeNull();
    }

    // ── Pty environment ─────────────────────────────────────────

    [Fact]
    public void BuildUnixEnvironment_SetsTerminalIdentity_AndPaneIds()
    {
        var current = new System.Collections.Hashtable { ["PATH"] = "/usr/bin", ["TERM"] = "dumb", ["COLUMNS"] = "80", ["LINES"] = "24", ["Path"] = "kept" };
        var env = ProcessEnvironment.BuildUnixEnvironment(StermPaneEnvironment.For("ws", "s", "p"), current);
        var lookup = ProcessEnvironment.Lookup(env);
        lookup("TERM").Should().Be("xterm-256color");
        lookup("COLORTERM").Should().Be("truecolor");
        lookup("TERM_PROGRAM").Should().Be("ShepherdTerm");
        lookup("STERM_PANE_ID").Should().Be("p");
        lookup("CMUX_PANE_ID").Should().Be("p");
        lookup("STERM_WORKSPACE_ID").Should().Be("ws");
        lookup("PATH").Should().Be("/usr/bin");
        lookup("Path").Should().Be("kept", "names are case-sensitive on Unix");
        lookup("COLUMNS").Should().BeNull("a stale size would override the pty's");
        lookup("LINES").Should().BeNull();
    }

    [Fact]
    public void BuildUnixEnvironment_WithoutOverrides_StillSetsTerm_AndDropsAParentAgentSession()
    {
        var current = new System.Collections.Hashtable { ["CLAUDECODE"] = "1", ["CLAUDE_CODE_ENTRYPOINT"] = "cli", ["NO_COLOR"] = "1", ["HOME"] = "/home/me" };
        var lookup = ProcessEnvironment.Lookup(ProcessEnvironment.BuildUnixEnvironment(null, current));
        lookup("TERM").Should().Be("xterm-256color");
        lookup("CLAUDECODE").Should().BeNull();
        lookup("CLAUDE_CODE_ENTRYPOINT").Should().BeNull();
        lookup("NO_COLOR").Should().BeNull();
        lookup("HOME").Should().Be("/home/me");
    }

    // ── Spawn / launcher ────────────────────────────────────────

    [Fact]
    public void PtySpawner_PreferredMode_LauncherOnlyOnMacOS()
    {
        UnixPtySpawner.PreferredMode(OsKind.MacOS).Should().Be(PtySpawnMode.Launcher);
        UnixPtySpawner.PreferredMode(OsKind.Linux).Should().Be(PtySpawnMode.Direct);
    }

    [Fact]
    public void PtySpawner_FindLauncher_AppHostNextToTheApp()
    {
        const string dir = "/Applications/ShepherdTerm.app/Contents/MacOS";
        UnixPtySpawner.FindLauncher(dir, dir + "/sterm-daemon", OsKind.MacOS, Files(dir + "/sterm"))
            .Should().Equal(dir + "/sterm");
    }

    [Fact]
    public void PtySpawner_FindLauncher_InsideTheBundle_FromAnotherBundleFolder()
    {
        const string resources = "/Applications/ShepherdTerm.app/Contents/Resources";
        UnixPtySpawner.FindLauncher(resources, null, OsKind.MacOS, Files("/Applications/ShepherdTerm.app/Contents/MacOS/sterm"))
            .Should().Equal("/Applications/ShepherdTerm.app/Contents/MacOS/sterm");
    }

    [Fact]
    public void PtySpawner_FindLauncher_DotnetHost_RunsTheDll()
    {
        UnixPtySpawner.FindLauncher("/build/tests", "/usr/share/dotnet/dotnet", OsKind.Linux, Files("/build/tests/sterm.dll"))
            .Should().Equal("/usr/share/dotnet/dotnet", "/build/tests/sterm.dll");
        UnixPtySpawner.FindLauncher("/build/tests", "/build/tests/testhost", OsKind.Linux, Files("/build/tests/sterm.dll"))
            .Should().BeNull("only a dotnet host can run the dll");
    }

    [Fact]
    public void PtySpawner_LauncherArguments()
    {
        UnixPtySpawner.LauncherArguments(["/app/sterm"], "/dev/ttys004", "/Users/me/src", new UnixCommand("/bin/zsh", ["-l"]))
            .Should().Equal("/app/sterm", "pty-exec", "/dev/ttys004", "/Users/me/src", "/bin/zsh", "-l");
    }

    [Fact]
    public void PtySpawner_ChdirThroughShell_PassesValuesAsArguments()
    {
        var argv = UnixPtySpawner.ChdirThroughShell("/tmp/it's here", new UnixCommand("/bin/bash", ["-l"]));
        argv.Should().Equal("/bin/sh", "-c", "cd -- \"$1\" || exit 127; shift; exec \"$@\"", "sh", "/tmp/it's here", "/bin/bash", "-l");
    }

    [Fact]
    public void MacBundleExecutableDirectory()
    {
        UnixPtySpawner.MacBundleExecutableDirectory("/Applications/ShepherdTerm.app/Contents/Resources/")
            .Should().Be("/Applications/ShepherdTerm.app/Contents/MacOS");
        UnixPtySpawner.MacBundleExecutableDirectory("/opt/sterm").Should().BeNull();
    }

    [Fact]
    public void DaemonExecutable_NamesAndCandidates()
    {
        DaemonClient.DaemonExecutableName(OsKind.Windows).Should().Be("sterm-daemon.exe");
        DaemonClient.DaemonExecutableName(OsKind.MacOS).Should().Be("sterm-daemon");
        DaemonClient.InstalledDaemonCandidates("/opt/sterm", OsKind.Linux).Should().Equal("/opt/sterm/sterm-daemon");
        DaemonClient.InstalledDaemonCandidates("/Applications/ShepherdTerm.app/Contents/Resources", OsKind.MacOS).Should().Equal(
            "/Applications/ShepherdTerm.app/Contents/Resources/sterm-daemon",
            "/Applications/ShepherdTerm.app/Contents/MacOS/sterm-daemon");
    }

    // ── sterm locator ───────────────────────────────────────────

    [Fact]
    public void StermExeLocator_MacOS_FindsTheBundledCli()
    {
        const string cli = "/Applications/ShepherdTerm.app/Contents/MacOS/sterm";
        StermExeLocator.Find(OsKind.MacOS, "/Users/me/src/shepherd-term/src/ShepherdTerm.Avalonia/bin/Debug/net10.0",
                Env(("HOME", "/Users/me"), ("PATH", "/usr/bin:/bin")), Files(cli))
            .Should().Be(cli);
        StermExeLocator.ExeNameFor(OsKind.MacOS).Should().Be("sterm");
    }

    [Fact]
    public void StermExeLocator_Linux_UsesColonSeparatedPath()
    {
        StermExeLocator.Find(OsKind.Linux, "/x/bin/Debug/net10.0", Env(("HOME", "/home/me"), ("PATH", "/usr/bin:/opt/tools")), Files("/opt/tools/sterm"))
            .Should().Be("/opt/tools/sterm");
        StermExeLocator.Find(OsKind.Linux, "/x/bin/Debug/net10.0", Env(("HOME", "/home/me")), Files("/home/me/.local/bin/sterm"))
            .Should().Be("/home/me/.local/bin/sterm");
    }

    [Fact]
    public void ClaudeHook_UnixCommand_IsRecognisedAsOurs()
    {
        var command = ClaudeSettingsInstaller.HookCommand("/Applications/ShepherdTerm.app/Contents/MacOS/sterm");
        command.Should().Be("\"/Applications/ShepherdTerm.app/Contents/MacOS/sterm\" hook --agent claude");
        ClaudeSettingsInstaller.IsStermHookCommand(command).Should().BeTrue("Install must replace it, never add a second one");
        ClaudeSettingsInstaller.IsStermHookCommand("\"/usr/local/bin/notsterm-tool\" hooky").Should().BeFalse();
        ClaudeSettingsInstaller.IsStermHookCommand("\"/opt/other/tool\" hook").Should().BeFalse();
    }

    // ── File links ──────────────────────────────────────────────

    private static readonly FileLinkTarget MacFile = new("/Users/me/src/app.ts", 12, 3, true, false);

    [Fact]
    public void FileOpener_MacOS_SystemOpenerIsOpen_ExecutablesAreRevealed()
    {
        var open = FileOpenerCommandBuilder.Build(FileOpenerModes.System, null, MacFile, os: OsKind.MacOS)!;
        open.FileName.Should().Be("/usr/bin/open");
        open.Arguments.Should().Equal("/Users/me/src/app.ts");
        open.UseShellExecute.Should().BeFalse();

        var script = FileOpenerCommandBuilder.Build(FileOpenerModes.System, null, MacFile with { FullPath = "/Users/me/run.command" }, os: OsKind.MacOS)!;
        script.Arguments.Should().Equal("-R", "/Users/me/run.command");

        var dir = FileOpenerCommandBuilder.Build(FileOpenerModes.Auto, null, MacFile with { FullPath = "/Users/me/src", IsDirectory = true }, os: OsKind.MacOS)!;
        dir.FileName.Should().Be("/usr/bin/open");
        dir.Arguments.Should().Equal("/Users/me/src");
    }

    [Fact]
    public void FileOpener_Linux_SystemOpenerIsXdgOpen_ScriptsOpenTheirFolder()
    {
        var target = MacFile with { FullPath = "/home/me/src/app.ts" };
        var open = FileOpenerCommandBuilder.Build(FileOpenerModes.Auto, null, target, _ => null, _ => false, OsKind.Linux)!;
        open.FileName.Should().Be("xdg-open");
        open.Arguments.Should().Equal("/home/me/src/app.ts");

        var script = FileOpenerCommandBuilder.Build(FileOpenerModes.System, null, target with { FullPath = "/home/me/install.sh" }, os: OsKind.Linux)!;
        script.Arguments.Should().Equal("/home/me");
    }

    [Fact]
    public void FileOpener_Unix_EditorOnPath_GetsGotoArguments()
    {
        var cmd = FileOpenerCommandBuilder.Build(FileOpenerModes.VSCode, null, MacFile,
            name => name == "code" ? "/usr/local/bin/code" : null, _ => false, OsKind.MacOS)!;
        cmd.FileName.Should().Be("/usr/local/bin/code");
        cmd.Arguments.Should().Equal("-g", "/Users/me/src/app.ts:12:3");
    }

    // ── Process tables ──────────────────────────────────────────

    [Fact]
    public void ParseProcStat_HandlesSpacesAndParensInComm()
    {
        UnixProcessParsing.ParseProcStat("4242 (bash) S 4100 4242 4242 34817 4300 4194304 1 0 0 0")
            .Should().Be(new ProcessEntry(4242, 4100, "bash"));
        UnixProcessParsing.ParseProcStat("777 (my (odd) name) R 1 777 777 0 -1 4194560")
            .Should().Be(new ProcessEntry(777, 1, "my (odd) name"));
        UnixProcessParsing.ParseProcStat("garbage").Should().BeNull();
    }

    [Fact]
    public void ParsePsTable_MacOSSample()
    {
        const string sample = """
                1     0 /sbin/launchd
              612     1 /System/Applications/Utilities/Terminal.app/Contents/MacOS/Terminal
             9001  8999 -zsh
             9050  9001 /opt/homebrew/Cellar/node/22.1.0/bin/node
             9051  9050 /Applications/Visual Studio Code.app/Contents/MacOS/Electron
            """;
        UnixProcessParsing.ParsePsTable(sample).Should().Equal(
            new ProcessEntry(1, 0, "launchd"),
            new ProcessEntry(612, 1, "Terminal"),
            new ProcessEntry(9001, 8999, "-zsh"),
            new ProcessEntry(9050, 9001, "node"),
            new ProcessEntry(9051, 9050, "Electron"));
    }

    [Fact]
    public void ProcCmdline_RoundTripsThroughTheAgentParser()
    {
        var argv = Encoding.UTF8.GetBytes("node\0/usr/lib/node_modules/@anthropic-ai/claude-code/cli.js\0--resume\00f6b5c1e-1d2a-4c3b-9a8e-7f6d5c4b3a21\0--dangerously-skip-permissions\0fix \"the\" bug\0");
        var commandLine = UnixProcessParsing.CommandLineFromProcCmdline(argv);
        commandLine.Should().Contain("\"fix \\\"the\\\" bug\"");

        var launch = AgentCommandLine.Parse(commandLine)!;
        launch.Agent.Should().Be("claude");
        launch.SessionId.Should().Be("0f6b5c1e-1d2a-4c3b-9a8e-7f6d5c4b3a21");
        launch.LaunchArgs.Should().Contain("--dangerously-skip-permissions");

        UnixProcessParsing.CommandLineFromProcCmdline([]).Should().BeNull("kernel threads have no cmdline");
    }

    [Fact]
    public void JoinArguments_QuotesLikeCommandLineToArgv()
    {
        UnixProcessParsing.JoinArguments(["a", "b c", "", "tail\\", "q\"x"]).Should().Be("a \"b c\" \"\" tail\\ \"q\\\"x\"");
        UnixProcessParsing.JoinArguments(["dir with space\\"]).Should().Be("\"dir with space\\\\\"");
    }

    [Fact]
    public void ShellChildProcesses_ChildNamesFrom_IgnoresHelpers()
    {
        ProcessEntry[] table =
        [
            new(100, 1, "zsh"), new(200, 100, "sterm"), new(201, 100, "claude"), new(300, 200, "x"), new(400, 101, "vim"),
        ];
        var names = ShellChildProcesses.ChildNamesFrom(table, [100, 101, 102]);
        names[100].Should().Equal("claude");
        names[101].Should().Equal("vim");
        names[102].Should().BeEmpty();
    }

    [Fact]
    public void AgentProcessDetector_FindsClaudeUnderAUnixShell()
    {
        ProcessEntry[] table = [new(100, 1, "-zsh"), new(150, 100, "node")];
        var detection = AgentProcessDetector.Detect(100, table,
            pid => pid == 150 ? "node /opt/homebrew/lib/node_modules/@anthropic-ai/claude-code/cli.js --resume 0f6b5c1e-1d2a-4c3b-9a8e-7f6d5c4b3a21" : null);
        detection.State.Should().Be(PaneProcessState.Agent);
        detection.Launch!.SessionId.Should().Be("0f6b5c1e-1d2a-4c3b-9a8e-7f6d5c4b3a21");
    }

    [Fact]
    public void PortScanner_ParsesLsofListeners()
    {
        const string lsof = "p4321\nn*:3000\nn[::1]:5173\np99\nn127.0.0.1:8080\nnlocalhost:bad\n";
        PortScanner.ParseLsofListeners(lsof).Should().Equal((4321, 3000), (4321, 5173), (99, 8080));
    }

    [Fact]
    public void PortScanner_Descendants()
    {
        PortScanner.Descendants(10, [(10, 1), (11, 10), (12, 11), (13, 1), (14, 12)])
            .Should().BeEquivalentTo([10, 11, 12, 14]);
    }

    // ── Secrets / idle / updates ────────────────────────────────

    [Fact]
    public void SecretStore_UnixValues_RoundTrip_AndNeverReadDpapiBlobs()
    {
        var stored = SecretStoreService.EncodeUnixValue("s3cr3t ✓");
        stored.Should().StartWith(SecretStoreService.UnixPlainPrefix);
        SecretStoreService.DecodeUnixValue(stored).Should().Be("s3cr3t ✓");
        SecretStoreService.DecodeUnixValue(Convert.ToBase64String([1, 0, 0, 0, 0xd0, 0x8c])).Should().BeNull("a DPAPI blob is not plain text");
        SecretStoreService.DecodeUnixValue(SecretStoreService.UnixPlainPrefix + "%%%").Should().BeNull();
    }

    [Fact]
    public void UserIdle_IsKnownOnWindowsAndMac_UnknownOnLinux()
    {
        var known = UserIdle.TryGetIdleTime(out var idle);
        idle.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
        if (OperatingSystem.IsLinux())
            known.Should().BeFalse("Linux has no idle API; callers treat it as not idle");
    }

    [Fact]
    public async Task UpdateService_Unsupported_IsANoOp()
    {
        var handler = new UpdateServiceTests.FakeHandler();
        var settings = new ShepherdSettings();
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var service = new UpdateService(new HttpClient(handler), SemVersion.Parse("1.0.0")!, () => settings, () => now)
        {
            IsSupported = false,
        };
        now += TimeSpan.FromDays(1);
        service.IsCheckDue().Should().BeFalse();
        (await service.CheckAsync(manual: true)).Status.Should().Be(UpdateCheckStatus.Unsupported);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void UpdateService_IsSupported_OnlyOnWindowsByDefault()
    {
        var service = new UpdateService(new HttpClient(new UpdateServiceTests.FakeHandler()), SemVersion.Parse("1.0.0")!, () => new ShepherdSettings());
        service.IsSupported.Should().Be(OperatingSystem.IsWindows());
    }
}
