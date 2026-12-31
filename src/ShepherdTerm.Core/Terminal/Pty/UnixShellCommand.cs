using System.Text;
using ShepherdTerm.Core.Platform;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Core.Terminal.Pty;

/// <summary>A program and its arguments (argv[1..]) to start in a Unix pseudo terminal.</summary>
public sealed record UnixCommand(string Program, IReadOnlyList<string> Arguments);

/// <summary>
/// Turns a pane's shell setting into a program + argument list on macOS/Linux. Pure (environment and
/// file checks are injected) so it is tested on every OS. Nothing is ever run through <c>sh -c</c>.
/// </summary>
public static class UnixShellCommand
{
    /// <summary>
    /// <paramref name="commandLine"/> → program + arguments: null/blank = the default login shell
    /// (<see cref="ShellDetector.DefaultUnixShell"/>); an existing file path (even with spaces) = that
    /// program; otherwise split with POSIX quoting (<see cref="Split"/>). A bare program name is looked up
    /// on the <c>PATH</c> of <paramref name="environment"/> (the shell's environment, not ours).
    /// </summary>
    /// <param name="run">Runs <c>dscl</c> for the login shell when <c>$SHELL</c> is missing (macOS); null = don't.</param>
    public static UnixCommand Resolve(string? commandLine, OsKind os, Func<string, string?> environment, Func<string, bool> fileExists, CommandRunner? run = null)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return ShellDetector.DefaultUnixShell(os, environment, fileExists, run);

        var trimmed = commandLine.Trim();
        if (trimmed.StartsWith('/') && fileExists(trimmed))
            return WithLoginFlag(new UnixCommand(trimmed, []));

        var parts = Split(trimmed);
        if (parts.Count == 0)
            return ShellDetector.DefaultUnixShell(os, environment, fileExists, run);

        var program = FindProgram(parts[0], environment("PATH"), fileExists) ?? parts[0];
        var command = new UnixCommand(program, parts.Skip(1).ToList());
        return parts.Count == 1 ? WithLoginFlag(command) : command;
    }

    /// <summary>A bare shell (zsh/bash without arguments) runs as a login shell, like Terminal.app.</summary>
    private static UnixCommand WithLoginFlag(UnixCommand command) =>
        command.Arguments.Count == 0 && ShellDetector.IsLoginCapableShell(command.Program)
            ? command with { Arguments = ["-l"] }
            : command;

    /// <summary>
    /// <paramref name="name"/> when it contains a '/', else the first <c>dir/name</c> on
    /// <paramref name="path"/> that exists; null when not found.
    /// </summary>
    public static string? FindProgram(string name, string? path, Func<string, bool> fileExists)
    {
        if (name.Contains('/', StringComparison.Ordinal))
            return name;
        foreach (var dir in (path ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = dir.EndsWith('/') ? dir + name : dir + "/" + name;
            if (fileExists(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>
    /// Splits a command line like a POSIX shell would split words, without expansions: blanks separate
    /// words, <c>'…'</c> is literal, <c>"…"</c> keeps blanks and honours <c>\"</c>, <c>\\</c>, <c>\$</c>,
    /// <c>\`</c>, and a backslash outside quotes escapes the next character.
    /// </summary>
    public static List<string> Split(string commandLine)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        bool inWord = false;
        for (int i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            switch (c)
            {
                case ' ' or '\t' or '\n':
                    if (inWord)
                    {
                        words.Add(current.ToString());
                        current.Clear();
                        inWord = false;
                    }
                    break;
                case '\'':
                    inWord = true;
                    for (i++; i < commandLine.Length && commandLine[i] != '\''; i++)
                        current.Append(commandLine[i]);
                    break;
                case '"':
                    inWord = true;
                    for (i++; i < commandLine.Length && commandLine[i] != '"'; i++)
                    {
                        if (commandLine[i] == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] is '"' or '\\' or '$' or '`')
                            i++;
                        current.Append(commandLine[i]);
                    }
                    break;
                case '\\':
                    inWord = true;
                    if (i + 1 < commandLine.Length)
                        current.Append(commandLine[++i]);
                    break;
                default:
                    inWord = true;
                    current.Append(c);
                    break;
            }
        }
        if (inWord)
            words.Add(current.ToString());
        return words;
    }
}
