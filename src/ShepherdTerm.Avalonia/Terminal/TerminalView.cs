using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.Rendering;

namespace ShepherdTerm.Avalonia.Terminal;

/// <summary>
/// A terminal pane: keyboard/mouse input, scrollback view state and render scheduling on the UI
/// thread; drawing on the render thread through a composition custom visual
/// (<see cref="TerminalVisualHandler"/>). Per frame the UI thread only copies the viewport under
/// <c>LockForRead</c> and turns it into a compact <see cref="TerminalFrame"/>; glyph rasterisation
/// (once per glyph) and drawing (instanced quads) happen on the render thread.
/// </summary>
public sealed partial class TerminalView : Control
{
    private TerminalSession? _session;
    private readonly TerminalSelection _selection = new();
    private readonly TerminalViewport _viewport = new();
    private readonly FrameBuilder _builder;
    private readonly ConcurrentQueue<TerminalFrame> _framePool = new();
    private CompositionCustomVisual? _visual;
    private GhosttyTheme _theme;
    private CellMetrics _metrics;
    private int _cols, _rows;
    private int _scrollOffset;
    private bool _followOutput = true;
    private int _lastScrollbackCount;
    private long _frameSequence;
    private bool _mouseDown;
    private int _wheelRemainderTenths;
    private bool _suppressTextInput;
    private string _cursorStyle;
    private bool _cursorBlink;
    private bool _cursorOn = true;
    private readonly DispatcherTimer _cursorTimer;
    private DateTime _bellUntil;

    // Render scheduling: every request (output thread, input, selection, timers) collapses into
    // one pending dispatch, and at most one frame is in flight: the next frame is built only once
    // the render thread has drawn the previous one (it posts back), so streaming output builds
    // one frame per compositor tick, paced by the display, with no timers on the hot path. An
    // idle pane builds and sends straight away (lowest echo latency). If the render thread stops
    // drawing (minimized, occluded), InFlightTimeout lets the UI state keep moving.
    private static readonly TimeSpan InFlightTimeout = TimeSpan.FromMilliseconds(100);
    private int _renderQueued;
    private long _pendingChangeTimestamp;
    private long _inFlightSequence;
    private long _inFlightSince;
    private readonly Action _onFrameDrawnUi;

    public RenderStats Stats { get; } = new();
    /// <summary>Sequence and Stopwatch timestamp of the last frame sent to the render thread.</summary>
    public long LastBuiltSequence { get; private set; }
    public long LastBuildTimestamp { get; private set; }
    public TerminalSession? Session => _session;
    public int Columns => _cols;
    public int VisibleRows => _rows;
    public double CellWidth => _metrics.CellWidth;
    public double CellHeight => _metrics.CellHeight;
    public bool IsPaneFocused => IsFocused;

    /// <summary>macOS key conventions (Cmd = app shortcuts, every Ctrl chord to the shell, Option rules). Tests turn it on elsewhere.</summary>
    internal bool MacKeys { get; set; } = OperatingSystem.IsMacOS();

    /// <summary>macOS: Option+key sends ESC + the key's character (setting <c>OptionAsMeta</c>); off: Option types characters.</summary>
    public bool OptionAsMeta { get; set; }

    /// <summary>Keyboard or paste input was written to the session.</summary>
    public event Action? UserInputWritten;

