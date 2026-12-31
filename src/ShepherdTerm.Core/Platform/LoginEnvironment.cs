using System.Diagnostics;
using System.Text;

namespace ShepherdTerm.Core.Platform;

/// <summary>Runs <paramref name="program"/> with an argument list; its standard output, or null on failure or timeout.</summary>
public delegate string? CommandRunner(string program, IReadOnlyList<string> arguments, TimeSpan timeout);

/// <summary>What <see cref="LoginEnvironment.Apply"/> changed.</summary>
public sealed record LoginEnvironmentResult(string? Shell, bool ShellSet, int PathEntriesAdded, string? Problem);

/// <summary>
/// The user's login environment for an app started from Finder/the Dock on macOS. launchd gives
/// such an app a minimal environment: PATH is <c>/usr/bin:/bin:/usr/sbin:/sbin</c> (no
/// /opt/homebrew/bin, /usr/local/bin, ~/.cargo/bin…) and <c>$SHELL</c> may be missing. Shells,
/// the daemon and file openers inherit the app's environment, so at startup the app asks the
/// user's login shell for its PATH (non-interactive: <c>-l -c</c>, stdin closed, short timeout)
/// and the directory service for the login shell. Pure parts are separate and take injected
/// environment, file and command functions, so they are tested on every OS.
/// </summary>
public static class LoginEnvironment
{
    /// <summary>Printed before PATH so output from the user's profile scripts can be skipped.</summary>
    public const string PathMarker = "__STERM_LOGIN_PATH__";
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DirectoryTimeout = TimeSpan.FromSeconds(2);

    /// <summary>launchd's default PATH entries for GUI apps (and the usual extras macOS adds).</summary>
    private static readonly HashSet<string> SystemDirectories = new(StringComparer.Ordinal)
    {
        "/usr/bin", "/bin", "/usr/sbin", "/sbin", "/usr/libexec", "/System/Cryptexes/App/usr/bin",
    };

    /// <summary>True when PATH has nothing beyond the system directories (Finder/Dock launch).</summary>
    public static bool PathLooksMinimal(string? path) =>
        Entries(path).All(SystemDirectories.Contains);

    /// <summary>The login shell from <c>dscl . -read /Users/&lt;user&gt; UserShell</c> output ("UserShell: /bin/zsh").</summary>
    public static string? ParseDsclUserShell(string? output)
    {
        foreach (var raw in (output ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("UserShell:", StringComparison.Ordinal))
                continue;
            var value = line["UserShell:".Length..].Trim();
            return value.StartsWith('/') && !value.Contains(' ', StringComparison.Ordinal) ? value : null;
        }
        return null;
    }

