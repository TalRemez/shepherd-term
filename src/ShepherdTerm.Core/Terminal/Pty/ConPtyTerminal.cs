using System.Runtime.Versioning;

namespace ShepherdTerm.Core.Terminal.Pty;

/// <summary>
/// Windows: the existing ConPTY code (<see cref="PseudoConsole"/> + <see cref="TerminalProcess"/>) behind
/// <see cref="IPseudoTerminal"/>, unchanged in behaviour (same pipes, same <c>CreateProcess</c> with
/// <c>STARTF_USESTDHANDLES</c>, same dispose order as <see cref="TerminalSession"/> had).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ConPtyTerminal : IPseudoTerminal
{
    private readonly PseudoConsole _console;
    private readonly TerminalProcess _process;
    private readonly FileStream _output;
    private readonly FileStream _input;
    private bool _disposed;

    private ConPtyTerminal(PseudoConsole console, TerminalProcess process)
    {
        _console = console;
        _process = process;
        _output = new FileStream(console.ReadPipe, FileAccess.Read);
        _input = new FileStream(console.WritePipe, FileAccess.Write);
        _process.Exited += () => Exited?.Invoke();
    }

    public static ConPtyTerminal Start(PtyStartInfo info)
    {
        var console = PseudoConsole.Create((short)info.Columns, (short)info.Rows);
        TerminalProcess process;
        try
        {
            process = new TerminalProcess(console, info.CommandLine, info.WorkingDirectory, info.Environment);
        }
        catch
        {
            console.Dispose();
            throw;
        }
        return new ConPtyTerminal(console, process);
    }

    public int ProcessId => _process.ProcessId;
    public Stream Output => _output;
    public Stream Input => _input;
    public bool HasExited => _process.HasExited;
    public event Action? Exited;

    public void Resize(int columns, int rows) => _console.Resize((short)columns, (short)rows);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _output.Dispose();
        _input.Dispose();
        _process.Dispose();
        _console.Dispose();
    }
}
