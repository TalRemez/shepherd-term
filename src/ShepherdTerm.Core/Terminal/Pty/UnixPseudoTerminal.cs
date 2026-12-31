using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Platform;

namespace ShepherdTerm.Core.Terminal.Pty;

/// <summary>
/// macOS/Linux pseudo terminal: <c>openpty</c> for the master/slave pair (initial size included),
/// <c>posix_spawn</c> for the shell (never <c>fork</c>: no managed code may run in a forked child of a
/// multi-threaded .NET process), <c>ioctl(TIOCSWINSZ)</c> to resize, a wait thread (<c>waitpid</c>) for
/// the exit, and reads that end with EIO / 0 once every slave descriptor is closed.
/// <para>
/// <b>Controlling terminal.</b> A shell needs the pty as its controlling terminal (job control, Ctrl+C →
/// SIGINT to the foreground job, SIGHUP on close). That takes a new session (<c>setsid</c>) whose leader
/// opens the slave. Linux: <c>posix_spawn</c> with <c>POSIX_SPAWN_SETSID</c> runs <c>setsid()</c> before
/// the file actions, and the file action that opens the slave as fd 0 makes it the controlling terminal
/// (Linux assigns one on open by a session leader without one). macOS: posix_spawn can't guarantee that
/// (XNU only assigns a controlling terminal via <c>TIOCSCTTY</c>, and the order of SETSID vs. file actions
/// isn't documented), so the shell is started through <c>sterm pty-exec</c> (<see cref="UnixPtyExec"/>):
/// a launcher, itself started with posix_spawn and the slave as stdio, that calls setsid, opens the slave,
/// ioctl(TIOCSCTTY), dup2 and execve, so the shell keeps the launcher's pid. Without a launcher next to
/// the app (or on a libc without POSIX_SPAWN_SETSID) the direct spawn is used as a fallback.
/// </para>
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class UnixPseudoTerminal : IPseudoTerminal
{
    private readonly PtyMasterStream _master;
    private readonly int _pid;
    private readonly string _slavePath;
    private readonly Thread _waitThread;
    private volatile bool _exited;
    private int _disposed;

    public int ProcessId => _pid;
    public Stream Output => _master;
    public Stream Input => _master;
    public bool HasExited => _exited;
    public int? ExitCode { get; private set; }
    public event Action? Exited;

    /// <summary>How long a shell gets after SIGHUP on dispose before it is killed.</summary>
    internal static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(2);

    private UnixPseudoTerminal(PtyMasterStream master, int pid, string slavePath)
    {
        _master = master;
        _slavePath = slavePath;
        _pid = pid;
        _waitThread = new Thread(WaitForExit)
        {
            IsBackground = true,
            Name = $"Pty-Wait-{pid}",
        };
        _waitThread.Start();
    }

    public static UnixPseudoTerminal Start(PtyStartInfo info)
    {
        var constants = UnixConstants.Current;
        var envList = ProcessEnvironment.BuildUnixEnvironment(info.Environment);
        var envLookup = ProcessEnvironment.Lookup(envList);
        var command = UnixShellCommand.Resolve(info.CommandLine, HostOs.Current, envLookup, File.Exists,
            HostOs.Current == OsKind.MacOS ? LoginEnvironment.RunProcess : null);
        var cwd = Directory.Exists(info.WorkingDirectory)
            ? info.WorkingDirectory
            : envLookup("HOME") is { Length: > 0 } home && Directory.Exists(home) ? home : "/";

        var size = new UnixNative.WinSize { Cols = ClampSize(info.Columns), Rows = ClampSize(info.Rows) };
        var rc = UnixNative.OpenPty(out var master, out var slave, size);
        if (rc != 0)
            throw new IOException($"openpty failed (errno {-rc}).");

        try
        {
            // Neither end may leak into the child's exec image (the child gets the slave as 0/1/2 only).
            UnixNative.Ioctl(master, constants.FIOCLEX, 0);
            UnixNative.Ioctl(slave, constants.FIOCLEX, 0);
            var slavePath = UnixNative.TtyName(slave)
                ?? throw new IOException("ttyname failed for the pty slave.");

            var pid = UnixPtySpawner.Spawn(command, cwd, envList, slave, slavePath, constants);
            // The child has its own descriptors for the slave now; with ours closed, reads on the master
            // end with EIO once the shell (and everything it started on this terminal) has exited.
            UnixNative.close(slave);
            slave = -1;
            DaemonClient.LogDaemon($"[Pty] Started pid {pid}: {command.Program} ({info.Columns}x{info.Rows}) on {slavePath}");
            return new UnixPseudoTerminal(new PtyMasterStream(master), pid, slavePath);
        }
        catch
        {
            if (slave >= 0)
                UnixNative.close(slave);
            UnixNative.close(master);
            throw;
        }
    }

    private static ushort ClampSize(int value) => (ushort)Math.Clamp(value, 1, ushort.MaxValue);

    public void Resize(int columns, int rows)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var size = new UnixNative.WinSize { Cols = ClampSize(columns), Rows = ClampSize(rows) };
        _master.WithFd(fd =>
        {
            var ws = size;
            unsafe
            {
                // The kernel sends SIGWINCH to the terminal's foreground process group.
                if (UnixNative.Ioctl(fd, UnixConstants.Current.TIOCSWINSZ, (nint)(&ws)) != 0)
                    throw new IOException($"TIOCSWINSZ failed (errno {Marshal.GetLastPInvokeError()}).");
            }
        });
    }

    private unsafe void WaitForExit()
    {
        int status = 0;
        while (true)
        {
            var r = UnixNative.waitpid(_pid, &status, 0);
            if (r == _pid)
            {
                // WIFEXITED: low 7 bits zero; WEXITSTATUS: bits 8–15. Same encoding on Linux and macOS.
                ExitCode = (status & 0x7f) == 0 ? (status >> 8) & 0xff : 128 + (status & 0x7f);
                break;
            }
            if (r == -1 && Marshal.GetLastPInvokeError() == UnixConstants.EIntr)
                continue;
            break; // ECHILD: reaped elsewhere; treat as exited.
        }
        _exited = true;
        try { Exited?.Invoke(); }
        catch (Exception ex) { Debug.WriteLine($"[Pty] Exited handler failed: {ex.Message}"); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (!_exited)
        {
            // Like closing a terminal window: SIGHUP to the shell's process group (it leads its own
            // session, so pgid = pid) and the shell; whatever ignores it is killed after a grace period.
            UnixNative.kill(-_pid, UnixConstants.SigHup);
            UnixNative.kill(_pid, UnixConstants.SigHup);
            var pid = _pid;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (_waitThread.Join(KillGrace))
                    return;
                UnixNative.kill(-pid, UnixConstants.SigKill);
                UnixNative.kill(pid, UnixConstants.SigKill);
            });
        }
        if (OperatingSystem.IsMacOS())
            Revoke(_slavePath);
        _master.Dispose();
    }

    /// <summary>
    /// macOS: revoke(2) the slave, the BSD way to hang up a terminal: every descriptor still open on it
    /// (background jobs that ignore SIGHUP) becomes invalid, so the master's blocking read returns even
    /// when poll(2) can't be used on the device (<see cref="PtyMasterStream"/>).
    /// </summary>
    private static unsafe void Revoke(string slavePath)
    {
        var path = UnixNative.Utf8(slavePath);
        try
        {
            UnixNative.revoke(path);
        }
        catch (EntryPointNotFoundException)
        {
        }
        finally
        {
            Marshal.FreeHGlobal((nint)path);
        }
    }
}

