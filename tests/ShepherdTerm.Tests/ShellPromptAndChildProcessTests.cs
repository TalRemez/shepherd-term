using System.Text;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>Shell prompt signals counted by <see cref="TerminalSession.PromptCount"/>.</summary>
public class TerminalSessionPromptCountTests
{
    private static long Count(string output)
    {
        using var session = new TerminalSession("p", 80, 24);
        session.FeedOutput(Encoding.UTF8.GetBytes(output));
        return session.PromptCount;
    }

    [Theory]
    [InlineData("\u001b]133;A\u0007", 1)]
    [InlineData("\u001b]133;A\u001b\\", 1)]
    [InlineData("\u001b]633;A\u0007", 1)]
    [InlineData("\u001b]9;12\u0007", 1)]
    [InlineData("\u001b]9;9;\"C:\\Users\\x\"\u0007", 1)]
    [InlineData("\u001b]133;D;0\u0007\u001b]133;A\u0007$ \u001b]133;B\u0007", 1)]
    [InlineData("\u001b]133;B\u0007\u001b]133;C\u0007\u001b]133;D;0\u0007", 0)]
    [InlineData("\u001b]7;file://host/C:/x\u0007", 0)]
    [InlineData("\u001b]0;pwsh in user\u0007plain output\r\n", 0)]
    public void PromptSignals_AreCounted(string output, long expected) =>
        Count(output).Should().Be(expected);

    [Fact]
    public void OhMyPoshShellIntegration_TwoPrompts_CountsBoth()
    {
        // As captured from oh-my-posh 31.4 with "shell_integration": true and "pwd": "osc99".
        var prompt = "\u001b]133;D;0\u0007\u001b]133;A\u0007 user ~ \r\n> \u001b]133;B\u0007\u001b]9;9;C:\\Users\\user\u0007";
        Count(prompt + "\u001b]133;C;cmdline_url=cd\u0007" + prompt).Should().Be(4);
    }

    [Fact]
    public void Osc133_StillRaisesShellPromptMarker()
    {
        using var session = new TerminalSession("p", 80, 24);
        var markers = new List<char>();
        session.ShellPromptMarker += (m, _) => markers.Add(m);
        session.FeedOutput(Encoding.UTF8.GetBytes("\u001b]133;A\u0007\u001b]633;B\u0007\u001b]633;P;Cwd=C:\\\u0007"));
        markers.Should().Equal('A', 'B');
    }
}

/// <summary><see cref="ShellChildProcesses"/> against real processes.</summary>
public class ShellChildProcessesTests
{
    [Fact]
    public void ProcessWithRunningChild_ListsIt()
    {
        // Windows: Toolhelp snapshot; macOS/Linux: the process table (ps / /proc).
        var (exe, args, name) = OperatingSystem.IsWindows()
            ? ("cmd.exe", "/c ping -n 10 127.0.0.1 >nul", "cmd.exe")
            : ("/bin/sleep", "10", "sleep");
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        try
        {
            var names = ShellChildProcesses.ChildNames([Environment.ProcessId]);
            names.Should().NotBeNull();
            names![Environment.ProcessId].Should().Contain(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void InvalidPid_IsSkipped() => ShellChildProcesses.ChildNames([0]).Should().BeEmpty();
}
