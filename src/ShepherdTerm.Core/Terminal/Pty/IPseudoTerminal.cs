namespace ShepherdTerm.Core.Terminal.Pty;

/// <summary>What to start in a pseudo terminal.</summary>
public sealed record PtyStartInfo
{
    public required int Columns { get; init; }
    public required int Rows { get; init; }

    /// <summary>
    /// The shell's command line; null = the OS default shell. Windows: a <c>CreateProcess</c> command
    /// line (as before). macOS/Linux: a program path or name plus arguments, split with POSIX shell
    /// quoting rules but never run through a shell (<see cref="UnixShellCommand"/>).
    /// </summary>
    public string? CommandLine { get; init; }

    public required string WorkingDirectory { get; init; }

    /// <summary>
    /// Variables on top of the inherited environment (pane ids, terminal identity, instance); null =
    /// inherit unchanged on Windows. On Unix <c>TERM</c>/<c>COLORTERM</c> are always set
    /// (<see cref="StermPaneEnvironment.TerminalIdentity"/>), since a daemon started from launchd/systemd
    /// has none.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
}

/// <summary>
/// A shell process attached to a pseudo terminal: ConPTY on Windows (<see cref="ConPtyTerminal"/>),
/// <c>openpty</c> + <c>posix_spawn</c> on macOS/Linux (<see cref="UnixPseudoTerminal"/>). Used by
/// <see cref="TerminalSession.Start"/> (the app's local fallback and every daemon session).
/// </summary>
public interface IPseudoTerminal : IDisposable
{
    /// <summary>The shell's process id.</summary>
    int ProcessId { get; }

    /// <summary>What the shell writes (VT output). <see cref="Stream.Read(byte[], int, int)"/> returns 0 once the terminal is gone.</summary>
    Stream Output { get; }

    /// <summary>What the shell reads (keyboard input, query replies).</summary>
    Stream Input { get; }

    bool HasExited { get; }

    /// <summary>Raised once, on a background thread, when the shell process exits.</summary>
    event Action? Exited;

    void Resize(int columns, int rows);
}

/// <summary>Starts the pseudo terminal of the OS this process runs on.</summary>
public static class PseudoTerminal
{
    public static IPseudoTerminal Start(PtyStartInfo info)
    {
        if (OperatingSystem.IsWindows())
            return ConPtyTerminal.Start(info);
        return UnixPseudoTerminal.Start(info);
    }
}
