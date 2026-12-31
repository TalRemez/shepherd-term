using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Platform;

namespace ShepherdTerm.Core.Terminal.Pty;

/// <summary>How a shell gets its controlling terminal (see <see cref="UnixPseudoTerminal"/>).</summary>
public enum PtySpawnMode
{
    /// <summary>posix_spawn(POSIX_SPAWN_SETSID) + open the slave as fd 0 (Linux).</summary>
    Direct,
    /// <summary>posix_spawn the <c>sterm pty-exec</c> launcher (setsid, TIOCSCTTY, execve; macOS).</summary>
    Launcher,
}

/// <summary>Starts a shell on a pty slave with <c>posix_spawn</c> (no managed code ever runs in a forked child).</summary>
public static class UnixPtySpawner
{
    /// <summary>The CLI verb of the launcher (hidden; see <see cref="UnixPtyExec"/>).</summary>
    public const string LauncherVerb = "pty-exec";

    /// <summary>macOS <c>POSIX_SPAWN_CLOEXEC_DEFAULT</c>: only descriptors named in the file actions are inherited.</summary>
    internal const short MacCloexecDefault = 0x4000;

    /// <summary>The preferred mode per OS: the launcher on macOS (TIOCSCTTY), a direct spawn elsewhere.</summary>
    public static PtySpawnMode PreferredMode(OsKind os) => os == OsKind.MacOS ? PtySpawnMode.Launcher : PtySpawnMode.Direct;

    /// <summary>Test seam: forces a mode (so the launcher path also runs on Linux CI). Null = <see cref="PreferredMode"/>.</summary>
    internal static PtySpawnMode? ForcedMode { get; set; }

    private static PtySpawnMode CurrentMode => ForcedMode ?? PreferredMode(HostOs.Current);

    /// <summary>
    /// The launcher command for this install: the <c>sterm</c> app host next to the running program
    /// (app, daemon and CLI ship in one folder, the <c>Contents/MacOS</c> folder of a macOS bundle), or
    /// <c>dotnet sterm.dll</c> when only the dll is there and this process runs under <c>dotnet</c>
    /// (test hosts). Null when there is none.
    /// </summary>
    public static IReadOnlyList<string>? FindLauncher(string baseDirectory, string? processPath, OsKind os, Func<string, bool> fileExists)
    {
        foreach (var dir in LauncherDirectories(baseDirectory, os))
        {
            var apphost = HostOs.Join(os, dir, HostOs.ExecutableName("sterm", os));
            if (fileExists(apphost))
                return [apphost];
        }
        var dll = HostOs.Join(os, baseDirectory, "sterm.dll");
        var host = processPath == null ? null : Path.GetFileNameWithoutExtension(processPath);
        if (fileExists(dll) && host == "dotnet")
            return [processPath!, dll];
        return null;
    }

    private static IEnumerable<string> LauncherDirectories(string baseDirectory, OsKind os)
    {
        yield return baseDirectory;
        if (os == OsKind.MacOS && MacBundleExecutableDirectory(baseDirectory) is { } macos)
            yield return macos;
    }

    /// <summary><c>…/X.app/Contents/MacOS</c> when <paramref name="directory"/> is inside a macOS app bundle.</summary>
    public static string? MacBundleExecutableDirectory(string directory)
    {
        var normalized = directory.Replace('\\', '/');
        var index = normalized.IndexOf(".app/", StringComparison.Ordinal);
        if (index < 0 && normalized.EndsWith(".app", StringComparison.Ordinal))
            index = normalized.Length - 4;
        return index < 0 ? null : normalized[..(index + 4)] + "/Contents/MacOS";
    }

    /// <summary>argv of the launcher: <c>[launcher…] pty-exec &lt;slave&gt; &lt;cwd&gt; &lt;program&gt; [args…]</c>.</summary>
    public static List<string> LauncherArguments(IReadOnlyList<string> launcher, string slavePath, string workingDirectory, UnixCommand command) =>
        [.. launcher, LauncherVerb, slavePath, workingDirectory, command.Program, .. command.Arguments];

    /// <summary>
    /// Fallback when <c>posix_spawn_file_actions_addchdir_np</c> is missing (glibc &lt; 2.29): change
    /// directory in <c>/bin/sh</c>, with every value passed as an argument (never pasted into the script).
    /// </summary>
    public static List<string> ChdirThroughShell(string workingDirectory, UnixCommand command) =>
        ["/bin/sh", "-c", "cd -- \"$1\" || exit 127; shift; exec \"$@\"", "sh", workingDirectory, command.Program, .. command.Arguments];

