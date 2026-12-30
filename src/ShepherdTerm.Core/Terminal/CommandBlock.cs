using System.Globalization;
using System.Text;

namespace ShepherdTerm.Core.Terminal;

public enum CommandBlockState
{
    /// <summary>OSC 133;C seen: the command is running and printing output.</summary>
    Running,
    /// <summary>OSC 133;D seen (or the next prompt arrived without one).</summary>
    Finished,
}

/// <summary>
/// One command and its output (Warp-style block), recorded from shell-integration marks. Line
/// numbers are absolute (see <see cref="TerminalBuffer.LinesEvicted"/>), so they stay valid while the
/// lines scroll into history. Mutated by <see cref="CommandBlockTracker"/> under the buffer lock.
/// </summary>
public sealed class CommandBlock
{
    internal CommandBlock(long id, long promptLine) { Id = id; PromptLine = promptLine; CommandLine = promptLine; }

    public long Id { get; }
    /// <summary>Absolute line of the prompt start (OSC 133;A).</summary>
    public long PromptLine { get; internal set; }
    /// <summary>Absolute line where the command was typed (OSC 133;B).</summary>
    public long CommandLine { get; internal set; }
    internal int CommandCol { get; set; }
    internal bool HasCommandMark { get; set; }
    /// <summary>First absolute output line (the line after the command at OSC 133;C).</summary>
    public long OutputStartLine { get; internal set; } = -1;
    /// <summary>Last absolute output line, inclusive (&lt; <see cref="OutputStartLine"/> when there was no output). Only set once finished.</summary>
    public long OutputEndLine { get; internal set; } = -1;
    /// <summary>The command line as typed (the input line text between OSC 133;B and C, or OSC 633;E).</summary>
    public string Command { get; internal set; } = "";
    public int? ExitCode { get; internal set; }
    public DateTimeOffset? StartedAt { get; internal set; }
    public DateTimeOffset? FinishedAt { get; internal set; }
    public TimeSpan? Duration => StartedAt is { } s && FinishedAt is { } f ? f - s : null;
    public CommandBlockState State { get; internal set; } = CommandBlockState.Running;
    /// <summary>Output rows hidden in the rendered view (render-only; the buffer is unchanged).</summary>
    public bool IsCollapsed { get; internal set; }

    public bool IsFinished => State == CommandBlockState.Finished;
    public bool Succeeded => IsFinished && ExitCode == 0;
    public bool Failed => IsFinished && ExitCode is { } code && code != 0;
    public bool HasOutput => IsFinished && OutputEndLine >= OutputStartLine && OutputStartLine >= 0;
    public long OutputLineCount => HasOutput ? OutputEndLine - OutputStartLine + 1 : 0;
}

/// <summary>
/// Records command blocks for one pane from OSC 133 / 633 marks (A prompt, B command, C output,
/// D;exit, 633 E;command). Marks are handled while the parser runs, under the buffer lock, at the
/// cursor position where the shell printed them; every public member must be called with
/// <see cref="TerminalBuffer.SyncRoot"/> held (they take it themselves; the lock is re-entrant).
/// Work is O(1) per mark, nothing runs per output chunk. Blocks are main-screen only: marks seen
/// while the alternate screen is active (vim, less, full-screen TUIs) are ignored.
/// </summary>
public sealed class CommandBlockTracker
{
    /// <summary>Oldest blocks are dropped beyond this many.</summary>
    public const int MaxBlocks = 2000;

    private readonly TerminalBuffer _buffer;
    private readonly List<CommandBlock> _blocks = [];
    private CommandBlock? _pending;      // prompt/command marks seen, no output mark yet
    private string? _reportedCommand;    // OSC 633;E
    private long _nextId = 1;

    public CommandBlockTracker(TerminalBuffer buffer, Func<DateTimeOffset>? clock = null)
    {
        _buffer = buffer;
        Clock = clock ?? (() => DateTimeOffset.Now);
    }

    /// <summary>Time source for start/finish times (injectable for tests).</summary>
    public Func<DateTimeOffset> Clock { get; set; }

    /// <summary>Increments on every change (new/finished/dropped/collapsed block).</summary>
    public int Version { get; private set; }

    /// <summary>Recorded blocks (a command was run), oldest first.</summary>
    public IReadOnlyList<CommandBlock> Blocks => _blocks;

    /// <summary>True when the shell is at a prompt: a prompt mark is newer than the last command.</summary>
    public bool IsAtPrompt
    {
        get
        {
            lock (_buffer.SyncRoot)
                return _pending != null || (_blocks.Count > 0 && _blocks[^1].IsFinished);
        }
    }

    private long CursorLine => _buffer.LinesEvicted + _buffer.ScrollbackCount + _buffer.CursorRow;

