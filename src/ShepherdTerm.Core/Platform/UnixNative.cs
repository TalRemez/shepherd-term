using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ShepherdTerm.Core.Platform;

/// <summary>
/// Per-OS values of the Unix constants Shepherd Term uses. Kept apart from the P/Invokes so the
/// values are unit-tested on every OS (they differ between Linux and macOS and a wrong one fails
/// silently: an ioctl that does nothing, a spawn flag the libc rejects).
/// </summary>
public sealed record UnixConstants(
    nuint TIOCSWINSZ,
    nuint TIOCSCTTY,
    nuint FIOCLEX,
    short PosixSpawnSetSigDef,
    short PosixSpawnSetSigMask,
    short PosixSpawnSetSid,
    int ONoCtty,
    int EAgain,
    int SigSetMask,
    int SigStop)
{
    public const int ORdWr = 2;
    public const int EIntr = 4;
    public const int EIo = 5;
    public const int EChild = 10;
    public const int SigHup = 1;
    public const int SigKill = 9;
    public const int SigTerm = 15;
    public const int WNoHang = 1;
    public const short PollIn = 0x0001;
    public const short PollErr = 0x0008;
    public const short PollHup = 0x0010;
    public const short PollNval = 0x0020;

    /// <summary>
    /// Linux (glibc/musl, x86-64 and arm64): TIOCSWINSZ 0x5414, TIOCSCTTY 0x540E, FIOCLEX 0x5451,
    /// POSIX_SPAWN_SETSIGDEF 0x04, SETSIGMASK 0x08, SETSID 0x80 (glibc ≥ 2.26), O_NOCTTY 0x100, EAGAIN 11,
    /// SIG_SETMASK 2, SIGSTOP 19.
    /// </summary>
    public static readonly UnixConstants Linux = new(0x5414, 0x540E, 0x5451, 0x04, 0x08, 0x80, 0x100, 11, 2, 19);

    /// <summary>
    /// macOS (x86-64 and arm64): TIOCSWINSZ = _IOW('t', 103, struct winsize) = 0x80087467, TIOCSCTTY =
    /// _IO('t', 97) = 0x20007461, FIOCLEX = _IO('f', 1) = 0x20006601, POSIX_SPAWN_SETSIGDEF 0x04,
    /// SETSIGMASK 0x08, SETSID 0x0400, O_NOCTTY 0x20000, EAGAIN 35, SIG_SETMASK 3, SIGSTOP 17.
    /// </summary>
    public static readonly UnixConstants MacOS = new(0x80087467, 0x20007461, 0x20006601, 0x04, 0x08, 0x0400, 0x20000, 35, 3, 17);

    public static UnixConstants For(OsKind os) => os == OsKind.MacOS ? MacOS : Linux;

    /// <summary>The values for the OS this process runs on.</summary>
    public static UnixConstants Current => For(HostOs.Current);
}

