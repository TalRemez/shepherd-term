using System.IO.Pipes;
using System.Text;
using System.Diagnostics;
using ShepherdTerm.Core.IPC;
using Microsoft.Win32.SafeHandles;

namespace ShepherdTerm.Core.Terminal;

/// <summary>
/// A complete terminal session: ConPTY process + VT parser + buffer + OSC handling.
/// This is the main class that WPF controls interact with.
/// </summary>
public sealed class TerminalSession : IDisposable
{
    private PseudoConsole? _console;
    private TerminalProcess? _process;
    private readonly VtParser _parser;
    private readonly OscHandler _oscHandler;
    private FileStream? _readStream;
    private FileStream? _writeStream;
    private Thread? _readThread;
    private volatile bool _disposed;
    private volatile bool _daemonWriteLogged;
    private volatile bool _localWriteNullLogged;
    private readonly object _lock;

    // Events raised by the parser (title, cwd, bell, ...) are queued while the lock is held and
    // raised after it is released, so a handler that blocks on the UI thread (Dispatcher.Invoke)
    // can never deadlock against a UI-thread reader waiting for the lock.
    private readonly List<Action> _pendingEvents = [];

    public TerminalBuffer Buffer { get; }

    /// <summary>Command blocks recorded from OSC 133 / 633 marks (main screen only). Use under <see cref="SyncRoot"/>.</summary>
    public CommandBlockTracker Blocks { get; }

    /// <summary>
    /// Lock guarding <see cref="Buffer"/>. Every mutation (output parsing, resize, snapshot
    /// restore) happens while holding it; readers on other threads (the renderer, selection,
    /// search) must hold it while reading cells/cursor state. Keep the critical section short:
    /// copy what you need, release, then do expensive work. Never call Dispatcher.Invoke (or
    /// anything that waits on another thread) while holding it. Same object as
    /// <see cref="TerminalBuffer.SyncRoot"/>.
    /// </summary>
    public object SyncRoot => _lock;
    public string PaneId { get; }
    public string? Title { get; private set; }
    public string? WorkingDirectory { get; set; }
    public bool IsRunning => _process != null && !_process.HasExited;
    public int? ProcessId => _process?.ProcessId;

    /// <summary>The shell's process id when the daemon owns it (reported by newer daemons; null otherwise).</summary>
    public int? RemoteProcessId { get; set; }

    /// <summary>The shell's process id, local or daemon-owned (null when unknown).</summary>
    public int? ShellProcessId => _process?.ProcessId ?? RemoteProcessId;

    /// <summary>
    /// How many prompts the shell has drawn (see <see cref="OscHandler.PromptDrawn"/>). Stays 0
    /// without shell integration. Increases on the read thread as the output is parsed.
    /// </summary>
    public long PromptCount => Interlocked.Read(ref _promptCount);
    private long _promptCount;

    // Daemon-mode delegates: when set, Write/Resize route through these instead of local ConPTY
    public Func<byte[], Task>? DaemonWrite { get; set; }
    public Func<int, int, Task>? DaemonResize { get; set; }

    // Events
    public event Action? OutputReceived;
    public event Action? ProcessExited;
    public event Action<string>? TitleChanged;
    public event Action<string>? WorkingDirectoryChanged;
    public event Action<string, string?, string>? NotificationReceived;
    public event Action<char, string?>? ShellPromptMarker;
    public event Action? Redraw;
    public event Action? BellReceived;
    public event Action<byte[]>? RawOutputReceived;
    /// <summary>The shell drew a prompt (<see cref="OscHandler.PromptDrawn"/>), raised after the lock.</summary>
    public event Action? PromptDrawn;
    /// <summary>OSC 9;4 progress (state, percent), raised after the lock.</summary>
    public event Action<int, int>? ProgressChanged;

    public TerminalSession(string paneId, int cols = 120, int rows = 30)
    {
        PaneId = paneId;
        Buffer = new TerminalBuffer(cols, rows);
        _lock = Buffer.SyncRoot;
        Blocks = new CommandBlockTracker(Buffer);
        _parser = new VtParser();
        _oscHandler = new OscHandler();
        WireParser();
    }