    /// <summary>Handles one shell-integration mark (see <see cref="OscHandler.CommandMark"/>).</summary>
    public void OnMark(char marker, string? payload)
    {
        lock (_buffer.SyncRoot)
        {
            if (_buffer.IsAlternateScreen)
                return;

            switch (marker)
            {
                case 'A': OnPromptStart(); break;
                case 'B': OnCommandStart(); break;
                case 'C': OnOutputStart(); break;
                case 'D': OnFinished(payload); break;
                case 'E': _reportedCommand = ParseReportedCommand(payload); break;
            }
        }
    }

    private void OnPromptStart()
    {
        long line = CursorLine;

        // A command that never sent D ends where the next prompt starts.
        if (_blocks.Count > 0 && _blocks[^1].State == CommandBlockState.Running)
            Finish(_blocks[^1], null, line, 0);

        // Anything at or below the new prompt was overwritten (clear screen, ConPTY repaint).
        bool changed = false;
        for (int i = _blocks.Count - 1; i >= 0; i--)
        {
            var b = _blocks[i];
            if (b.PromptLine >= line)
            {
                _blocks.RemoveAt(i);
                changed = true;
                continue;
            }
            if (b.OutputEndLine >= line)
            {
                b.OutputEndLine = line - 1;
                changed = true;
            }
            else
            {
                break;
            }
        }

        _pending = new CommandBlock(_nextId++, line);
        _reportedCommand = null;
        if (changed)
            Version++;
    }

    private void OnCommandStart()
    {
        _pending ??= new CommandBlock(_nextId++, CursorLine);
        _pending.CommandLine = CursorLine;
        _pending.CommandCol = _buffer.CursorCol;
        _pending.HasCommandMark = true;
    }

    private void OnOutputStart()
    {
        var block = _pending;
        _pending = null;
        long line = CursorLine;
        int col = _buffer.CursorCol;

        string command = _reportedCommand ?? "";
        _reportedCommand = null;
        if (command.Length == 0 && block is { HasCommandMark: true })
            command = ExtractInput(block.CommandLine, block.CommandCol, line, col);
        command = command.Trim();

        // Enter on an empty prompt: nothing ran, no block.
        if (block == null || command.Length == 0)
            return;

        block.Command = command;
        // C normally arrives after the Enter's newline (cursor at column 0 of the first output
        // line); if the cursor is still on the input line, output starts on the next one.
        block.OutputStartLine = col == 0 && line > block.CommandLine ? line : line + 1;
        block.StartedAt = Clock();
        block.State = CommandBlockState.Running;
        _blocks.Add(block);
        if (_blocks.Count > MaxBlocks)
            _blocks.RemoveRange(0, _blocks.Count - MaxBlocks);
        Version++;
    }

    private void OnFinished(string? payload)
    {
        if (_blocks.Count == 0 || _blocks[^1].State != CommandBlockState.Running)
            return; // D before the first command, or after an empty Enter
        Finish(_blocks[^1], ParseExitCode(payload), CursorLine, _buffer.CursorCol);
    }

    private void Finish(CommandBlock block, int? exitCode, long cursorLine, int cursorCol)
    {
        block.ExitCode = exitCode;
        // Output that ended with a newline leaves the cursor at column 0 of the next line.
        long end = cursorCol == 0 ? cursorLine - 1 : cursorLine;
        block.OutputEndLine = Math.Max(block.OutputStartLine - 1, end);
        block.FinishedAt = Clock();
        block.State = CommandBlockState.Finished;
        Version++;
    }

    /// <summary>Exit code from a D payload ("0", "1;aid=…"); null when absent or not a number.</summary>
    public static int? ParseExitCode(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return null;
        var head = payload.Split(';', 2)[0].Trim();
        return int.TryParse(head, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code) ? code : null;
    }