    [UnsupportedOSPlatform("windows")]
    internal static unsafe int Spawn(UnixCommand command, string workingDirectory, IReadOnlyList<string> environment,
        int slaveFd, string slavePath, UnixConstants constants)
    {
        if (CurrentMode == PtySpawnMode.Launcher
            && FindLauncher(AppContext.BaseDirectory, Environment.ProcessPath, HostOs.Current, File.Exists) is { } launcher)
        {
            var argv = LauncherArguments(launcher, slavePath, workingDirectory, command);
            return SpawnCore(argv, environment, slaveFd, slavePath, null, constants, launcherMode: true);
        }

        if (CurrentMode == PtySpawnMode.Launcher)
            DaemonClient.LogDaemon("[Pty] No sterm launcher next to the app; starting the shell directly (it may lack a controlling terminal).");

        var hasChdir = UnixNative.AddChdirExport != 0;
        List<string> directArgv = hasChdir
            ? [command.Program, .. command.Arguments]
            : ChdirThroughShell(workingDirectory, command);
        try
        {
            return SpawnCore(directArgv, environment, slaveFd, slavePath, hasChdir ? workingDirectory : null, constants, launcherMode: false);
        }
        catch (IOException ex) when (FindLauncher(AppContext.BaseDirectory, Environment.ProcessPath, HostOs.Current, File.Exists) is { } fallback)
        {
            // e.g. a libc without POSIX_SPAWN_SETSID (glibc < 2.26): the launcher does setsid itself.
            DaemonClient.LogDaemon($"[Pty] Direct spawn failed ({ex.Message}); using the sterm launcher.");
            return SpawnCore(LauncherArguments(fallback, slavePath, workingDirectory, command), environment, slaveFd, slavePath, null, constants, launcherMode: true);
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static unsafe int SpawnCore(IReadOnlyList<string> argv, IReadOnlyList<string> environment, int slaveFd, string slavePath,
        string? chdir, UnixConstants constants, bool launcherMode)
    {
        var attr = (void*)Marshal.AllocHGlobal(UnixNative.SpawnObjectBytes);
        var actions = (void*)Marshal.AllocHGlobal(UnixNative.SpawnObjectBytes);
        var sigDefault = stackalloc byte[UnixNative.SigSetBytes];
        var sigMask = stackalloc byte[UnixNative.SigSetBytes];
        new Span<byte>(attr, UnixNative.SpawnObjectBytes).Clear();
        new Span<byte>(actions, UnixNative.SpawnObjectBytes).Clear();
        new Span<byte>(sigDefault, UnixNative.SigSetBytes).Clear();
        new Span<byte>(sigMask, UnixNative.SigSetBytes).Clear();

        byte* path = null, slave = null, dir = null;
        byte** argvp = null, envp = null;
        bool attrInit = false, actionsInit = false;
        try
        {
            Check(UnixNative.posix_spawnattr_init(attr), "posix_spawnattr_init");
            attrInit = true;
            Check(UnixNative.posix_spawn_file_actions_init(actions), "posix_spawn_file_actions_init");
            actionsInit = true;

            // The runtime ignores SIGPIPE and handles others; a shell must start with default
            // dispositions and nothing blocked, or e.g. `yes | head` never ends.
            UnixNative.sigfillset(sigDefault);
            UnixNative.sigdelset(sigDefault, UnixConstants.SigKill);
            UnixNative.sigdelset(sigDefault, constants.SigStop);
            UnixNative.sigemptyset(sigMask);
            Check(UnixNative.posix_spawnattr_setsigdefault(attr, sigDefault), "posix_spawnattr_setsigdefault");
            Check(UnixNative.posix_spawnattr_setsigmask(attr, sigMask), "posix_spawnattr_setsigmask");

            short flags = (short)(constants.PosixSpawnSetSigDef | constants.PosixSpawnSetSigMask);
            if (HostOs.Current == OsKind.MacOS)
                flags |= MacCloexecDefault;
            if (!launcherMode)
                flags |= constants.PosixSpawnSetSid;
            Check(UnixNative.posix_spawnattr_setflags(attr, flags), "posix_spawnattr_setflags (POSIX_SPAWN_SETSID needs glibc 2.26+)");

            if (launcherMode)
            {
                // The launcher gets the slave as stdio (so its own errors show in the pane) and opens it
                // again by path after setsid to make it the controlling terminal.
                Check(UnixNative.posix_spawn_file_actions_adddup2(actions, slaveFd, 0), "adddup2");
                Check(UnixNative.posix_spawn_file_actions_adddup2(actions, slaveFd, 1), "adddup2");
                Check(UnixNative.posix_spawn_file_actions_adddup2(actions, slaveFd, 2), "adddup2");
            }
            else
            {
                // After setsid, opening the slave (without O_NOCTTY) makes it the controlling terminal.
                slave = UnixNative.Utf8(slavePath);
                Check(UnixNative.posix_spawn_file_actions_addopen(actions, 0, slave, UnixConstants.ORdWr, 0), "addopen");
                Check(UnixNative.posix_spawn_file_actions_adddup2(actions, 0, 1), "adddup2");
                Check(UnixNative.posix_spawn_file_actions_adddup2(actions, 0, 2), "adddup2");
                if (chdir != null)
                {
                    dir = UnixNative.Utf8(chdir);
                    Check(UnixNative.AddChdir(actions, dir), "posix_spawn_file_actions_addchdir_np");
                }
            }

            path = UnixNative.Utf8(argv[0]);
            argvp = UnixNative.StringArray(argv);
            envp = UnixNative.StringArray(environment);
            int pid;
            var rc = UnixNative.posix_spawn(&pid, path, actions, attr, argvp, envp);
            if (rc != 0)
                throw new IOException($"posix_spawn of {argv[0]} failed (errno {rc}).");
            return pid;
        }
        finally
        {
            if (actionsInit) UnixNative.posix_spawn_file_actions_destroy(actions);
            if (attrInit) UnixNative.posix_spawnattr_destroy(attr);
            Marshal.FreeHGlobal((nint)attr);
            Marshal.FreeHGlobal((nint)actions);
            if (path != null) Marshal.FreeHGlobal((nint)path);
            if (slave != null) Marshal.FreeHGlobal((nint)slave);
            if (dir != null) Marshal.FreeHGlobal((nint)dir);
            UnixNative.FreeStringArray(argvp);
            UnixNative.FreeStringArray(envp);
        }
    }

    private static void Check(int rc, string what)
    {
        if (rc != 0)
            throw new IOException($"{what} failed (errno {rc}).");
    }
}

/// <summary>
/// The hidden <c>sterm pty-exec &lt;slave&gt; &lt;cwd&gt; &lt;program&gt; [args…]</c> launcher (macOS): makes
/// the pty slave the controlling terminal of a new session, then replaces itself with the shell
/// (same pid, so the pane's process id and waitpid stay right). Runs in a freshly exec'd process, never
/// in a forked child. Prints only on failure (to the pane) and exits 127 then.
/// </summary>
public static class UnixPtyExec
{
    public static int Run(IReadOnlyList<string> args)
    {
        if (OperatingSystem.IsWindows())
            return 2;
        if (args.Count < 3)
        {
            Console.Error.WriteLine("usage: sterm pty-exec <tty> <cwd> <program> [args...]");
            return 2;
        }
        return RunUnix(args);
    }

    [UnsupportedOSPlatform("windows")]
    private static unsafe int RunUnix(IReadOnlyList<string> args)
    {
        var constants = UnixConstants.Current;
        var tty = args[0];
        var cwd = args[1];
        var program = args[2];

        UnixNative.setsid(); // EPERM only if already a group leader; then we already lead a session.

        var ttyPath = UnixNative.Utf8(tty);
        var fd = UnixNative.open(ttyPath, UnixConstants.ORdWr);
        Marshal.FreeHGlobal((nint)ttyPath);
        if (fd < 0)
            return Fail($"cannot open {tty} (errno {Marshal.GetLastPInvokeError()})");
        // Becomes the controlling terminal of the new session; its foreground group is ours.
        UnixNative.Ioctl(fd, constants.TIOCSCTTY, 0);
        for (int target = 0; target <= 2; target++)
        {
            if (fd != target)
                UnixNative.dup2(fd, target);
        }
        if (fd > 2)
            UnixNative.close(fd);

        var dir = UnixNative.Utf8(cwd);
        UnixNative.chdir(dir); // a missing folder leaves the shell where the launcher started
        Marshal.FreeHGlobal((nint)dir);

        // execve keeps ignored signals ignored and the signal mask: undo what the .NET runtime set up.
        for (int sig = 1; sig < 32; sig++)
        {
            if (sig != UnixConstants.SigKill && sig != constants.SigStop)
                UnixNative.signal(sig, 0 /* SIG_DFL */);
        }
        var empty = stackalloc byte[UnixNative.SigSetBytes];
        new Span<byte>(empty, UnixNative.SigSetBytes).Clear();
        UnixNative.sigemptyset(empty);
        UnixNative.sigprocmask(constants.SigSetMask, empty, null);

        var environment = new List<string>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            environment.Add($"{entry.Key}={entry.Value}");

        var path = UnixNative.Utf8(program);
        var argv = UnixNative.StringArray([program, .. args.Skip(3)]);
        var envp = UnixNative.StringArray(environment);
        UnixNative.execve(path, argv, envp);
        // Only reached when execve failed.
        return Fail($"cannot run {program} (errno {Marshal.GetLastPInvokeError()})");
    }

    private static int Fail(string message)
    {
        try { Console.Error.WriteLine("sterm pty-exec: " + message); }
        catch (IOException) { }
        return 127;
    }
}
