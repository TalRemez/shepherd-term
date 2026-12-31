using System.Collections;
using System.Text;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>STERM_PANE_ID / STERM_SURFACE_ID / STERM_WORKSPACE_ID in every shell Shepherd Term starts.</summary>
public class PaneEnvironmentTests
{
    private static Hashtable Inherited() => new()
    {
        ["Path"] = @"C:\Windows\system32",
        ["USERPROFILE"] = @"C:\Users\me",
        ["STERM_PANE_ID"] = "stale-from-parent",
        ["ComSpec"] = @"C:\Windows\system32\cmd.exe",
    };

    [Fact]
    public void For_SetsAllThreeIds()
    {
        StermPaneEnvironment.For("ws", "surface", "pane").Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["STERM_WORKSPACE_ID"] = "ws",
            ["STERM_SURFACE_ID"] = "surface",
            ["STERM_PANE_ID"] = "pane",
            // The cmux-era names too, for one release (hooks and scripts written for cmux).
            ["CMUX_WORKSPACE_ID"] = "ws",
            ["CMUX_SURFACE_ID"] = "surface",
            ["CMUX_PANE_ID"] = "pane",
            ["COLORTERM"] = "truecolor",
            ["TERM"] = "xterm-256color",
            ["TERM_PROGRAM"] = "ShepherdTerm",
        });
    }

    [Fact]
    public void For_AdvertisesFullColor_SoClisDontFallBackToFewColors()
    {
        var env = StermPaneEnvironment.For(null, null, null);
        env["COLORTERM"].Should().Be("truecolor");
        env["TERM"].Should().Be("xterm-256color");
        env["TERM_PROGRAM"].Should().Be("ShepherdTerm");
        env.Should().NotContainKey("STERM_PANE_ID", "empty ids are left out");
    }

    [Fact]
    public void Block_ContainsPaneIdsAndInheritedVariables_RoundTrip()
    {
        var block = ProcessEnvironment.BuildBlock(StermPaneEnvironment.For("ws-1", "surface-1", "pane-1"), Inherited());
        var parsed = ProcessEnvironment.ParseBlock(block);

        parsed["STERM_PANE_ID"].Should().Be("pane-1", "the pane's own id replaces one inherited from Shepherd Term's parent");
        parsed["STERM_SURFACE_ID"].Should().Be("surface-1");
        parsed["STERM_WORKSPACE_ID"].Should().Be("ws-1");
        parsed["Path"].Should().Be(@"C:\Windows\system32");
        parsed["USERPROFILE"].Should().Be(@"C:\Users\me");
        parsed["COLORTERM"].Should().Be("truecolor");
        parsed.Should().HaveCount(6 + 3 + StermPaneEnvironment.TerminalIdentity.Count, "3 ids, their 3 legacy CMUX_* copies, Path, USERPROFILE, ComSpec");
    }

    [Fact]
    public void Block_IsSortedCaseInsensitively_AndDoubleNulTerminated()
    {
        var block = ProcessEnvironment.BuildBlock(StermPaneEnvironment.For("w", "s", "p"), Inherited());
        block.Should().EndWith("\0\0");
        var names = block.TrimEnd('\0').Split('\0').Select(e => e[..e.IndexOf('=')]).ToList();
        names.Should().BeInAscendingOrder(StringComparer.OrdinalIgnoreCase);
        names.Should().OnlyHaveUniqueItems(n => n.ToUpperInvariant());
    }

    [Fact]
    public void Block_OverrideReplacesInheritedName_RegardlessOfCase()
    {
        var block = ProcessEnvironment.BuildBlock(new Dictionary<string, string> { ["sterm_pane_id"] = "new" }, Inherited());
        var parsed = ProcessEnvironment.ParseBlock(block);
        parsed["STERM_PANE_ID"].Should().Be("new");
        block.Split('\0').Count(e => e.StartsWith("STERM_PANE_ID=", StringComparison.OrdinalIgnoreCase)).Should().Be(1);
    }

    [Fact]
    public void Block_SkipsInvalidNames_AndStripsNulFromValues()
    {
        var block = ProcessEnvironment.BuildBlock(new Dictionary<string, string>
        {
            ["A=B"] = "x",
            [""] = "y",
            ["OK"] = "va\0lue",
        }, new Hashtable());
        ProcessEnvironment.ParseBlock(block).Should().BeEquivalentTo(new Dictionary<string, string> { ["OK"] = "value" });
    }

    [Fact]
    public void Block_DefaultInheritsCurrentProcessEnvironment()
    {
        var parsed = ProcessEnvironment.ParseBlock(ProcessEnvironment.BuildBlock(StermPaneEnvironment.For("w", "s", "p")));
        parsed.Should().ContainKey("PATH");
        parsed["STERM_PANE_ID"].Should().Be("p");
    }

    [Fact]
    public void ParseBlock_KeepsHiddenDriveVariables()
    {
        ProcessEnvironment.ParseBlock("=C:=C:\\dir\0X=1\0\0").Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["=C:"] = "C:\\dir",
            ["X"] = "1",
        });
    }

    [Fact]
    [Trait("Category", "Live")]
    [Trait("OS", "Windows")]
    public void LiveShell_SeesPaneIds()
    {
        // Spawns a real process under ConPTY; opt in with STERM_LIVE_TESTS=1.
        if (Environment.GetEnvironmentVariable("STERM_LIVE_TESTS") != "1" || !OperatingSystem.IsWindows())
            return;

        using var session = new TerminalSession("live-env", 120, 30);
        session.Start("cmd.exe /c echo [%STERM_PANE_ID%][%STERM_SURFACE_ID%][%STERM_WORKSPACE_ID%]",
            environment: StermPaneEnvironment.For("ws-live", "surface-live", "pane-live"));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        string screen = "";
        while (DateTime.UtcNow < deadline)
        {
            lock (session.SyncRoot)
                screen = string.Join("\n", Enumerable.Range(0, session.Buffer.Rows).Select(r => session.Buffer.GetLineText(r)));
            if (screen.Contains("[pane-live][surface-live][ws-live]"))
                break;
            Thread.Sleep(50);
        }
        screen.Should().Contain("[pane-live][surface-live][ws-live]");
    }
}