    private void WireParser()
    {
        _parser.OnPrint = c => Buffer.WriteChar(c);

        _parser.OnExecute = b =>
        {
            switch (b)
            {
                case 0x07: // BEL
                    QueueEvent(() => BellReceived?.Invoke());
                    break;
                case 0x08: // BS (Backspace)
                    Buffer.Backspace();
                    break;
                case 0x09: // HT (Tab)
                    Buffer.Tab();
                    break;
                case 0x0A: // LF (Line Feed)
                case 0x0B: // VT (Vertical Tab)
                case 0x0C: // FF (Form Feed)
                    Buffer.LineFeed();
                    break;
                case 0x0D: // CR (Carriage Return)
                    Buffer.CarriageReturn();
                    break;
                case 0x0E: // SO (Shift Out) - invoke G1
                    Buffer.ShiftOut();
                    break;
                case 0x0F: // SI (Shift In) - invoke G0
                    Buffer.ShiftIn();
                    break;
            }
        };

        _parser.OnCsiDispatch = (parameters, final, qualifier) =>
        {
            HandleCsi(parameters, final, qualifier);
        };

        WireEscDispatch();

        _parser.OnOscDispatch = osc =>
        {
            _oscHandler.Handle(osc);
        };

        _oscHandler.TitleChanged += title =>
        {
            Title = title;
            QueueEvent(() => TitleChanged?.Invoke(title));
        };

        _oscHandler.WorkingDirectoryChanged += dir =>
        {
            WorkingDirectory = dir;
            QueueEvent(() => WorkingDirectoryChanged?.Invoke(dir));
        };

        _oscHandler.NotificationReceived += (title, subtitle, body) =>
        {
            QueueEvent(() => NotificationReceived?.Invoke(title, subtitle, body));
        };

        _oscHandler.ShellPromptMarker += (marker, payload) =>
        {
            QueueEvent(() => ShellPromptMarker?.Invoke(marker, payload));
        };

        // Runs inside the parser (lock held, cursor where the mark was printed): O(1) bookkeeping.
        _oscHandler.CommandMark += Blocks.OnMark;

        _oscHandler.PromptDrawn += () =>
        {
            Interlocked.Increment(ref _promptCount);
            QueueEvent(() => PromptDrawn?.Invoke());
        };

        _oscHandler.ProgressChanged += (state, progress) =>
            QueueEvent(() => ProgressChanged?.Invoke(state, progress));
    }

    /// <summary>
    /// Starts the terminal process.
    /// </summary>
    /// <param name="environment">Extra environment variables for the shell (see <see cref="StermPaneEnvironment"/>).</param>
    public void Start(string? command = null, string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        var fallbackDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(fallbackDirectory))
            fallbackDirectory = Environment.CurrentDirectory;

        var effectiveWorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
            ? fallbackDirectory
            : workingDirectory;

        WorkingDirectory = effectiveWorkingDirectory;

