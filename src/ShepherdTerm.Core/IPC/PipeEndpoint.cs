using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ShepherdTerm.Core.Platform;

namespace ShepherdTerm.Core.IPC;

/// <summary>
/// The one place that maps a logical pipe name (<c>sterm</c>, <c>sterm-daemon-demo</c>, a test's random
/// name) to what <see cref="NamedPipeServerStream"/> / <see cref="NamedPipeClientStream"/> get, and that
/// answers "does the pipe exist". Every server and client (app, daemon, CLI, DaemonClient) goes through it.
/// <para>
/// Windows: the name is used as is (<c>\\.\pipe\&lt;name&gt;</c>), unchanged from before.
/// </para>
/// <para>
/// macOS/Linux: .NET maps a pipe name to a Unix domain socket <c>$TMPDIR/CoreFxPipe_&lt;name&gt;</c>.
/// A socket path must fit <c>sockaddr_un.sun_path</c> (104 bytes on macOS, 108 on Linux, including the
/// terminating NUL), and macOS's per-user <c>$TMPDIR</c> (<c>/var/folders/xx/…/T/</c>) is long enough that
/// <c>sterm-daemon-&lt;instance&gt;</c> or a test's random name overflows it. Then the name becomes a short
/// absolute path (.NET takes a rooted pipe name as the socket path): <c>/tmp/sterm-&lt;uid&gt;-&lt;name&gt;</c>,
/// or <c>/tmp/sterm-&lt;uid&gt;-&lt;hash&gt;</c> when even that is too long. Servers and clients compute the
/// same path from the same name. Unix sockets are opened with <see cref="PipeOptions.CurrentUserOnly"/>
/// (the peer's uid is checked on both ends), which also guards the shared <c>/tmp</c> fallback.
/// </para>
/// </summary>
public static class PipeEndpoint
{
    /// <summary>The prefix .NET puts in front of a pipe name under <see cref="Path.GetTempPath"/> on Unix.</summary>
    public const string DotNetUnixPrefix = "CoreFxPipe_";

    /// <summary>The fallback folder for socket paths that don't fit under <c>$TMPDIR</c>.</summary>
    public const string ShortSocketDirectory = "/tmp";

    /// <summary><c>sizeof(sockaddr_un.sun_path)</c>: 104 on macOS (and the BSDs), 108 on Linux.</summary>
    public static int MaxSocketPathBytes(OsKind os) => os == OsKind.MacOS ? 104 : 108;

    /// <summary>True when <paramref name="socketPath"/> plus its NUL terminator fits <c>sun_path</c>.</summary>
    public static bool FitsSocketPath(string socketPath, OsKind os) =>
        Encoding.UTF8.GetByteCount(socketPath) + 1 <= MaxSocketPathBytes(os);

    /// <summary>The name to pass to the pipe stream constructors in this process.</summary>
    public static string StreamName(string pipeName) =>
        OperatingSystem.IsWindows() ? pipeName : StreamNameFor(pipeName, HostOs.Current, Path.GetTempPath(), UnixUserId());

    /// <summary>
    /// Pure form of <see cref="StreamName"/>: <paramref name="pipeName"/> unchanged on Windows, when it is
    /// already an absolute path, or when <c>&lt;tempPath&gt;/CoreFxPipe_&lt;name&gt;</c> fits; else the short
    /// <c>/tmp</c> path described on the class.
    /// </summary>
    public static string StreamNameFor(string pipeName, OsKind os, string tempPath, string userId)
    {
        if (os == OsKind.Windows || pipeName.StartsWith('/'))
            return pipeName;
        if (FitsSocketPath(DefaultSocketPath(pipeName, os, tempPath), os))
            return pipeName;
        var shortPath = $"{ShortSocketDirectory}/sterm-{userId}-{pipeName}";
        if (FitsSocketPath(shortPath, os))
            return shortPath;
        return $"{ShortSocketDirectory}/sterm-{userId}-{Hash(pipeName)}";
    }

    /// <summary>The socket file of <paramref name="pipeName"/> on Unix (what .NET binds to); null on Windows.</summary>
    public static string? SocketPath(string pipeName) =>
        OperatingSystem.IsWindows() ? null : SocketPathFor(pipeName, HostOs.Current, Path.GetTempPath(), UnixUserId());

    /// <summary>Pure form of <see cref="SocketPath"/>.</summary>
    public static string? SocketPathFor(string pipeName, OsKind os, string tempPath, string userId)
    {
        if (os == OsKind.Windows)
            return null;
        var name = StreamNameFor(pipeName, os, tempPath, userId);
        return name.StartsWith('/') ? name : DefaultSocketPath(name, os, tempPath);
    }

    private static string DefaultSocketPath(string pipeName, OsKind os, string tempPath) =>
        HostOs.Join(os, tempPath, DotNetUnixPrefix + pipeName);

    private static string Hash(string pipeName) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(pipeName)))[..16];

    /// <summary>For log lines: <c>\\.\pipe\name</c> on Windows, the socket path elsewhere.</summary>
    public static string Describe(string pipeName) =>
        OperatingSystem.IsWindows() ? @"\\.\pipe\" + pipeName : SocketPath(pipeName) ?? pipeName;

    /// <summary>
    /// Options for a server or client stream: unchanged on Windows (the daemon sets its own ACL there);
    /// on Unix plus <see cref="PipeOptions.CurrentUserOnly"/>.
    /// </summary>
    public static PipeOptions Options(PipeOptions options) =>
        OperatingSystem.IsWindows() ? options : options | PipeOptions.CurrentUserOnly;

    /// <summary>
    /// Is a server listening on <paramref name="pipeName"/>? Answers immediately. Windows: WaitNamedPipe
    /// with a 1 ms wait (only "no such pipe" is false; a pipe whose instances are all busy still exists).
    /// Unix: the socket file exists (.NET creates it with the first server instance and deletes it with the
    /// last; a stale file left by a crash is removed when the next server starts, <see cref="RemoveStaleSocket"/>).
    /// </summary>
    public static bool Exists(string pipeName)
    {
        if (!OperatingSystem.IsWindows())
            return SocketPath(pipeName) is { } path && File.Exists(path);

        if (WaitNamedPipe(@"\\.\pipe\" + pipeName, 1))
            return true;
        return Marshal.GetLastWin32Error() != ErrorFileNotFound;
    }

    /// <summary>
    /// Unix: deletes the socket file of <paramref name="pipeName"/> when nobody listens on it any more (a
    /// server that crashed leaves it behind and .NET's bind then fails). Called once before a server's first
    /// instance. No-op on Windows, when the file doesn't exist, or when a server answers.
    /// </summary>
    public static void RemoveStaleSocket(string pipeName)
    {
        if (OperatingSystem.IsWindows() || SocketPath(pipeName) is not { } path || !File.Exists(path))
            return;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(path));
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Not ours to clean up (or not a socket): leave it, the server reports the bind error.
        }
    }

    /// <summary>The effective user id (part of the <c>/tmp</c> fallback name), "0" when it can't be read.</summary>
    public static string UnixUserId()
    {
        if (OperatingSystem.IsWindows())
            return "0";
        try
        {
            return UnixNative.GetEffectiveUserId().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return "0";
        }
    }

    private const int ErrorFileNotFound = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "WaitNamedPipeW")]
    private static extern bool WaitNamedPipe(string name, uint timeout);
}