/// <summary>The daemon create-session request carries the pane environment to the daemon's shell.</summary>
[Collection("DaemonIpc")]
public class DaemonPaneEnvironmentTests
{
    [Fact]
    public async Task CreateSession_PassesEnvironmentToHost()
    {
        using var d = new InProcDaemon();
        var client = d.Connect();
        var env = StermPaneEnvironment.For("ws-1", "surface-1", "pane-1");

        (await client.CreateSessionAsync("pane-1", 80, 24, environment: env)).Should().NotBeNull();

        d.Host.CreateEnvironments.Should().ContainSingle();
        d.Host.CreateEnvironments.Single().Env.Should().BeEquivalentTo(env);
    }

    [Fact]
    public async Task CreateSession_WithoutEnvironment_SendsNone()
    {
        using var d = new InProcDaemon();
        var client = d.Connect();
        await client.CreateSessionAsync("p", 80, 24);
        d.Host.CreateEnvironments.Single().Env.Should().BeNull();
    }

    [Fact]
    public void Request_SerializesEnvironment_OnlyWhenSet()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new ShepherdTerm.Core.IPC.DaemonRequest { Type = "x" });
        json.Should().NotContain("Environment");
        var withEnv = System.Text.Json.JsonSerializer.Serialize(new ShepherdTerm.Core.IPC.DaemonRequest
        {
            Type = "x",
            Environment = new Dictionary<string, string> { ["STERM_PANE_ID"] = "p" },
        });
        System.Text.Json.JsonSerializer.Deserialize<ShepherdTerm.Core.IPC.DaemonRequest>(withEnv)!.Environment!["STERM_PANE_ID"].Should().Be("p");
        Encoding.UTF8.GetByteCount(withEnv).Should().BeGreaterThan(0);
    }
}

/// <summary><c>sterm ask</c> / <c>--options</c> parsing and pane-id pickup from the environment.</summary>
public class CliAskArgsTests
{
    private static readonly Dictionary<string, string?> PaneEnv = new()
    {
        ["STERM_PANE_ID"] = "pane-1",
        ["STERM_SURFACE_ID"] = "surface-1",
        ["STERM_WORKSPACE_ID"] = "ws-1",
    };