        lock (_lock)
        {
            _console = PseudoConsole.Create((short)Buffer.Cols, (short)Buffer.Rows);
            _process = new TerminalProcess(_console, command, effectiveWorkingDirectory, environment);

            _readStream = new FileStream(_console.ReadPipe, FileAccess.Read);
            _writeStream = new FileStream(_console.WritePipe, FileAccess.Write);

            _process.Exited += () =>
            {
                ProcessExited?.Invoke();
            };

            _readThread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = $"Terminal-Read-{PaneId}",
            };
            _readThread.Start();
        }

        if (!string.IsNullOrWhiteSpace(WorkingDirectory))
            WorkingDirectoryChanged?.Invoke(WorkingDirectory);
    }

    private void ReadLoop()
    {
        var buffer = new byte[4096];
        try
        {
            while (!_disposed && _readStream != null)
            {
                int bytesRead = _readStream.Read(buffer, 0, buffer.Length);
                if (bytesRead == 0) break;

                var chunk = buffer.AsSpan(0, bytesRead).ToArray();

                ParseLocked(chunk);

                RawOutputReceived?.Invoke(chunk);
                OutputReceived?.Invoke();
                Redraw?.Invoke();
            }
        }
        catch (IOException) when (_disposed)
        {
            // Expected on shutdown
        }
        catch (ObjectDisposedException)
        {
            // Expected on shutdown
        }
    }

    /// <summary>
    /// Writes raw input (keyboard data) to the terminal process.
    /// </summary>
    public void Write(string text)
    {
        if (_disposed) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        Write(bytes);
    }

    /// <summary>
    /// Writes raw bytes to the terminal process.
    /// </summary>
    public void Write(byte[] data)
    {
        if (_disposed) return;

        // Daemon mode: forward to daemon instead of local ConPTY
        if (DaemonWrite != null)
        {
            if (!_daemonWriteLogged)
            {
                _daemonWriteLogged = true;
                DaemonClient.LogDaemon($"[TerminalSession:{PaneId}] First DaemonWrite ({data.Length} bytes)");
            }
            _ = DaemonWrite(data);
            return;
        }

        if (_writeStream == null)
        {
            if (!_localWriteNullLogged)
            {
                _localWriteNullLogged = true;
                DaemonClient.LogDaemon($"[TerminalSession:{PaneId}] Write called but _writeStream is null (no ConPTY started)");
            }
            return;
        }
        try
        {
            _writeStream.Write(data, 0, data.Length);
            _writeStream.Flush();
        }
        catch (IOException) when (_disposed)
        {
            // Expected during shutdown
        }
    }

    /// <summary>
    /// Resizes the terminal.
    /// </summary>
    public void Resize(int cols, int rows)
    {
        if (_disposed) return;

        cols = Math.Max(1, cols);
        rows = Math.Max(1, rows);

        lock (_lock)
        {
            Buffer.Resize(cols, rows);

            if (DaemonResize == null)
                _console?.Resize((short)cols, (short)rows);
        }

        // Daemon mode: forward resize to daemon (outside the lock: it is a foreign callback).
        if (DaemonResize != null)
            _ = DaemonResize(cols, rows);

        Redraw?.Invoke();
    }

    /// <summary>
    /// Feeds raw VT output bytes through the parser into the buffer.
    /// Used by daemon-backed sessions to receive output from the daemon.
    /// </summary>
    public void FeedOutput(byte[] data)
    {
        if (_disposed) return;

        ParseLocked(data);

        // Same as the ConPTY read loop, so raw-output watchers (Teams follow-ups) see daemon output too.
        RawOutputReceived?.Invoke(data);
        OutputReceived?.Invoke();
        Redraw?.Invoke();
    }

    /// <summary>
    /// Feeds bytes to the parser under the buffer lock, then raises any events the parser
    /// produced after the lock is released.
    /// </summary>
    private void ParseLocked(byte[] data)
    {
        Action[]? events = null;
        lock (_lock)
        {
            try
            {
                _parser.Feed(data);
            }
            catch (Exception ex)
            {
                // Never let malformed/edge VT sequences crash the app.
                Debug.WriteLine($"[TerminalSession:{PaneId}] VT parse error: {ex}");
            }

            if (_pendingEvents.Count > 0)
            {
                events = _pendingEvents.ToArray();
                _pendingEvents.Clear();
            }
        }

        if (events == null)
            return;

        foreach (var raise in events)
        {
            try
            {
                raise();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TerminalSession:{PaneId}] event handler error: {ex}");
            }
        }
    }

    /// <summary>Queues an event raised from inside the parser (lock held) for after the lock.</summary>
    private void QueueEvent(Action raise) => _pendingEvents.Add(raise);

    /// <summary>
    /// Copies the visible viewport (plus cursor state) into <paramref name="target"/> under the
    /// buffer lock. See <see cref="TerminalBuffer.CopyViewport"/>.
    /// </summary>
    public void CopyViewport(TerminalViewport target, int scrollOffset, int viewRows, int viewCols)
    {
        lock (_lock)
        {
            Buffer.CopyViewport(target, scrollOffset, viewRows, viewCols);
        }
    }

    public TerminalBufferSnapshot CreateBufferSnapshot(int maxScrollbackLines = 3000)
    {
        lock (_lock)
        {
            return Buffer.CreateSnapshot(maxScrollbackLines);
        }
    }

    public void RestoreBufferSnapshot(TerminalBufferSnapshot snapshot)
    {
        if (_disposed) return;

        lock (_lock)
        {
            Buffer.RestoreSnapshot(snapshot);
        }

        Redraw?.Invoke();
    }

    private void HandleCsi(List<int> parameters, char final, string qualifier)
    {
        int Param(int index, int defaultValue = 0) =>
            index < parameters.Count && parameters[index] != 0 ? parameters[index] : defaultValue;

        // Split the qualifier into a private marker (? > = <) and intermediate bytes.
        char prefix = qualifier.Length > 0 && qualifier[0] is '?' or '>' or '=' or '<' ? qualifier[0] : '\0';
        string intermediates = prefix != '\0' ? qualifier[1..] : qualifier;

        if (qualifier.Length == 0)
        {
            HandlePlainCsi(parameters, final);
            return;
        }

        if (prefix == '?' && intermediates.Length == 0)
        {
            switch (final)
            {
                case 'h': // DECSET
                    HandleMode(parameters, true, isPrivate: true);
                    break;
                case 'l': // DECRST
                    HandleMode(parameters, false, isPrivate: true);
                    break;
                case 'J': // DECSED — selective erase, treated as ED
                    Buffer.EraseInDisplay(Param(0));
                    break;
                case 'K': // DECSEL — selective erase, treated as EL
                    Buffer.EraseInLine(Param(0));
                    break;
                case 'n' when DaemonWrite == null && Param(0) == 6: // DECXCPR
                    Write($"\x1b[?{Buffer.ReportedCursorRow + 1};{Buffer.CursorCol + 1}R");
                    break;
            }
            return;
        }

        if (prefix == '>' && intermediates.Length == 0 && final == 'c')
        {
            // DA2 — Secondary Device Attributes (VT220-ish, firmware version 10).
            if (DaemonWrite == null && Param(0) == 0)
                Write("\x1b[>1;10;0c");
            return;
        }

        if (prefix == '\0' && intermediates == " " && final == 'q')
        {
            // DECSCUSR — cursor style
            Buffer.CursorStyle = Param(0);
            return;
        }

        if (prefix == '\0' && intermediates == "!" && final == 'p')
        {
            // DECSTR — soft terminal reset
            Buffer.SoftReset();
            return;
        }

        // Any other prefixed or intermediate sequence (XTMODKEYS, kitty keyboard, DECRQM,
        // DECCARA, SL/SR, ...) is not supported and must not run the plain command.
    }

    private void HandlePlainCsi(List<int> parameters, char final)
    {
        int Param(int index, int defaultValue = 0) =>
            index < parameters.Count && parameters[index] != 0 ? parameters[index] : defaultValue;

        switch (final)
        {
            // Cursor movement
            case 'A': // CUU — Cursor Up
                Buffer.MoveCursorUp(Param(0, 1));
                break;
            case 'B': // CUD — Cursor Down
            case 'e': // VPR — Vertical Position Relative
                Buffer.MoveCursorDown(Param(0, 1));
                break;
            case 'C': // CUF — Cursor Forward
            case 'a': // HPR — Horizontal Position Relative
                Buffer.MoveCursorForward(Param(0, 1));
                break;
            case 'D': // CUB — Cursor Backward
                Buffer.MoveCursorBackward(Param(0, 1));
                break;
            case 'E': // CNL — Cursor Next Line
                Buffer.CarriageReturn();
                Buffer.MoveCursorDown(Param(0, 1));
                break;
            case 'F': // CPL — Cursor Previous Line
                Buffer.CarriageReturn();
                Buffer.MoveCursorUp(Param(0, 1));
                break;
            case 'G': // CHA — Cursor Horizontal Absolute
            case '`': // HPA — Horizontal Position Absolute
                Buffer.SetCursorColumn(Param(0, 1) - 1);
                break;
            case 'H': // CUP — Cursor Position
            case 'f': // HVP — Horizontal Vertical Position
                Buffer.SetCursorPosition(Param(0, 1) - 1, Param(1, 1) - 1);
                break;
            case 'd': // VPA — Vertical Position Absolute
                Buffer.SetCursorRow(Param(0, 1) - 1);
                break;

            // Tabs
            case 'I': // CHT — Cursor Horizontal Forward Tabulation
                Buffer.Tab(Param(0, 1));
                break;
            case 'Z': // CBT — Cursor Backward Tabulation
                Buffer.BackTab(Param(0, 1));
                break;
            case 'g': // TBC — Tab Clear
                Buffer.ClearTabStop(Param(0));
                break;

            // Erase
            case 'J': // ED — Erase in Display
                Buffer.EraseInDisplay(Param(0));
                break;
            case 'K': // EL — Erase in Line
                Buffer.EraseInLine(Param(0));
                break;
            case 'X': // ECH — Erase Characters
                Buffer.EraseChars(Param(0, 1));
                break;

            // Insert/Delete
            case 'L': // IL — Insert Lines
                Buffer.InsertLines(Param(0, 1));
                break;
            case 'M': // DL — Delete Lines
                Buffer.DeleteLines(Param(0, 1));
                break;
            case '@': // ICH — Insert Characters
                Buffer.InsertChars(Param(0, 1));
                break;
            case 'P': // DCH — Delete Characters
                Buffer.DeleteChars(Param(0, 1));
                break;
            case 'b': // REP — Repeat preceding graphic character
                Buffer.RepeatLastChar(Param(0, 1));
                break;

            // Scroll
            case 'S': // SU — Scroll Up
                Buffer.ScrollUp(Param(0, 1));
                break;
            case 'T': // SD — Scroll Down (only the 1-parameter form; 5 params = mouse tracking)
                if (parameters.Count <= 1)
                    Buffer.ScrollDown(Param(0, 1));
                break;

            // Scroll region
            case 'r': // DECSTBM — Set Top and Bottom Margins (invalid ranges are ignored)
                Buffer.SetMargins(Param(0, 1) - 1, Param(1, Buffer.Rows) - 1);
                break;

            // SGR — Select Graphic Rendition
            case 'm':
                HandleSgr(parameters);
                break;

            // Mode set/reset
            case 'h': // SM
                HandleMode(parameters, true, isPrivate: false);
                break;
            case 'l': // RM
                HandleMode(parameters, false, isPrivate: false);
                break;

            // Cursor save/restore
            case 's': // SCOSC — Save Cursor Position
                Buffer.SaveCursor();
                break;
            case 'u': // SCORC — Restore Cursor Position
                Buffer.RestoreCursor();
                break;

            // Device status
            // In daemon mode the daemon's own session parses the same output and answers
            // queries itself; replying here too would send the shell a duplicate response.
            case 'n' when DaemonWrite != null:
            case 'c' when DaemonWrite != null:
                break;

            case 'n': // DSR — Device Status Report
                if (Param(0) == 5)
                {
                    // Operating status: OK
                    Write("\x1b[0n");
                }
                else if (Param(0) == 6)
                {
                    // CPR — Cursor Position Report
                    Write($"\x1b[{Buffer.ReportedCursorRow + 1};{Buffer.CursorCol + 1}R");
                }
                break;

            case 'c': // DA — Device Attributes
                if (Param(0) == 0)
                    Write("\x1b[?1;0c");
                break;
        }
    }

    /// <summary>
    /// Wires ESC dispatch. OnEscSequence fires for every escape, with intermediates
    /// (e.g. "(" for ESC ( 0, "#" for ESC # 8) so they aren't mistaken for the bare final.
    /// </summary>
    private void WireEscDispatch()
    {
        _parser.OnEscSequence = (intermediates, final) => HandleEscSequence(intermediates, (char)final);
    }

    /// <summary>
    /// Executes an ESC sequence given its intermediate bytes and final character.
    /// </summary>
    public void HandleEscSequence(string intermediates, char final)
    {
        if (intermediates.Length == 0)
        {
            switch (final)
            {
                case '7': // DECSC — Save Cursor
                    Buffer.SaveCursor();
                    break;
                case '8': // DECRC — Restore Cursor
                    Buffer.RestoreCursor();
                    break;
                case 'M': // RI — Reverse Index
                    Buffer.ReverseLineFeed();
                    break;
                case 'D': // IND — Index (line feed)
                    Buffer.LineFeed();
                    break;
                case 'E': // NEL — Next Line
                    Buffer.NewLine();
                    break;
                case 'H': // HTS — Horizontal Tab Set
                    Buffer.SetTabStop();
                    break;
                case 'c': // RIS — Full Reset
                    Buffer.Reset();
                    break;
            }
            return;
        }

        if (intermediates.Length != 1)
            return;

        switch (intermediates[0])
        {
            case '(': // G0 designation
                Buffer.DesignateCharset(0, final);
                break;
            case ')': // G1 designation
                Buffer.DesignateCharset(1, final);
                break;
            case '#' when final == '8': // DECALN — Screen Alignment Test
                Buffer.ScreenAlignmentTest();
                break;
        }
    }

    private void HandleSgr(List<int> parameters)
    {
        if (parameters.Count == 0)
        {
            Buffer.CurrentAttribute = TerminalAttribute.Default;
            return;
        }

        var attr = Buffer.CurrentAttribute;
        int i = 0;
        while (i < parameters.Count)
        {
            int code = parameters[i];
            switch (code)
            {
                case 0: attr = TerminalAttribute.Default; break;
                case 1: attr.Flags |= CellFlags.Bold; break;
                case 2: attr.Flags |= CellFlags.Dim; break;
                case 3: attr.Flags |= CellFlags.Italic; break;
                case 4: attr.Flags |= CellFlags.Underline; break;
                case 5: attr.Flags |= CellFlags.Blink; break;
                case 6: attr.Flags |= CellFlags.Blink; break; // rapid blink
                case 7: attr.Flags |= CellFlags.Inverse; break;
                case 8: attr.Flags |= CellFlags.Hidden; break;
                case 9: attr.Flags |= CellFlags.Strikethrough; break;
                case 21: attr.Flags |= CellFlags.Underline; break; // double underline (ECMA-48)
                case 22: attr.Flags &= ~(CellFlags.Bold | CellFlags.Dim); break;
                case 23: attr.Flags &= ~CellFlags.Italic; break;
                case 24: attr.Flags &= ~CellFlags.Underline; break;
                case 25: attr.Flags &= ~CellFlags.Blink; break;
                case 27: attr.Flags &= ~CellFlags.Inverse; break;
                case 28: attr.Flags &= ~CellFlags.Hidden; break;
                case 29: attr.Flags &= ~CellFlags.Strikethrough; break;

                // Foreground colors
                case >= 30 and <= 37:
                    attr.Foreground = TerminalColor.FromPalette(code - 30);
                    break;
                case 38: // Extended foreground
                    i = ParseExtendedColor(parameters, i, out var fg);
                    attr.Foreground = fg;
                    continue;
                case 39: attr.Foreground = TerminalColor.Default; break;

                // Background colors
                case >= 40 and <= 47:
                    attr.Background = TerminalColor.FromPalette(code - 40);
                    break;
                case 48: // Extended background
                    i = ParseExtendedColor(parameters, i, out var bg);
                    attr.Background = bg;
                    continue;
                case 49: attr.Background = TerminalColor.Default; break;

                // Underline color (not rendered): consume its arguments.
                case 58:
                    i = ParseExtendedColor(parameters, i, out _);
                    continue;
                case 59: break;

                // Bright foreground
                case >= 90 and <= 97:
                    attr.Foreground = TerminalColor.FromPalette(code - 90 + 8);
                    break;

                // Bright background
                case >= 100 and <= 107:
                    attr.Background = TerminalColor.FromPalette(code - 100 + 8);
                    break;
            }
            i++;
        }
        Buffer.CurrentAttribute = attr;
    }

    private static int ParseExtendedColor(List<int> parameters, int index, out TerminalColor color)
    {
        color = TerminalColor.Default;
        if (index + 1 >= parameters.Count)
            return index + 1;

        int type = parameters[index + 1];
        switch (type)
        {
            case 5: // 256-color: 38;5;N
                if (index + 2 < parameters.Count)
                {
                    color = TerminalColor.FromPalette(parameters[index + 2]);
                    return index + 3;
                }
                return index + 2;

            case 2: // Truecolor: 38;2;R;G;B
                if (index + 4 < parameters.Count)
                {
                    color = TerminalColor.FromRgb(
                        (byte)Math.Clamp(parameters[index + 2], 0, 255),
                        (byte)Math.Clamp(parameters[index + 3], 0, 255),
                        (byte)Math.Clamp(parameters[index + 4], 0, 255));
                    return index + 5;
                }
                return index + 2;

            default:
                return index + 1;
        }
    }

    private void HandleMode(List<int> parameters, bool set, bool isPrivate)
    {
        foreach (int param in parameters)
        {
            if (isPrivate)
            {
                switch (param)
                {
                    case 1: // DECCKM -- Cursor Keys Mode
                        Buffer.ApplicationCursorKeys = set;
                        break;
                    case 6: // DECOM — Origin Mode (homes the cursor)
                        Buffer.SetOriginMode(set);
                        break;
                    case 1048: // Save/restore cursor
                        if (set)
                            Buffer.SaveCursor();
                        else
                            Buffer.RestoreCursor();
                        break;
                    case 7: // DECAWM — Auto-wrap Mode
                        Buffer.AutoWrapMode = set;
                        break;
                    case 25: // DECTCEM — Text Cursor Enable Mode
                        Buffer.CursorVisible = set;
                        break;
                    case 1049: // Alternate screen buffer
                        if (set)
                        {
                            Buffer.SwitchToAlternateScreen();
                        }
                        else
                        {
                            Buffer.SwitchToMainScreen();
                        }
                        break;
                    case 47: // Alternate screen (older)
                    case 1047: // Alternate screen (xterm)
                        if (set)
                            Buffer.SwitchToAlternateScreen();
                        else
                            Buffer.SwitchToMainScreen();
                        break;
                    case 2004: // Bracketed paste mode
                        Buffer.BracketedPasteMode = set;
                        break;
                    case 1000: // Normal mouse tracking
                        Buffer.MouseTrackingNormal = set;
                        break;
                    case 1002: // Button-event mouse tracking
                        Buffer.MouseTrackingButton = set;
                        break;
                    case 1003: // Any-event mouse tracking
                        Buffer.MouseTrackingAny = set;
                        break;
                    case 1006: // SGR extended mouse reporting
                        Buffer.MouseSgrExtended = set;
                        break;
                }
            }
            else
            {
                switch (param)
                {
                    case 4: // IRM — Insert/Replace Mode
                        Buffer.InsertMode = set;
                        break;
                }
            }
        }
    }

    /// <summary>
    /// Shows <paramref name="text"/> dimmed on the blank row below the cursor, in this buffer only:
    /// nothing is sent to the shell. The cursor and every other cell stay put, so the buffer stays
    /// aligned with ConPTY's screen (which doesn't know about the line and simply overwrites it once
    /// output reaches that row). Writing it through the parser instead could land inside a sequence
    /// the read thread split across chunks, and moving the cursor would shift ConPTY's absolute
    /// cursor positions by a row. Returns false when there is no blank row below the cursor (or the
    /// alternate screen is active); the text is cut at the pane width.
    /// </summary>
    public bool WriteLocalNotice(string text)
    {
        if (_disposed || string.IsNullOrEmpty(text)) return false;

        lock (_lock)
        {
            if (Buffer.IsAlternateScreen) return false;
            int row = Buffer.CursorRow + 1;
            if (row >= Buffer.Rows) return false;
            for (int c = 0; c < Buffer.Cols; c++)
            {
                var cell = Buffer.CellAt(row, c);
                if (cell.Character is not (' ' or '\0') || cell.Combining != null)
                    return false;
            }

            var attr = TerminalAttribute.Default;
            attr.Flags = CellFlags.Dim;
            int col = 0;
            foreach (var ch in text)
            {
                if (col >= Buffer.Cols) break;
                // One cell per character: anything wide, combining or outside the BMP becomes '?'.
                var safe = char.IsSurrogate(ch) || char.IsControl(ch) || CharWidth.Of(ch) != 1 ? '?' : ch;
                Buffer.SetChar(row, col++, safe, attr);
            }
        }

        Redraw?.Invoke();
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _readStream?.Dispose();
        _writeStream?.Dispose();
        _process?.Dispose();
        _console?.Dispose();
    }
}