    /// <summary>OSC 633;E;&lt;command&gt;[;nonce]: '\' escapes, "\x3b" is ';' and "\\" is '\'.</summary>
    public static string? ParseReportedCommand(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
            return null;
        var sb = new StringBuilder(payload.Length);
        for (int i = 0; i < payload.Length; i++)
        {
            char c = payload[i];
            if (c == ';')
                break;
            if (c == '\\' && i + 1 < payload.Length)
            {
                if (payload[i + 1] == '\\') { sb.Append('\\'); i++; continue; }
                if (payload[i + 1] == 'x' && i + 3 < payload.Length &&
                    int.TryParse(payload.AsSpan(i + 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
                {
                    sb.Append((char)hex);
                    i += 3;
                    continue;
                }
            }
            sb.Append(c);
        }
        var text = sb.ToString();
        return text.Trim().Length == 0 ? null : text;
    }

    /// <summary>
    /// A command made safe to type back at the prompt ("Re-run", never followed by Enter): control
    /// characters (ESC, Ctrl+letters, …) are dropped and line breaks/tabs become spaces, so the text
    /// can't run anything or smuggle key sequences. Other characters are kept as they are.
    /// </summary>
    public static string SanitizeForRetype(string? command)
    {
        if (string.IsNullOrEmpty(command))
            return "";
        var sb = new StringBuilder(command.Length);
        foreach (var c in command)
        {
            if (c is '\n' or '\r' or '\t')
                sb.Append(' ');
            else if (!char.IsControl(c) && c is not ('\u2028' or '\u2029'))
                sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    /// <summary>Drops blocks whose lines were all evicted from the scrollback.</summary>
    public void Prune()
    {
        lock (_buffer.SyncRoot)
        {
            if (_buffer.IsAlternateScreen || _blocks.Count == 0)
                return;
            long first = _buffer.LinesEvicted;
            int drop = 0;
            while (drop < _blocks.Count && _blocks[drop].IsFinished && EndLine(_blocks[drop]) < first)
                drop++;
            if (drop > 0)
            {
                _blocks.RemoveRange(0, drop);
                Version++;
            }
        }
    }

    /// <summary>Forgets all blocks (the pane was cleared).</summary>
    public void Clear()
    {
        lock (_buffer.SyncRoot)
        {
            _blocks.Clear();
            _pending = null;
            Version++;
        }
    }

    /// <summary>Last absolute line of a block: its output end, or the cursor line while it runs.</summary>
    public long EndLine(CommandBlock block)
    {
        lock (_buffer.SyncRoot)
        {
            if (block.State == CommandBlockState.Running)
                return Math.Max(block.CommandLine, _buffer.IsAlternateScreen ? block.OutputStartLine : CursorLine);
            return Math.Max(block.CommandLine, block.OutputEndLine);
        }
    }

    /// <summary>The block containing an absolute line (prompt through output), or null.</summary>
    public CommandBlock? FindAt(long line)
    {
        lock (_buffer.SyncRoot)
        {
            for (int i = _blocks.Count - 1; i >= 0; i--)
            {
                var b = _blocks[i];
                if (line > EndLine(b))
                    return null;
                if (line >= b.PromptLine)
                    return b;
            }
            return null;
        }
    }

    /// <summary>Adds the blocks overlapping absolute lines [first, last] to <paramref name="into"/>, oldest first.</summary>
    public void CopyOverlapping(long first, long last, List<CommandBlock> into)
    {
        lock (_buffer.SyncRoot)
        {
            int start = _blocks.Count;
            while (start > 0 && EndLine(_blocks[start - 1]) >= first)
                start--;
            for (int i = start; i < _blocks.Count && _blocks[i].PromptLine <= last; i++)
                into.Add(_blocks[i]);
        }
    }

    /// <summary>The newest block starting above <paramref name="line"/>, or null.</summary>
    public CommandBlock? PreviousBefore(long line)
    {
        lock (_buffer.SyncRoot)
        {
            for (int i = _blocks.Count - 1; i >= 0; i--)
                if (_blocks[i].PromptLine < line)
                    return _blocks[i];
            return null;
        }
    }

    /// <summary>The oldest block starting below <paramref name="line"/>, or null.</summary>
    public CommandBlock? NextAfter(long line)
    {
        lock (_buffer.SyncRoot)
        {
            foreach (var b in _blocks)
                if (b.PromptLine > line)
                    return b;
            return null;
        }
    }

    /// <summary>The most recent finished block, or null.</summary>
    public CommandBlock? LastFinished
    {
        get
        {
            lock (_buffer.SyncRoot)
            {
                for (int i = _blocks.Count - 1; i >= 0; i--)
                    if (_blocks[i].IsFinished)
                        return _blocks[i];
                return null;
            }
        }
    }

    /// <summary>
    /// Collapse is offered only for finished blocks whose output is entirely in the scrollback: the
    /// live screen (cursor, mouse reporting, ConPTY's absolute positions) is never remapped.
    /// </summary>
    public bool CanCollapse(CommandBlock block)
    {
        lock (_buffer.SyncRoot)
        {
            return !_buffer.IsAlternateScreen && block.HasOutput
                && block.OutputEndLine < _buffer.LinesEvicted + _buffer.ScrollbackCount
                && block.OutputEndLine >= _buffer.LinesEvicted;
        }
    }

    /// <summary>Collapses/expands a block's output (render-only). Returns false when not allowed.</summary>
    public bool SetCollapsed(CommandBlock block, bool collapsed)
    {
        lock (_buffer.SyncRoot)
        {
            if (collapsed && !CanCollapse(block))
                return false;
            if (block.IsCollapsed != collapsed)
            {
                block.IsCollapsed = collapsed;
                Version++;
            }
            return true;
        }
    }

    /// <summary>The block's output as text (lines evicted from the scrollback are skipped); null on the alternate screen.</summary>
    public string? GetOutputText(CommandBlock block)
    {
        lock (_buffer.SyncRoot)
        {
            if (_buffer.IsAlternateScreen)
                return null;
            long end = block.IsFinished ? block.OutputEndLine : CursorLine;
            if (block.OutputStartLine < 0 || end < block.OutputStartLine)
                return "";

            var lines = new List<string>();
            for (long line = Math.Max(block.OutputStartLine, _buffer.LinesEvicted); line <= end; line++)
            {
                var cells = GetLineCells(line);
                if (cells == null)
                    break;
                lines.Add(CellsToText(cells, 0, cells.Length).TrimEnd());
            }
            while (lines.Count > 0 && lines[^1].Length == 0)
                lines.RemoveAt(lines.Count - 1);
            return string.Join("\n", lines);
        }
    }

    /// <summary>Command plus output, as shown ("command\noutput").</summary>
    public string? GetCommandAndOutputText(CommandBlock block)
    {
        var output = GetOutputText(block);
        if (output == null)
            return null;
        return output.Length == 0 ? block.Command : block.Command + "\n" + output;
    }

    /// <summary>Output of the most recent finished command (command palette), or null.</summary>
    public string? GetLastOutputText()
    {
        lock (_buffer.SyncRoot)
            return LastFinished is { } b ? GetOutputText(b) : null;
    }

    /// <summary>Cells of an absolute main-screen line (scrollback or screen), or null if evicted / not there.</summary>
    private TerminalCell[]? GetLineCells(long line)
    {
        long index = line - _buffer.LinesEvicted;
        if (index < 0)
            return null;
        int scrollback = _buffer.ScrollbackCount;
        if (index < scrollback)
            return _buffer.GetScrollbackLine((int)index);
        long row = index - scrollback;
        return row < _buffer.Rows ? _buffer.GetLine((int)row) : null;
    }

    private static string CellsToText(TerminalCell[] cells, int from, int to)
    {
        var sb = new StringBuilder(Math.Max(0, to - from));
        for (int c = Math.Max(0, from); c < Math.Min(to, cells.Length); c++)
            TerminalBuffer.AppendCellText(sb, cells[c]);
        return sb.ToString();
    }

    /// <summary>
    /// The input line text from the command mark to the cursor at the output mark. Rows that are
    /// filled to the last column are joined without a newline (soft wraps); on the first row a
    /// right-aligned prompt segment (oh-my-posh rprompt) after a wide gap is cut off.
    /// </summary>
    private string ExtractInput(long startLine, int startCol, long endLine, int endCol)
    {
        var sb = new StringBuilder();
        bool previousFull = false;
        for (long line = startLine; line <= endLine; line++)
        {
            if (line == endLine && endCol == 0 && line > startLine)
                break;
            var cells = GetLineCells(line);
            if (cells == null)
                continue;

            int from = line == startLine ? startCol : 0;
            int to = line == endLine ? Math.Max(from, endCol) : cells.Length;
            if (line == endLine && line == startLine && endCol <= startCol)
                to = cells.Length; // C arrived before the cursor moved: take the whole line
            if (line == startLine)
                to = CutRightPrompt(cells, from, to);

            if (line > startLine && !previousFull)
                sb.Append('\n');
            sb.Append(CellsToText(cells, from, to).TrimEnd());
            previousFull = cells.Length > 0 && !IsBlank(cells[^1]);
        }
        return sb.ToString();
    }

    // A '\0' cell of width 0 is the right half of a wide character, not a blank.
    private static bool IsBlank(TerminalCell cell) => cell.Character == ' ' || (cell.Character == '\0' && cell.Width != 0);

    private static int CutRightPrompt(TerminalCell[] cells, int from, int to)
    {
        to = Math.Min(to, cells.Length);
        int last = to - 1;
        while (last >= from && IsBlank(cells[last]))
            last--;
        if (last < cells.Length - 3)
            return to; // nothing right-aligned at the edge

        int gap = 0;
        for (int c = last; c >= from; c--)
        {
            if (IsBlank(cells[c]))
            {
                if (++gap >= 4)
                {
                    // Make sure there is a command before the gap.
                    int before = c - 1;
                    while (before >= from && IsBlank(cells[before]))
                        before--;
                    return before >= from ? c : to;
                }
            }
            else
            {
                gap = 0;
            }
        }
        return to;
    }
}