    [Fact]
    public void Ask_SetsAskFlag_OldOptionsAreIgnored()
    {
        // --options / --menu were answer hints in older versions; scripts may still pass them.
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--title", "Claude", "--body", "Proceed?", "--options", "Yes,Yes don't ask again,No"], ask: true, _ => null);
        args.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["title"] = "Claude",
            ["body"] = "Proceed?",
            ["ask"] = "true",
        });
    }

    [Fact]
    public void Notify_AcceptsOptions_ButIsNotAnAsk()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--title", "T", "--options=a,b"], ask: false, _ => null);
        args.Should().NotContainKey("options");
        args.Should().NotContainKey("ask");
    }

    [Fact]
    public void PaneIds_ArePickedUpFromEnvironment()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--title", "T"], ask: false, n => PaneEnv.GetValueOrDefault(n));
        args["paneId"].Should().Be("pane-1");
        args["surfaceId"].Should().Be("surface-1");
        args["workspaceId"].Should().Be("ws-1");
    }

    [Fact]
    public void OutsideShepherdTerm_NoPaneIds()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["T", "B"], ask: true, _ => "  ");
        args.Should().NotContainKeys("paneId", "surfaceId", "workspaceId");
        args["title"].Should().Be("T");
        args["body"].Should().Be("B");
    }

    [Fact]
    public void Ask_DefaultTitle_IsQuestion()
    {
        ShepherdTerm.Cli.Program.BuildNotifyArgs(["--body", "x"], ask: true, _ => null)["title"].Should().Be("Question");
        ShepherdTerm.Cli.Program.BuildNotifyArgs(["--body", "x"], ask: false, _ => null)["title"].Should().Be("Terminal");
    }

    [Fact]
    public void OptionsFlagWithoutValue_IsIgnored()
    {
        ShepherdTerm.Cli.Program.BuildNotifyArgs(["--options"], ask: true, _ => null).Should().NotContainKey("options");
    }

    [Fact]
    public void Ask_OldMenuIsIgnored()
    {
        var args = ShepherdTerm.Cli.Program.BuildNotifyArgs(["--body", "Proceed?", "--menu", "Yes,Yes always,No"], ask: true, _ => null);
        args.Should().NotContainKey("menu");
        args["body"].Should().Be("Proceed?");
    }

    [Fact]
    public void MenuFlagWithoutValue_IsIgnored()
    {
        ShepherdTerm.Cli.Program.BuildNotifyArgs(["--menu"], ask: true, _ => null).Should().NotContainKey("menu");
    }
}

public class ParentAgentSessionEnvironmentTests
{
    private static System.Collections.Hashtable Env(params (string Name, string Value)[] vars)
    {
        var h = new System.Collections.Hashtable(StringComparer.OrdinalIgnoreCase);
        foreach (var (n, v) in vars) h[n] = v;
        return h;
    }

    [Fact]
    public void LaunchedFromClaudeCode_StripsSessionVariablesAndInheritedNoColor()
    {
        var merged = ProcessEnvironment.Merge(Env(
            ("CLAUDECODE", "1"), ("CLAUDE_CODE_CHILD_SESSION", "1"), ("CLAUDE_CODE_MESSAGING_TOKEN", "secret"),
            ("CLAUDE_PID", "123"), ("NO_COLOR", "1"), ("Path", @"C:\Windows"), ("CLAUDE_CONFIG_DIR", @"C:\cfg")), null);

        merged.Keys.Should().NotContain(["CLAUDECODE", "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_CODE_MESSAGING_TOKEN", "CLAUDE_PID", "NO_COLOR"]);
        merged["Path"].Should().Be(@"C:\Windows");
        merged["CLAUDE_CONFIG_DIR"].Should().Be(@"C:\cfg", "user configuration for Claude is not session state");
    }

    [Fact]
    public void UsersOwnNoColor_IsKept_WhenNotLaunchedFromAnAgentSession()
    {
        var merged = ProcessEnvironment.Merge(Env(("NO_COLOR", "1"), ("Path", @"C:\Windows")), null);
        merged["NO_COLOR"].Should().Be("1");
    }

    [Fact]
    public void PaneOverrides_StillApply_AfterStripping()
    {
        var merged = ProcessEnvironment.Merge(Env(("CLAUDECODE", "1"), ("NO_COLOR", "1")), StermPaneEnvironment.For("w", "s", "p"));
        merged["COLORTERM"].Should().Be("truecolor");
        merged["STERM_PANE_ID"].Should().Be("p");
        merged.Should().NotContainKey("NO_COLOR");
    }
}