    public TerminalView()
    {
        var settings = SettingsService.Current;
        _theme = GhosttyConfigReader.HasConfigFile()
            ? GhosttyConfigReader.ReadConfig()
            : ToGhosttyTheme(TerminalThemes.GetEffective(settings), settings.FontFamily, settings.FontSize);
        _builder = new FrameBuilder(_theme) { Highlighting = HighlightRuleSet.FromSettings(settings) };
        _blocks.Options = BlockOptions.FromSettings(settings);
        ClipboardWriter = WriteClipboardAsync;
        _cursorStyle = settings.CursorStyle;
        _cursorBlink = settings.CursorBlink;
        OptionAsMeta = settings.OptionAsMeta;
        _ime = new TerminalInputMethodClient(this);
        TextInputMethodClientRequested += OnTextInputMethodClientRequested;
        _metrics = CellMetrics.For(new FontMetricsKey(_theme.FontFamily, _theme.FontSize, 1.0));

        _onFrameDrawnUi = OnFrameDrawnUi;
        _pacedBuild = OnPacedBuild;
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        _selection.SelectionChanged += () => RequestRender();

        _cursorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(530) };
        _cursorTimer.Tick += (_, _) =>
        {
            bool was = _cursorOn;
            _cursorOn = !_cursorBlink || !_cursorOn;
            if (was != _cursorOn)
                RequestRender();
        };
    }

    internal static GhosttyTheme ToGhosttyTheme(TerminalTheme theme, string fontFamily, double fontSize) => new()
    {
        Background = theme.Background,
        Foreground = theme.Foreground,
        Palette = theme.Palette,
        SelectionBackground = theme.SelectionBg,
        CursorColor = theme.CursorColor,
        FontFamily = fontFamily,
        FontSize = fontSize,
    };

    /// <summary>Overrides theme and font (tests, perf harness).</summary>
    public void SetTheme(GhosttyTheme theme)
    {
        _theme = theme;
        _builder.Theme = theme;
        UpdateMetrics();
        RequestRender();
    }

    public HighlightRuleSet Highlighting
    {
        get => _builder.Highlighting;
        set
        {
            _builder.Highlighting = value;
            RequestRender();
        }
    }

    public void AttachSession(TerminalSession session)
    {
        if (_session != null)
        {
            _session.Redraw -= OnRedraw;
            _session.BellReceived -= OnBell;
        }
        _session = session;
        _selection.ClearSelection();
        _scrollOffset = 0;
        _followOutput = true;
        _lastScrollbackCount = session.Buffer.ScrollbackCount;
        session.Redraw += OnRedraw;
        session.BellReceived += OnBell;
        _cols = _rows = 0;
        UpdateGridSize();
        RequestRender();
    }

    // Raised on the output thread: only schedules a frame.
    private void OnRedraw() => RequestRender();

    private void OnBell()
    {
        _bellUntil = DateTime.UtcNow.AddMilliseconds(150);
        RequestRender();
        DispatcherTimer.RunOnce(RequestRender, TimeSpan.FromMilliseconds(170));
    }

    // --- Composition visual ---

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var compositor = ElementComposition.GetElementVisual(this)?.Compositor;
        if (compositor != null)
        {
            _visual = compositor.CreateCustomVisual(new TerminalVisualHandler(_framePool, Stats, OnFrameDrawn));
            ElementComposition.SetElementChildVisual(this, _visual);
            _visual.Size = new Vector(Bounds.Width, Bounds.Height);
        }
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel != null)
            _topLevel.ScalingChanged += OnScalingChanged;
        UpdateMetrics();
        _cursorTimer.Start();
        RequestRender();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_topLevel != null)
            _topLevel.ScalingChanged -= OnScalingChanged;
        _topLevel = null;
        _cursorTimer.Stop();
        _visual?.SendHandlerMessage(new TerminalVisualHandler.DisposeMessage());
        ElementComposition.SetElementChildVisual(this, null);
        _visual = null;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_visual != null)
            _visual.Size = new Vector(e.NewSize.Width, e.NewSize.Height);
        UpdateMetrics();
        RequestRender();
    }

    private TopLevel? _topLevel;

    /// <summary>Device pixels per DIP for tests (null = the window's <c>RenderScaling</c>).</summary>
    internal double? RenderScaleOverride { get; set; }

    private double RenderScale => RenderScaleOverride ?? TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;

    /// <summary>
    /// The window moved to a display with another scale (Retina ⇄ 1x): glyphs are rasterised at
    /// the new device scale (new metrics key = new atlas), cells snap to the new pixel grid, and
    /// the grid (and the pty size) follows the cell size in DIPs, which can change by rounding.
    /// </summary>
    internal void OnScalingChanged(object? sender = null, EventArgs? e = null)
    {
        UpdateMetrics();
        RequestRender();
    }

    private void UpdateMetrics()
    {
        var key = new FontMetricsKey(_theme.FontFamily, _theme.FontSize, RenderScale);
        if (key != _metrics.Key)
            _metrics = CellMetrics.For(key);
        UpdateGridSize();
    }

    private void UpdateGridSize()
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;
        // The cell grid starts right of the command-block gutter.
        int cols = Math.Max(1, (int)((Bounds.Width - GridLeft) / _metrics.CellWidth));
        int rows = Math.Max(1, (int)(Bounds.Height / _metrics.CellHeight));
        if (cols != _cols || rows != _rows)
        {
            _cols = cols;
            _rows = rows;
            _session?.Resize(cols, rows);
        }
    }

    // --- Render scheduling ---

    /// <summary>Schedules a frame. Callable from any thread; coalesced.</summary>
    public void RequestRender()
    {
        Interlocked.CompareExchange(ref _pendingChangeTimestamp, Stopwatch.GetTimestamp(), 0);
        if (Interlocked.Exchange(ref _renderQueued, 1) == 1)
            return;
        Dispatcher.UIThread.Post(RunQueuedRender, DispatcherPriority.Render);
    }

    private void RunQueuedRender()
    {
        if (Volatile.Read(ref _renderQueued) == 0)
            return;
        if (_inFlightSequence != 0 && Stopwatch.GetElapsedTime(_inFlightSince) < InFlightTimeout)
        {
            // The render thread hasn't drawn the last frame yet: OnFrameDrawnUi builds the next one.
            // Re-check after the timeout in case it never draws (window hidden).
            DispatcherTimer.RunOnce(RunQueuedRender, InFlightTimeout);
            return;
        }
        BuildPaced();
    }

    private bool _pacedBuildPending;
    private readonly Action _pacedBuild;

    /// <summary>Builds now, or at the end of the current display refresh period if the last frame was built less than one period ago.</summary>
    private void BuildPaced()
    {
        if (_pacedBuildPending)
            return;
        long last = LastBuildTimestamp;
        if (last != 0 && Stopwatch.GetElapsedTime(last) < FramePacer.MinFrameInterval)
        {
            _pacedBuildPending = true;
            FramePacer.Schedule(last + (long)(FramePacer.MinFrameInterval.TotalSeconds * Stopwatch.Frequency), _pacedBuild);
            return;
        }
        BuildAndSendFrame();
    }

    private void OnPacedBuild()
    {
        _pacedBuildPending = false;
        if (Volatile.Read(ref _renderQueued) == 1)
            BuildAndSendFrame();
    }

    // Latency probe (perf harness): the first frame built after a timestamp, then when it's drawn.
    private sealed class FrameProbe(Func<long> since, Action<long, long> done)
    {
        /// <summary>Read at build time: 0 = not yet (the event hasn't happened), else a Stopwatch timestamp.</summary>
        public readonly Func<long> Since = since;
        public readonly Action<long, long> Done = done;
        public long Sequence;
        public long BuiltTs;
    }

    private FrameProbe? _probe;

    /// <summary>
    /// Calls <paramref name="done"/>(builtTimestamp, drawnTimestamp) for the first frame whose build
    /// starts at or after <paramref name="since"/> (a Stopwatch timestamp), once the render thread has drawn it.
    /// </summary>
    public void ProbeFrameAfter(long since, Action<long, long> done) => ProbeFrameAfter(() => since, done);

    /// <summary>
    /// Like <see cref="ProbeFrameAfter(long, Action{long, long})"/>, armed before the event: <paramref name="since"/>
    /// returns 0 until it happened (e.g. set by an output handler), so no frame can be missed.
    /// </summary>
    public void ProbeFrameAfter(Func<long> since, Action<long, long> done) => Volatile.Write(ref _probe, new FrameProbe(since, done));

    // Render thread → UI thread: the in-flight frame (or a later one) has been drawn.
    private void OnFrameDrawn(long sequence, long drawnTs)
    {
        if (Volatile.Read(ref _probe) is { Sequence: > 0 } probe && sequence >= probe.Sequence)
        {
            _probe = null;
            probe.Done(probe.BuiltTs, drawnTs);
        }
        if (sequence >= Volatile.Read(ref _inFlightSequence))
            Dispatcher.UIThread.Post(_onFrameDrawnUi, DispatcherPriority.Render);
    }

    private void OnFrameDrawnUi()
    {
        _inFlightSequence = 0;
        if (Volatile.Read(ref _renderQueued) == 1)
            BuildPaced();
    }

    /// <summary>Builds the frame now and hands it to the render thread (UI thread).</summary>
    public void BuildAndSendFrame()
    {
        Interlocked.Exchange(ref _renderQueued, 0);
        long changeTs = Interlocked.Exchange(ref _pendingChangeTimestamp, 0);
        if (_session == null || _visual == null || _cols <= 0 || _rows <= 0)
            return;

        long t0 = Stopwatch.GetTimestamp();
        var probe = Volatile.Read(ref _probe);
        var frame = BuildFrame();
        if (probe is { Sequence: 0 } && probe.Since() is var since && since != 0 && t0 >= since)
        {
            probe.BuiltTs = Stopwatch.GetTimestamp();
            Volatile.Write(ref probe.Sequence, frame.Sequence);
        }
        frame.ChangeTimestamp = changeTs;
        Stats.OnFrameBuilt(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        LastBuiltSequence = frame.Sequence;
        LastBuildTimestamp = Stopwatch.GetTimestamp();
        frame.BuiltTimestamp = LastBuildTimestamp;
        Volatile.Write(ref _inFlightSequence, frame.Sequence);
        _inFlightSince = LastBuildTimestamp;
        _visual.SendHandlerMessage(frame);
    }

    /// <summary>Copies the viewport under the lock and builds a frame (UI thread; also used by benchmarks).</summary>
    public TerminalFrame BuildFrame()
    {
        var session = _session!;
        using (session.LockForRead())
        {
            UpdateScrollFollow(session.Buffer.ScrollbackCount);
            // Copies the viewport (remapping rows when collapsed command blocks are in view) and
            // snapshots the visible blocks, in the same lock.
            _scrollOffset = _blocks.Prepare(session, _viewport, _scrollOffset, _rows, _cols);
            _atPrompt = _blocks.Active && _hoverBlock != null && session.Blocks.IsAtPrompt;
            MapSearchHighlights();
        }

        if (!_framePool.TryDequeue(out var frame))
            frame = new TerminalFrame();
        var state = new FrameState
        {
            Selection = _selection.GetNormalizedRange(),
            PaneFocused = IsFocused,
            CursorBlinkOn = _cursorOn,
            CursorStyleSetting = _cursorStyle,
            CursorBlinkSetting = _cursorBlink,
            BellFlash = DateTime.UtcNow < _bellUntil,
            Metrics = _metrics,
            Width = Bounds.Width,
            Height = Bounds.Height,
            GridLeft = GridLeft,
            Blocks = _blocks,
            HoverBlock = _hoverBlock,
            NavBlock = _navBlock,
            HoverButton = _hoverButton,
            AtPrompt = _atPrompt,
            SearchMatches = _searchSet.Count > 0 ? _searchSet : null,
            CurrentSearchMatch = _currentSet.Count > 0 ? _currentSet : null,
            HoveredUrl = _hoveredUrl is { } url ? (url.Row, url.StartCol, url.EndCol) : null,
            HoveredPath = _hoveredPath is { } path ? (path.Row, path.Match.StartCol, path.Match.EndCol, path.Target?.Exists == true) : null,
            LinkCaption = _linkCaption,
            LinkCaptionAt = _hoveredUrl is { } u ? (u.Row, u.StartCol) : _hoveredPath is { } p ? (p.Row, p.Match.StartCol) : null,
            Toast = _toastText,
            Preedit = _ime.Preedit,
        };
        _builder.Build(frame, _viewport, _cols, _rows, state);
        UpdateImeCursor();
        frame.Font = _metrics.Key;
        frame.Width = Bounds.Width;
        frame.Height = Bounds.Height;
        frame.Sequence = ++_frameSequence;
        return frame;
    }

    /// <summary>Returns a frame built with <see cref="BuildFrame"/> but not sent (benchmarks).</summary>
    public void RecycleFrame(TerminalFrame frame) => _framePool.Enqueue(frame);

    private void UpdateScrollFollow(int currentScrollback)
    {
        int delta = currentScrollback - _lastScrollbackCount;
        if (_followOutput || _scrollOffset == 0)
        {
            _scrollOffset = 0;
            _followOutput = true;
        }
        else if (_scrollOffset < 0 && delta > 0)
        {
            _scrollOffset -= delta; // freeze the viewed history lines while output streams
        }
        _scrollOffset = Math.Clamp(_scrollOffset, -currentScrollback, 0);
        if (_scrollOffset == 0)
            _followOutput = true;
        _lastScrollbackCount = currentScrollback;
    }

    // --- Keyboard ---

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        _cursorOn = true;
        RequestRender();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        RequestRender();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        _suppressTextInput = false;
        _ime.OnKeyDown();
        if (_session == null || e.Key is Key.ImeProcessed or Key.None)
            return;
        if (HandleKey(e.Key, e.KeyModifiers, e.AlternateKeyText, e.PhysicalKey))
            e.Handled = true;
    }

    /// <summary>
    /// Key → input; true when consumed (then its TextInput echo is ignored). <paramref name="alternateKeyText"/>
    /// and <paramref name="physicalKey"/> (from the key event) give Option-as-Meta the key's own character.
    /// </summary>
    public bool HandleKey(Key key, KeyModifiers modifiers, string? alternateKeyText = null, PhysicalKey physicalKey = PhysicalKey.None)
    {
        if (_session == null) return false;
        // An input method is composing (dead key, CJK): Enter, Backspace, arrows… are its keys.
        if (_ime.IsComposing) return false;
        bool ctrl = modifiers.HasFlag(KeyModifiers.Control);
        bool shift = modifiers.HasFlag(KeyModifiers.Shift);
        bool alt = modifiers.HasFlag(KeyModifiers.Alt);
        bool meta = modifiers.HasFlag(KeyModifiers.Meta);
        bool mac = MacKeys;

        // App shortcuts bubble to the window: Ctrl+Alt (also AltGr text), Ctrl+Shift, Ctrl+Tab,
        // Alt+F4, and Cmd on macOS. Terminal Ctrl keys still go to the shell; on macOS no Ctrl
        // chord is an app shortcut, so Ctrl+Shift and Ctrl+Option chords reach the shell too.
        if (meta && mac)
        {
            // Cmd+Shift+Up/Down: previous/next command block (falls through without blocks).
            if (shift && key is (Key.Up or Key.Down) && NavigateBlocks(key == Key.Up ? -1 : 1)) return true;
            if (key == Key.C) { _ = CopySelectionAsync(); return true; }
            if (key == Key.V) { _ = PasteAsync(); return true; }
            return false;
        }
        if (mac)
        {
            if (ctrl && key == Key.Tab) return false;
            // Ctrl+Option+letter with Option-as-Meta: ESC + the control character (xterm).
            if (ctrl && alt && OptionAsMeta && VtInput.TryGetCtrlLetterSequence(key, out var metaCtrl))
            {
                _inputLine.Clear();
                Consume();
                _ime.OnMetaKeyConsumed();
                WriteUserInput("\x1b" + metaCtrl);
                return true;
            }
            if (ctrl && alt) return false;
        }
        else
        {
            if (ctrl && alt) return false;
            // Ctrl+Shift+Up/Down: previous/next command block (Windows/Linux; Cmd on macOS above).
            if (ctrl && shift && key is (Key.Up or Key.Down) && NavigateBlocks(key == Key.Up ? -1 : 1)) return true;
            if (ctrl && shift) return false;
            if (ctrl && key == Key.Tab) return false;
            if (alt && key == Key.F4) return false;
        }

        if (ctrl && key == Key.Back)
        {
            _inputLine.Clear();
            Consume();
            WriteUserInput("\x17");
            return true;
        }
        // Copy on Ctrl+C with a selection (Windows/Linux, like the WPF app); on macOS Ctrl+C is always the interrupt.
        if (ctrl && key == Key.C)
        {
            if (_selection.HasSelection && !mac)
                _ = CopySelectionAsync();
            else
            {
                _inputLine.Clear();
                Consume();
                WriteUserInput("\x03");
            }
            return true;
        }
        if ((ctrl && key == Key.V && !mac) || (shift && key == Key.Insert))
        {
            _ = PasteAsync();
            return true;
        }
        if (ctrl && VtInput.TryGetCtrlLetterSequence(key, out var ctrlSeq))
        {
            _inputLine.Clear();
            Consume();
            WriteUserInput(ctrlSeq);
            return true;
        }
        if (mac && ctrl && VtInput.TryGetCtrlSymbolSequence(key, shift, out var ctrlSymbol))
        {
            _inputLine.Clear();
            Consume();
            WriteUserInput(ctrlSymbol);
            return true;
        }
        if (alt && !ctrl)
        {
            if (!mac)
            {
                if (VtInput.TryGetAltSequence(key, shift, out var altSeq))
                {
                    Consume();
                    WriteUserInput(altSeq);
                    return true;
                }
            }
            else if (OptionAsMeta && VtInput.TryGetOptionMetaSequence(key, modifiers, alternateKeyText, physicalKey, out var metaSeq))
            {
                // The character Option composes (Option+F = "ƒ") comes as TextInput next: Consume() drops it.
                Consume();
                _ime.OnMetaKeyConsumed();
                WriteUserInput(metaSeq);
                _selection.ClearSelection();
                return true;
            }
            // macOS with Option-as-Meta off: text keys aren't encoded here (KeyToVtSequence is null
            // for them), so what Option types, or a dead key's composition, comes as TextInput.
        }

        var seq = VtInput.KeyToVtSequence(key, modifiers, _session.Buffer.ApplicationCursorKeys);
        if (seq == null)
            return false;
        if (key == Key.Back)
            TrackInputText("\b");
        else if (key == Key.Enter)
            SubmitBufferedCommand();
        Consume();
        WriteUserInput(seq);
        _selection.ClearSelection();
        return true;

        void Consume()
        {
            _suppressTextInput = true;
            EnsureLiveView();
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_suppressTextInput)
        {
            _suppressTextInput = false;
            e.Handled = true;
            return;
        }
        _ime.OnCommitted();
        if (e.Text is { Length: > 0 } text)
        {
            HandleTextInput(text);
            e.Handled = true;
        }
    }

    /// <summary>Printable text to the shell (control characters were sent by HandleKey).</summary>
    public void HandleTextInput(string text)
    {
        if (_session == null || string.IsNullOrEmpty(text) || text.Contains('\r') || text.Contains('\n'))
            return;
        var printable = new StringBuilder(text.Length);
        foreach (var ch in text)
            if (!char.IsControl(ch))
                printable.Append(ch);
        if (printable.Length == 0)
            return;
        EnsureLiveView();
        var toSend = printable.ToString();
        TrackInputText(toSend);
        WriteUserInput(toSend);
        _selection.ClearSelection();
    }

    private void WriteUserInput(string data)
    {
        if (_session == null) return;
        _navBlock = null;
        _session.Write(data);
        UserInputWritten?.Invoke();
    }

    private void EnsureLiveView()
    {
        if (_session == null || (_scrollOffset == 0 && _followOutput))
            return;
        _scrollOffset = 0;
        _followOutput = true;
        _lastScrollbackCount = _session.Buffer.ScrollbackCount;
        RequestRender();
    }

    private IClipboard? Clipboard => TopLevel.GetTopLevel(this)?.Clipboard;

    private async Task CopySelectionAsync()
    {
        if (_session == null || !_selection.HasSelection || Clipboard is not { } clipboard)
            return;
        // Through the block row map: copies what is shown (placeholders, not hidden lines).
        string text = GetSelectedTextLocked();
        _selection.ClearSelection();
        if (!string.IsNullOrEmpty(text))
            await clipboard.SetTextAsync(text);
    }

    private async Task PasteAsync()
    {
        if (_session == null || Clipboard is not { } clipboard)
            return;
        var text = await clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(text))
            return;
        EnsureLiveView();
        TrackInputText(text);
        WriteUserInput(_session.Buffer.BracketedPasteMode ? "\x1b[200~" + text + "\x1b[201~" : text);
    }

    // --- Mouse ---

    /// <summary>The cell under a point (pane coordinates). The only point → cell conversion: it accounts for the gutter.</summary>
    public (int Row, int Col) CellFromPoint(Point p) => (
        Math.Clamp((int)(p.Y / _metrics.CellHeight), 0, Math.Max(0, _rows - 1)),
        Math.Clamp((int)Math.Floor((p.X - GridLeft) / _metrics.CellWidth), 0, Math.Max(0, _cols - 1)));

    private bool MouseTracking => _session?.Buffer.MouseEnabled == true;

    private void SendMouseReport(int button, int col, int row, bool press)
    {
        if (_session == null) return;
        var buf = _session.Buffer;
        if (!buf.MouseEnabled) return;
        col = Math.Clamp(col, 0, buf.Cols - 1);
        row = Math.Clamp(row, 0, buf.Rows - 1);
        if (buf.MouseSgrExtended)
            _session.Write($"\x1b[<{button};{col + 1};{row + 1}{(press ? 'M' : 'm')}");
        else if (press)
            _session.Write($"\x1b[M{(char)(button + 32)}{(char)(col + 33)}{(char)(row + 33)}");
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var point = e.GetCurrentPoint(this);
        var (row, col) = CellFromPoint(point.Position);
        if (point.Properties.IsRightButtonPressed)
        {
            if (MouseTracking)
                SendMouseReport(2, col, row, true);
            else
                BuildContextMenu().Open(this);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed)
            return;
        if (HandleLeftButtonDown(point.Position, e.ClickCount, e.KeyModifiers))
            e.Pointer.Capture(this);
        e.Handled = true;
    }

    /// <summary>Left click at a point (pane coordinates); also driven by tests. True when the pointer should be captured (selection/mouse report).</summary>
    public bool HandleLeftButtonDown(Point pos, int clickCount, KeyModifiers modifiers = KeyModifiers.None)
    {
        if (_session == null || _cols <= 0) return false;
        var (row, col) = CellFromPoint(pos);

        // Block toolbar, collapsed-output placeholder, sticky header.
        if (TryHandleBlockClick(pos, row))
            return false;
        // primary+click on a URL or file path.
        if (Shortcuts.HasPrimary(modifiers) && TryOpenHoveredLink())
            return false;

        if (MouseTracking)
        {
            SendMouseReport(0, col, row, true);
            _mouseDown = true;
            return true;
        }
        if (clickCount == 2)
        {
            using (_session.LockForRead())
                _selection.SelectWord(_session.Buffer, row, col, ScrollOffsetForRow(row));
        }
        else if (clickCount == 3)
        {
            _selection.SelectLine(row, _session.Buffer.Cols);
        }
        else
        {
            _selection.StartSelection(row, col);
            _mouseDown = true;
        }
        return true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        HandleMouseMoveAt(e.GetPosition(this), e.KeyModifiers);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        ClearBlockHover();
        ClearLinkHover();
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        // Releasing Ctrl (Cmd) ends the link hover.
        if (!Shortcuts.HasPrimary(e.KeyModifiers))
            ClearLinkHover();
    }

    /// <summary>Pointer moved to a point (pane coordinates); also driven by tests and the perf harness.</summary>
    public void HandleMouseMoveAt(Point pos, KeyModifiers modifiers = KeyModifiers.None)
    {
        if (_session == null || _cols <= 0) return;
        var (row, col) = CellFromPoint(pos);
        if (!_mouseDown)
            UpdateBlockHover(pos, row);
        UpdateLinkHover(row, col, Shortcuts.HasPrimary(modifiers));
        if (MouseTracking)
        {
            var buf = _session.Buffer;
            if (_mouseDown && (buf.MouseTrackingButton || buf.MouseTrackingAny))
                SendMouseReport(32, col, row, true);
            else if (!_mouseDown && buf.MouseTrackingAny)
                SendMouseReport(35, col, row, true);
            return;
        }
        if (_mouseDown)
            _selection.ExtendSelection(row, col); // no-op (no frame) when the cell didn't change
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (MouseTracking && _mouseDown)
        {
            var (row, col) = CellFromPoint(e.GetPosition(this));
            SendMouseReport(0, col, row, false);
        }
        _mouseDown = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_session == null) return;
        int perNotch = SettingsService.Current.ScrollLinesPerNotch > 0 ? SettingsService.Current.ScrollLinesPerNotch : 3;
        // Avalonia reports 1.0 per notch (fractions for touchpads): accumulate tenths of a line.
        _wheelRemainderTenths += (int)Math.Round(-e.Delta.Y * perNotch * 10);
        int lines = _wheelRemainderTenths / 10;
        _wheelRemainderTenths -= lines * 10;
        e.Handled = true;
        if (lines == 0) return;
        if (MouseTracking)
        {
            var (row, col) = CellFromPoint(e.GetPosition(this));
            for (int i = 0; i < Math.Min(Math.Abs(lines), 10); i++)
                SendMouseReport(lines < 0 ? 64 : 65, col, row, true);
            return;
        }
        ScrollByLines(lines);
    }

    /// <summary>Scrolls the view (negative = up into history).</summary>
    public void ScrollByLines(int lines)
    {
        if (_session == null) return;
        using (_session.LockForRead())
        {
            int scrollback = _session.Buffer.ScrollbackCount;
            // A collapsed block's placeholder counts as one row.
            _scrollOffset = _blocks.ScrollBy(_session, _scrollOffset, lines);
            _followOutput = _scrollOffset == 0;
            _lastScrollbackCount = scrollback;
        }
        RequestRender();
    }
}
