using ShepherdTerm.Core.Platform;

namespace ShepherdTerm.Core.Services.Agent;

/// <summary>How to start a shell command: <see cref="Arguments"/> (a Windows command line) or <see cref="ArgumentList"/> (Unix argv).</summary>
public sealed record AgentShellLaunch(string FileName, string Arguments, IReadOnlyList<string> ArgumentList);

/// <summary>
/// The agent's shell command tool (bash_run, custom tools) and pane replies: which shell runs a
/// command and how a reply line is commented out in the pane's shell. Pure, so it is testable for
/// every OS on any OS.
/// </summary>
public static class AgentShellCommand
{
    /// <summary>
    /// Windows: the Settings default shell when it exists (pwsh/powershell <c>-Command</c>, cmd
    /// <c>/d /c</c>, wsl <c>sh -lc</c>, anything else <c>-c</c>), else cmd.exe from
    /// <paramref name="windowsSystemDirectory"/>. macOS/Linux: the Settings default shell when it is an
    /// existing absolute path, else the user's shell (<see cref="ShellDetector.DefaultUnixShell"/>:
    /// <c>$SHELL</c>, login for zsh/bash), run with <c>-c</c>; the command is one argv entry, never re-quoted.
    /// </summary>
    public static AgentShellLaunch Build(
        string command,
        string? configuredShell,
        string? configuredArgs,
        OsKind os,
        Func<string, bool> fileExists,
        Func<string, string?> environment,
        string? windowsSystemDirectory = null)
    {
        return os == OsKind.Windows
            ? BuildWindows(command, configuredShell, configuredArgs, fileExists, windowsSystemDirectory ?? "")
            : BuildUnix(command, configuredShell, configuredArgs, os, fileExists, environment);
    }

    private static AgentShellLaunch BuildWindows(string command, string? shell, string? shellArgsPrefix, Func<string, bool> fileExists, string system32)
    {
        if (string.IsNullOrWhiteSpace(shell) || !fileExists(shell))
        {
            shell = Path.Combine(system32, "cmd.exe");
            shellArgsPrefix = "";
        }

        var shellName = WindowsFileName(shell).ToLowerInvariant();
        string args = shellName switch
        {
            "pwsh.exe" or "powershell.exe" => $"{shellArgsPrefix} -NoLogo -NoProfile -Command \"{EscapeForDoubleQuotes(command)}\"".Trim(),
            "wsl.exe" => $"{shellArgsPrefix} sh -lc \"{EscapeForDoubleQuotes(command)}\"".Trim(),
            "cmd.exe" => $"{shellArgsPrefix} /d /c \"{command}\"".Trim(),
            _ => $"{shellArgsPrefix} -c \"{EscapeForDoubleQuotes(command)}\"".Trim(),
        };
        return new AgentShellLaunch(shell, args, []);
    }

    private static AgentShellLaunch BuildUnix(string command, string? shell, string? shellArgs, OsKind os, Func<string, bool> fileExists, Func<string, string?> environment)
    {
        var argv = new List<string>();
        var configured = shell?.Trim();
        if (!string.IsNullOrEmpty(configured) && configured.StartsWith('/') && fileExists(configured))
        {
            shell = configured;
            argv.AddRange(SplitArgs(shellArgs));
        }
        else
        {
            var detected = ShellDetector.DefaultUnixShell(os, environment, fileExists);
            shell = detected.Program;
            argv.AddRange(detected.Arguments);
        }

        var name = shell[(shell.LastIndexOf('/') + 1)..];
        if (name is "pwsh" or "powershell")
            argv.AddRange(["-NoLogo", "-NoProfile", "-Command", command]);
        else
            argv.AddRange(["-c", command]);
        return new AgentShellLaunch(shell, "", argv);
    }

    /// <summary>
    /// The line comment of the shell agent replies are typed into: <c>rem</c> for cmd.exe on Windows,
    /// <c>#</c> everywhere else (PowerShell, POSIX shells, fish, nu).
    /// </summary>
    public static string CommentPrefix(string? configuredShell, OsKind os)
    {
        if (os != OsKind.Windows)
            return "#";
        var shell = (configuredShell ?? "").Trim();
        var fileName = shell.Length == 0 ? "" : WindowsFileName(shell).ToLowerInvariant();
        return fileName == "cmd.exe" ? "rem" : "#";
    }

    internal static string EscapeForDoubleQuotes(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    // Windows paths parsed on any OS (tests run the Windows rules on macOS/Linux too).
    private static string WindowsFileName(string path) =>
        path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    private static IEnumerable<string> SplitArgs(string? args) =>
        string.IsNullOrWhiteSpace(args) ? [] : args.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
}
