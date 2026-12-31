using System.Text;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.Core.Terminal.Pty;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// The macOS/Linux pseudo terminal with real processes (<c>/bin/sh</c>). Unix only: on Windows each
/// test returns at once (ConPTY is covered by the Live tests there).
/// </summary>
[Trait("OS", "Unix")]
[Collection("RealTimeTimers")]
public class UnixPtyTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private sealed class OutputCollector : IDisposable
    {
        private readonly StringBuilder _text = new();
        private readonly Thread _thread;
        private readonly Stream _stream;

        public OutputCollector(Stream stream)
        {
            _stream = stream;
            _thread = new Thread(() =>
            {
                var buffer = new byte[4096];
                try
                {
                    int n;
                    while ((n = _stream.Read(buffer, 0, buffer.Length)) > 0)
                        lock (_text) _text.Append(Encoding.UTF8.GetString(buffer, 0, n));
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }) { IsBackground = true };
            _thread.Start();
        }

        public string Text { get { lock (_text) return _text.ToString(); } }

        public bool WaitFor(string needle) => SpinWait.SpinUntil(() => Text.Contains(needle, StringComparison.Ordinal), Timeout);

        public bool WaitForEnd() => _thread.Join(Timeout);

        public void Dispose() { }
    }

    private static PtyStartInfo Sh(string script, int cols = 100, int rows = 30, IReadOnlyDictionary<string, string>? env = null, string? cwd = null) => new()
    {
        Columns = cols,
        Rows = rows,
        // Split with POSIX quoting: the script is one argument of /bin/sh -c.
        CommandLine = "/bin/sh -c '" + script.Replace("'", "'\\''", StringComparison.Ordinal) + "'",
        WorkingDirectory = cwd ?? Path.GetTempPath(),
        Environment = env,
    };

    [Fact]
    public void Shell_SeesTheSize_AndResizeReachesIt()
    {
        if (OperatingSystem.IsWindows()) return;

        using var pty = PseudoTerminal.Start(Sh("printf hello; stty size; read line; stty size; sleep 0.2"));
        using var output = new OutputCollector(pty.Output);
        pty.ProcessId.Should().BeGreaterThan(0);

        output.WaitFor("hello").Should().BeTrue(output.Text);
        output.WaitFor("30 100").Should().BeTrue(output.Text);

        pty.Resize(120, 40);
        pty.Input.Write("\n"u8);
        pty.Input.Flush();
        output.WaitFor("40 120").Should().BeTrue(output.Text);

        output.WaitForEnd().Should().BeTrue("the read ends (EIO / 0) once the shell exited");
        SpinWait.SpinUntil(() => pty.HasExited, Timeout).Should().BeTrue();
    }

    [Fact]
    public void Shell_HasThePtyAsControllingTerminal()
    {
        if (OperatingSystem.IsWindows()) return;

        // /dev/tty opens only for a process with a controlling terminal: job control and Ctrl+C need it.
        using var pty = PseudoTerminal.Start(Sh("if exec 3</dev/tty; then echo CTTY-OK; else echo CTTY-MISSING; fi; [ \"$(ps -o pgid= -p $$ | tr -d \" \")\" = \"$$\" ] && echo PGID-OK"));
        using var output = new OutputCollector(pty.Output);
        output.WaitForEnd().Should().BeTrue();
        output.Text.Should().Contain("CTTY-OK").And.Contain("PGID-OK", "the shell leads its own session and process group");
    }

    [Fact]
    public void LauncherMode_GivesTheSameControllingTerminal_AndKeepsThePid()
    {
        if (OperatingSystem.IsWindows()) return;

        // The macOS path (sterm pty-exec: setsid + TIOCSCTTY + execve), exercised on any Unix.
        UnixPtySpawner.FindLauncher(AppContext.BaseDirectory, Environment.ProcessPath, ShepherdTerm.Core.Platform.HostOs.Current, File.Exists)
            .Should().NotBeNull("the test output folder holds the sterm app host / sterm.dll");
        UnixPtySpawner.ForcedMode = PtySpawnMode.Launcher;
        try
        {
            using var pty = PseudoTerminal.Start(Sh("if exec 3</dev/tty; then echo CTTY-OK; fi; echo \"PID=$$\"; stty size; trap 'echo GOT-INT; exit 3' INT; echo READY; while :; do sleep 0.1; done", cols: 90, rows: 25));
            using var output = new OutputCollector(pty.Output);
            output.WaitFor("READY").Should().BeTrue(output.Text);
            output.Text.Should().Contain("CTTY-OK").And.Contain($"PID={pty.ProcessId}", "execve keeps the launcher's pid").And.Contain("25 90");
            pty.Input.Write([0x03]);
            output.WaitFor("GOT-INT").Should().BeTrue(output.Text);
        }
        finally
        {
            UnixPtySpawner.ForcedMode = null;
        }
    }

    [Fact]
    public void CtrlC_InterruptsTheForegroundJob()
    {
        if (OperatingSystem.IsWindows()) return;

        using var pty = PseudoTerminal.Start(Sh("trap 'echo GOT-INT; exit 3' INT; echo READY; while :; do sleep 0.1; done"));
        using var output = new OutputCollector(pty.Output);
        output.WaitFor("READY").Should().BeTrue(output.Text);
        pty.Input.Write([0x03]); // the line discipline turns ^C into SIGINT for the foreground group
        output.WaitFor("GOT-INT").Should().BeTrue(output.Text);
    }

    [Fact]
    public void Environment_HasTerminalIdentity_AndPaneIds()
    {
        if (OperatingSystem.IsWindows()) return;

        var cwd = Directory.CreateTempSubdirectory("sterm-pty-cwd-").FullName;
        try
        {
            using var pty = PseudoTerminal.Start(Sh("echo \"[$TERM][$COLORTERM][$STERM_PANE_ID][$CMUX_PANE_ID]\"; pwd",
                env: StermPaneEnvironment.For("ws-u", "s-u", "pane-u"), cwd: cwd));
            using var output = new OutputCollector(pty.Output);
            output.WaitForEnd().Should().BeTrue();
            output.Text.Should().Contain("[xterm-256color][truecolor][pane-u][pane-u]");
            output.Text.Should().Contain(Path.GetFileName(cwd), "the shell starts in the pane's folder");
        }
        finally
        {
            Directory.Delete(cwd, recursive: true);
        }
    }

    [Fact]
    public void Exit_RaisesExited_AndDisposeIsSafe()
    {
        if (OperatingSystem.IsWindows()) return;

        using var pty = PseudoTerminal.Start(Sh("exit 0"));
        var exited = new ManualResetEventSlim();
        pty.Exited += exited.Set;
        using var output = new OutputCollector(pty.Output);
        (exited.Wait(Timeout) || pty.HasExited).Should().BeTrue();
        pty.Dispose();
        pty.Dispose();
    }

    [Fact]
    public void Dispose_HangsUpALongRunningShell()
    {
        if (OperatingSystem.IsWindows()) return;

        var pty = PseudoTerminal.Start(Sh("echo UP; sleep 60"));
        var output = new OutputCollector(pty.Output);
        output.WaitFor("UP").Should().BeTrue(output.Text);
        var pid = pty.ProcessId;
        pty.Dispose();
        output.WaitForEnd().Should().BeTrue("dispose ends a blocked read");
        SpinWait.SpinUntil(() => !ProcessAlive(pid), Timeout).Should().BeTrue("SIGHUP (then SIGKILL) ends the shell");
    }

    private static bool ProcessAlive(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Daemon_RunsAUnixShell_AndStreamsItOverTheSocket()
    {
        if (OperatingSystem.IsWindows()) return;

        // App ⇄ daemon over the Unix socket PipeEndpoint picks, with a real shell in the daemon's pty.
        var pipe = DaemonTestUtil.NewPipeName();
        using var mgr = new ShepherdTerm.Daemon.DaemonSessionManager();
        using var server = new ShepherdTerm.Daemon.DaemonPipeServer(mgr, pipe);
        server.Start();
        using var client = DaemonTestUtil.NewClient(pipe);
        client.TryConnect(5000).Should().BeTrue();
        ShepherdTerm.Core.IPC.PipeEndpoint.Exists(pipe).Should().BeTrue();

        var output = new StringBuilder();
        client.RawOutputReceived += (_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); };
        var info = await client.CreateSessionAsync("unix", 100, 30, command: "/bin/sh -c 'echo sterm-daemon-unix; stty size; read x; stty size'");
        info.Should().NotBeNull();
        info!.ProcessId.Should().BeGreaterThan(0);
        SpinWait.SpinUntil(() => { lock (output) return output.ToString().Contains("30 100"); }, Timeout).Should().BeTrue(output.ToString());

        await client.ResizeAsync("unix", 110, 35);
        await client.WriteAsync("unix", "\n");
        SpinWait.SpinUntil(() => { lock (output) return output.ToString().Contains("35 110"); }, Timeout).Should().BeTrue(output.ToString());
        output.ToString().Should().Contain("sterm-daemon-unix");
        await client.CloseSessionAsync("unix");
    }

    [Fact]
    public void TerminalSession_RunsAUnixShell_ThroughThePty()
    {
        if (OperatingSystem.IsWindows()) return;

        using var session = new TerminalSession("unix-pty", 100, 30);
        var raw = new StringBuilder();
        var exited = new ManualResetEventSlim();
        session.RawOutputReceived += chunk => { lock (raw) raw.Append(Encoding.UTF8.GetString(chunk)); };
        session.ProcessExited += exited.Set;
        session.Start("/bin/sh -c 'printf \"sterm-unix-ok\\n\"; stty size; sleep 0.3'", Path.GetTempPath());

        session.ShellProcessId.Should().BeGreaterThan(0);
        SpinWait.SpinUntil(() =>
        {
            lock (session.SyncRoot)
                return Enumerable.Range(0, session.Buffer.Rows).Any(r => session.Buffer.GetLineText(r).Contains("30 100"));
        }, Timeout).Should().BeTrue(raw.ToString());
        lock (session.SyncRoot)
            Enumerable.Range(0, session.Buffer.Rows).Select(r => session.Buffer.GetLineText(r)).Should().Contain(l => l.Contains("sterm-unix-ok"));
        exited.Wait(Timeout).Should().BeTrue();
    }
}
