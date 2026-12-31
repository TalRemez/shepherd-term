using ShepherdTerm.Core.Platform;
using ShepherdTerm.Core.Terminal.Pty;

namespace ShepherdTerm.Core.Services;

public record ShellInfo(string Name, string Path);

public static class ShellDetector
{
    public static List<ShellInfo> DetectShells()
    {
        if (!OperatingSystem.IsWindows())
        {
            string? etcShells = null;
            try { etcShells = File.Exists("/etc/shells") ? File.ReadAllText("/etc/shells") : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return UnixShells(HostOs.Current, Environment.GetEnvironmentVariable, File.Exists, etcShells);
        }

        var shells = new List<ShellInfo>();

        try
        {
            var pwshRoot = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell");
            if (Directory.Exists(pwshRoot))
            {
                var pwshPaths = Directory.GetFiles(pwshRoot, "pwsh.exe", SearchOption.AllDirectories);
                foreach (var path in pwshPaths.OrderByDescending(p => p))
                    shells.Add(new ShellInfo("PowerShell 7", path));
            }
        } catch { /* ignore */ }

        try
        {
            var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var powershell = System.IO.Path.Combine(system32, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(powershell))
                shells.Add(new ShellInfo("Windows PowerShell", powershell));

            var cmd = System.IO.Path.Combine(system32, "cmd.exe");
            if (File.Exists(cmd))
                shells.Add(new ShellInfo("Command Prompt", cmd));

            var wslPath = System.IO.Path.Combine(system32, "wsl.exe");
            if (File.Exists(wslPath))
                shells.Add(new ShellInfo("WSL", wslPath));
        } catch { /* ignore */ }

        try
        {
            var gitBashPaths = new[]
            {
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe"),
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "bin", "bash.exe"),
            };
            foreach (var path in gitBashPaths)
            {
                if (File.Exists(path))
                {
                    shells.Add(new ShellInfo("Git Bash", path));
                    break;
                }
            }
        } catch { /* ignore */ }

        return shells;
    }

    /// <summary>
    /// The default shell on macOS/Linux: <c>$SHELL</c> when it exists, else <c>/bin/zsh</c> on macOS,
    /// <c>/bin/bash</c> then <c>/bin/sh</c> on Linux. zsh and bash start as login shells (<c>-l</c>), as
    /// Terminal.app and most Linux terminals do, so the user's profile (PATH, nvm, …) is loaded.
    /// </summary>
    public static UnixCommand DefaultUnixShell(OsKind os, Func<string, string?> environment, Func<string, bool> fileExists)
    {
        var shell = environment("SHELL")?.Trim();
        if (string.IsNullOrEmpty(shell) || !shell.StartsWith('/') || !fileExists(shell))
        {
            string[] fallbacks = os == OsKind.MacOS ? ["/bin/zsh", "/bin/bash", "/bin/sh"] : ["/bin/bash", "/bin/sh"];
            shell = fallbacks.FirstOrDefault(fileExists) ?? "/bin/sh";
        }
        return new UnixCommand(shell, IsLoginCapableShell(shell) ? ["-l"] : []);
    }

    /// <summary>zsh and bash: started with <c>-l</c> when no arguments are given.</summary>
    public static bool IsLoginCapableShell(string program)
    {
        var name = program[(program.LastIndexOf('/') + 1)..];
        return name is "zsh" or "bash";
    }

    /// <summary>
    /// The shells to offer on macOS/Linux: the default shell first, then the usual ones listed in
    /// <c>/etc/shells</c> (<paramref name="etcShells"/>) or found in /bin, without duplicates.
    /// </summary>
    public static List<ShellInfo> UnixShells(OsKind os, Func<string, string?> environment, Func<string, bool> fileExists, string? etcShells)
    {
        var shells = new List<ShellInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string path)
        {
            if (seen.Add(path))
                shells.Add(new ShellInfo(DisplayName(path), path));
        }

        Add(DefaultUnixShell(os, environment, fileExists).Program);
        var listed = (etcShells ?? "")
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith('/') && fileExists(l))
            .ToList();
        if (listed.Count == 0)
            listed = new[] { "/bin/zsh", "/bin/bash", "/bin/sh" }.Where(fileExists).ToList();
        foreach (var path in listed)
        {
            // /etc/shells also lists /bin/csh, /usr/bin/tcsh…: keep the shells people use daily.
            var name = path[(path.LastIndexOf('/') + 1)..];
            if (name is "zsh" or "bash" or "fish" or "sh" or "nu" or "pwsh")
                Add(path);
        }
        return shells;
    }

    private static string DisplayName(string path) => path[(path.LastIndexOf('/') + 1)..] switch
    {
        "zsh" => "zsh",
        "bash" => "Bash",
        "fish" => "fish",
        "sh" => "sh",
        "pwsh" => "PowerShell 7",
        "nu" => "Nushell",
        var other => other,
    };
}