/// <summary>
/// libc calls for the Unix pseudo terminal, the <c>pty-exec</c> launcher and the pipe helper. Only
/// called on macOS/Linux. "libc" is resolved explicitly (<see cref="ResolveLibc"/>: libc.so.6 on Linux,
/// libSystem on macOS) instead of relying on the runtime's name probing. <c>openpty</c> lives in libc on
/// macOS and glibc ≥ 2.34 but in libutil on older glibc, so it is looked up with <see cref="NativeLibrary"/>
/// probing instead of a fixed library name.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static unsafe partial class UnixNative
{
    private const string Libc = "libc";

    // An explicit static constructor (no beforefieldinit): it runs before the first P/Invoke of this
    // class binds, so the resolver is in place in time.
    static UnixNative()
    {
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(UnixNative).Assembly, ResolveLibc);
        }
        catch (InvalidOperationException)
        {
            // Another resolver is registered for this assembly; the runtime's own "libc" mapping applies.
        }
    }

    private static nint ResolveLibc(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
        libraryName == Libc ? LibcHandle.Value : 0;

    [StructLayout(LayoutKind.Sequential)]
    internal struct WinSize
    {
        public ushort Rows;
        public ushort Cols;
        public ushort XPixel;
        public ushort YPixel;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PollFd
    {
        public int Fd;
        public short Events;
        public short REvents;
    }

    [DllImport(Libc, EntryPoint = "geteuid")]
    private static extern uint geteuid();

    internal static uint GetEffectiveUserId() => geteuid();

    [DllImport(Libc, SetLastError = true)]
    internal static extern nint read(int fd, byte* buffer, nint count);

    [DllImport(Libc, SetLastError = true)]
    internal static extern nint write(int fd, byte* buffer, nint count);

    [DllImport(Libc, SetLastError = true)]
    internal static extern int close(int fd);

    [DllImport(Libc, SetLastError = true)]
    internal static extern int poll(PollFd* fds, nuint count, int timeoutMs);

    [DllImport(Libc, SetLastError = true)]
    internal static extern int kill(int pid, int signal);

    [DllImport(Libc, SetLastError = true)]
    internal static extern int waitpid(int pid, int* status, int options);

    [DllImport(Libc, SetLastError = true)]
    internal static extern int setsid();

    [DllImport(Libc, SetLastError = true)]
    internal static extern int dup2(int oldFd, int newFd);

    [DllImport(Libc, SetLastError = true)]
    internal static extern int chdir(byte* path);

    // open(2) is variadic, but only for the mode argument (O_CREAT), which is never used here.
    [DllImport(Libc, SetLastError = true)]
    internal static extern int open(byte* path, int flags);

    [DllImport(Libc, SetLastError = true)]
    internal static extern int execve(byte* path, byte** argv, byte** envp);

    [DllImport(Libc, SetLastError = true)]
    internal static extern int ttyname_r(int fd, byte* buffer, nuint length);

    /// <summary>BSD/macOS only (not in glibc).</summary>
    [DllImport(Libc, SetLastError = true)]
    internal static extern int revoke(byte* path);

    [DllImport(Libc, SetLastError = true)]
    internal static extern nint signal(int signal, nint handler);

    [DllImport(Libc, SetLastError = true)]
    internal static extern int sigprocmask(int how, byte* set, byte* oldSet);

    [DllImport(Libc)]
    internal static extern int sigemptyset(byte* set);

    [DllImport(Libc)]
    internal static extern int sigfillset(byte* set);

    [DllImport(Libc)]
    internal static extern int sigdelset(byte* set, int signal);

    /// <summary>Bytes reserved for a <c>sigset_t</c> (128 on glibc, 4 on macOS).</summary>
    internal const int SigSetBytes = 256;

    // ioctl(2) is variadic: on Apple arm64 variadic arguments are passed on the stack, not in registers,
    // and a fixed-signature P/Invoke can't express that. Declaring six padding arguments fills the eight
    // argument registers (x0–x7), so the ninth parameter goes to [sp], exactly where the callee's va_arg
    // reads its first variadic argument. On x86-64 and Linux arm64, variadic arguments use the normal
    // registers, so the copy in the third parameter is the one read there.
    [DllImport(Libc, EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl9(int fd, nuint request, nint arg, nint p3, nint p4, nint p5, nint p6, nint p7, nint stackArg);

    internal static int Ioctl(int fd, nuint request, nint arg) => ioctl9(fd, request, arg, 0, 0, 0, 0, 0, arg);

    // posix_spawn family. The attribute and file-action objects are opaque: a 336/80-byte struct on
    // glibc, a pointer on macOS; callers allocate a generous zeroed buffer for either.
    internal const int SpawnObjectBytes = 1024;

    [DllImport(Libc)]
    internal static extern int posix_spawn(int* pid, byte* path, void* fileActions, void* attr, byte** argv, byte** envp);

    [DllImport(Libc)]
    internal static extern int posix_spawnattr_init(void* attr);

    [DllImport(Libc)]
    internal static extern int posix_spawnattr_destroy(void* attr);

    [DllImport(Libc)]
    internal static extern int posix_spawnattr_setflags(void* attr, short flags);

    [DllImport(Libc)]
    internal static extern int posix_spawnattr_setsigdefault(void* attr, byte* sigset);

    [DllImport(Libc)]
    internal static extern int posix_spawnattr_setsigmask(void* attr, byte* sigset);

    [DllImport(Libc)]
    internal static extern int posix_spawn_file_actions_init(void* actions);

    [DllImport(Libc)]
    internal static extern int posix_spawn_file_actions_destroy(void* actions);

    [DllImport(Libc)]
    internal static extern int posix_spawn_file_actions_addopen(void* actions, int fd, byte* path, int flags, uint mode);

    [DllImport(Libc)]
    internal static extern int posix_spawn_file_actions_adddup2(void* actions, int fd, int newFd);

    /// <summary>
    /// <c>posix_spawn_file_actions_addchdir_np</c> (glibc ≥ 2.29, macOS ≥ 10.15), or null when the libc
    /// doesn't have it (the caller then changes directory through <c>/bin/sh</c>).
    /// </summary>
    internal static nint AddChdirExport => LibcExport("posix_spawn_file_actions_addchdir_np");

    internal static int AddChdir(void* actions, byte* path) =>
        ((delegate* unmanaged<void*, byte*, int>)AddChdirExport)(actions, path);

    /// <summary><c>openpty(&amp;master, &amp;slave, NULL, NULL, &amp;winsize)</c> from libc or libutil.</summary>
    internal static int OpenPty(out int master, out int slave, WinSize size)
    {
        var fn = OpenPtyExport.Value;
        if (fn == 0)
            throw new PlatformNotSupportedException("openpty was found neither in libc nor in libutil.");
        int m, s;
        var result = ((delegate* unmanaged<int*, int*, byte*, void*, WinSize*, int>)fn)(&m, &s, null, null, &size);
        if (result != 0)
        {
            var errno = Marshal.GetLastSystemError();
            master = slave = -1;
            return errno == 0 ? -1 : -errno;
        }
        master = m;
        slave = s;
        return 0;
    }

    private static readonly string[] LibcCandidates = OperatingSystem.IsMacOS()
        ? ["/usr/lib/libSystem.B.dylib", "libc.dylib"]
        : ["libc.so.6", "libc.so", "libc"];

    private static readonly Lazy<nint> OpenPtyExport = new(() =>
    {
        foreach (var name in LibcCandidates.Concat(["libutil.so.1", "libutil.so", "libutil.dylib"]))
        {
            if (NativeLibrary.TryLoad(name, out var handle) && NativeLibrary.TryGetExport(handle, "openpty", out var export))
                return export;
        }
        return 0;
    });

    private static readonly Lazy<nint> LibcHandle = new(() =>
    {
        foreach (var name in LibcCandidates)
        {
            if (NativeLibrary.TryLoad(name, out var handle))
                return handle;
        }
        return 0;
    });

    private static nint LibcExport(string name)
    {
        var handle = LibcHandle.Value;
        return handle != 0 && NativeLibrary.TryGetExport(handle, name, out var export) ? export : 0;
    }

    /// <summary>A NUL-terminated UTF-8 copy of <paramref name="s"/> in unmanaged memory (free with <see cref="Marshal.FreeHGlobal(nint)"/>).</summary>
    internal static byte* Utf8(string s)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(s);
        var p = (byte*)Marshal.AllocHGlobal(bytes.Length + 1);
        bytes.CopyTo(new Span<byte>(p, bytes.Length));
        p[bytes.Length] = 0;
        return p;
    }

    /// <summary>A NULL-terminated array of NUL-terminated UTF-8 strings (free with <see cref="FreeStringArray"/>).</summary>
    internal static byte** StringArray(IReadOnlyList<string> items)
    {
        var array = (byte**)Marshal.AllocHGlobal((items.Count + 1) * sizeof(byte*));
        for (int i = 0; i < items.Count; i++)
            array[i] = Utf8(items[i]);
        array[items.Count] = null;
        return array;
    }

    internal static void FreeStringArray(byte** array)
    {
        if (array == null)
            return;
        for (var p = array; *p != null; p++)
            Marshal.FreeHGlobal((nint)(*p));
        Marshal.FreeHGlobal((nint)array);
    }

    /// <summary>The path of the terminal device open on <paramref name="fd"/> (the pty slave), or null.</summary>
    internal static string? TtyName(int fd)
    {
        var buffer = stackalloc byte[1024];
        if (ttyname_r(fd, buffer, 1024) != 0)
            return null;
        return Marshal.PtrToStringUTF8((nint)buffer);
    }
}