/// <summary>
/// The pty master as a read/write <see cref="Stream"/>. Reads poll with a timeout so a dispose ends a
/// blocked read within ~250 ms; the descriptor is ref-counted (<see cref="SafeHandle"/>) so it is closed
/// only once no read/write is using it (a closed number could otherwise be reused by another open).
/// EIO / POLLHUP (no slave left) and EOF read as 0, like a closed ConPTY pipe.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class PtyMasterStream : Stream
{
    private readonly FdHandle _handle;
    private volatile bool _pollUnsupported;

    private sealed class FdHandle : SafeHandle
    {
        public FdHandle(int fd) : base(-1, ownsHandle: true) => SetHandle(fd);
        public override bool IsInvalid => handle == -1;
        protected override bool ReleaseHandle() => UnixNative.close((int)handle) == 0;
    }

    public PtyMasterStream(int fd) => _handle = new FdHandle(fd);

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    internal void WithFd(Action<int> action)
    {
        bool added = false;
        try
        {
            _handle.DangerousAddRef(ref added);
            action((int)_handle.DangerousGetHandle());
        }
        finally
        {
            if (added)
                _handle.DangerousRelease();
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override unsafe int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0)
            return 0;
        bool added = false;
        try
        {
            try
            {
                _handle.DangerousAddRef(ref added);
            }
            catch (ObjectDisposedException)
            {
                return 0;
            }
            var fd = (int)_handle.DangerousGetHandle();
            while (!_handle.IsClosed)
            {
                if (!_pollUnsupported)
                {
                    var pfd = new UnixNative.PollFd { Fd = fd, Events = UnixConstants.PollIn };
                    var ready = UnixNative.poll(&pfd, 1, 250);
                    if (ready == 0)
                        continue; // timeout: check for dispose
                    if (ready < 0)
                    {
                        if (Marshal.GetLastPInvokeError() == UnixConstants.EIntr)
                            continue;
                        throw new IOException($"poll on the pty failed (errno {Marshal.GetLastPInvokeError()}).");
                    }
                    // The descriptor is ref-counted open, so POLLNVAL means poll(2) doesn't support the
                    // device (older macOS): read blocking from now on; dispose revokes the slave instead.
                    if ((pfd.REvents & UnixConstants.PollNval) != 0)
                        _pollUnsupported = true;
                    else if ((pfd.REvents & UnixConstants.PollIn) == 0)
                        return 0; // POLLHUP / POLLERR without data: the terminal is gone
                }

                nint n;
                fixed (byte* p = buffer)
                    n = UnixNative.read(fd, p, buffer.Length);
                if (n > 0)
                    return (int)n;
                if (n == 0)
                    return 0;
                var errno = Marshal.GetLastPInvokeError();
                if (errno == UnixConstants.EIntr || errno == UnixConstants.Current.EAgain)
                    continue;
                if (errno == UnixConstants.EIo)
                    return 0; // Linux: every slave descriptor closed
                throw new IOException($"read from the pty failed (errno {errno}).");
            }
            return 0;
        }
        finally
        {
            if (added)
                _handle.DangerousRelease();
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override unsafe void Write(ReadOnlySpan<byte> buffer)
    {
        bool added = false;
        try
        {
            try
            {
                _handle.DangerousAddRef(ref added);
            }
            catch (ObjectDisposedException)
            {
                throw new IOException("The pseudo terminal is closed.");
            }
            var fd = (int)_handle.DangerousGetHandle();
            fixed (byte* start = buffer)
            {
                var p = start;
                var left = buffer.Length;
                while (left > 0)
                {
                    var n = UnixNative.write(fd, p, left);
                    if (n < 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        if (errno == UnixConstants.EIntr)
                            continue;
                        if (errno == UnixConstants.Current.EAgain)
                        {
                            Thread.Sleep(1);
                            continue;
                        }
                        throw new IOException($"write to the pty failed (errno {errno}).");
                    }
                    p += n;
                    left -= (int)n;
                }
            }
        }
        finally
        {
            if (added)
                _handle.DangerousRelease();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _handle.Dispose();
        base.Dispose(disposing);
    }
}