    /// <summary>A user name safe to put in a directory-service path (no '/', "..", spaces or control characters).</summary>
    public static bool IsPlainUserName(string? user) =>
        !string.IsNullOrEmpty(user) && user.Length <= 255 && user != "." && user != ".."
        && user.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '@');

    /// <summary>
    /// The user's login shell: <c>$SHELL</c> when it is an existing absolute path; on macOS the
    /// directory service's UserShell (GUI apps may start without <c>$SHELL</c>); else /bin/zsh
    /// (macOS) or /bin/bash (Linux), then /bin/sh.
    /// </summary>
    public static string ResolveLoginShell(OsKind os, Func<string, string?> environment, Func<string, bool> fileExists, CommandRunner? run)
    {
        var shell = environment("SHELL")?.Trim();
        if (!string.IsNullOrEmpty(shell) && shell.StartsWith('/') && fileExists(shell))
            return shell;
        if (os == OsKind.MacOS && run != null)
        {
            var user = environment("USER") ?? environment("LOGNAME");
            if (IsPlainUserName(user)
                && ParseDsclUserShell(run("/usr/bin/dscl", [".", "-read", "/Users/" + user, "UserShell"], DirectoryTimeout)) is { } fromDirectory
                && fileExists(fromDirectory))
                return fromDirectory;
        }
        string[] fallbacks = os == OsKind.MacOS ? ["/bin/zsh", "/bin/bash", "/bin/sh"] : ["/bin/bash", "/bin/sh"];
        return fallbacks.FirstOrDefault(fileExists) ?? "/bin/sh";
    }

    /// <summary>
    /// Arguments that make <paramref name="shell"/> print its login PATH after the marker:
    /// <c>-l -c 'echo MARKER; /usr/bin/printenv PATH'</c> (valid in sh, bash, zsh, fish and nu;
    /// printenv prints the exported value, which fish and nu also give as one ':'-joined string).
    /// </summary>
    public static IReadOnlyList<string> PathProbeArguments(string shell) =>
        ["-l", "-c", $"echo {PathMarker}; /usr/bin/printenv PATH"];

    /// <summary>The PATH line after the marker (profile scripts may print anything before it), or null.</summary>
    public static string? ParsePathProbe(string? output)
    {
        if (string.IsNullOrEmpty(output))
            return null;
        var lines = output.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        int marker = Array.FindLastIndex(lines, l => l.Trim() == PathMarker);
        if (marker < 0 || marker + 1 >= lines.Length)
            return null;
        var path = lines[marker + 1].Trim();
        return path.Contains('/', StringComparison.Ordinal) && !path.Any(char.IsControl) ? path : null;
    }

    /// <summary>The login shell's entries first (its order wins), then entries only the current PATH has; no duplicates or blanks.</summary>
    public static string MergePath(string loginPath, string? currentPath)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<string>();
        foreach (var entry in Entries(loginPath).Concat(Entries(currentPath)))
            if (seen.Add(entry))
                merged.Add(entry);
        return string.Join(':', merged);
    }

    /// <summary>
    /// Fixes up a GUI app's environment on macOS (does nothing elsewhere): sets <c>SHELL</c> when it
    /// is missing, and when PATH looks minimal replaces it with the login shell's PATH merged with
    /// the current one. Never throws; a failed or slow probe leaves PATH as it was.
    /// </summary>
    public static LoginEnvironmentResult Apply(OsKind os, Func<string, string?> environment, Action<string, string> setEnvironment,
        Func<string, bool> fileExists, CommandRunner run)
    {
        if (os != OsKind.MacOS)
            return new(null, false, 0, null);
        try
        {
            var shell = ResolveLoginShell(os, environment, fileExists, run);
            bool shellSet = false;
            if (string.IsNullOrWhiteSpace(environment("SHELL")))
            {
                setEnvironment("SHELL", shell);
                shellSet = true;
            }

            var current = environment("PATH");
            if (!PathLooksMinimal(current))
                return new(shell, shellSet, 0, null);
            var login = ParsePathProbe(run(shell, PathProbeArguments(shell), ProbeTimeout));
            if (login == null)
                return new(shell, shellSet, 0, "the login shell printed no PATH (timeout or error)");
            var merged = MergePath(login, current);
            int added = Entries(merged).Count() - Entries(current).Distinct(StringComparer.Ordinal).Count();
            if (merged != current)
                setEnvironment("PATH", merged);
            return new(shell, shellSet, Math.Max(0, added), null);
        }
        catch (Exception ex)
        {
            return new(null, false, 0, ex.GetType().Name);
        }
    }

    /// <summary>
    /// The real <see cref="CommandRunner"/>: argument list (no shell parsing of ours), stdin closed
    /// (a profile script that reads input gets EOF), killed with its children after the timeout.
    /// </summary>
    public static string? RunProcess(string program, IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        try
        {
            var psi = new ProcessStartInfo(program)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);
            using var process = Process.Start(psi);
            if (process == null)
                return null;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { /* already gone */ }
                return null;
            }
            return output.Wait(TimeSpan.FromSeconds(1)) ? output.Result : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Entries(string? path) =>
        (path ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
