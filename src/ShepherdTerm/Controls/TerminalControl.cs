using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Controls;

/// <summary>
/// WPF control that renders a TerminalBuffer and handles keyboard/mouse input.
/// Uses DrawingVisual for efficient rendering of the terminal cell grid.
/// Features: scrollback, URL detection, search highlights, mouse reporting, visual bell.
/// </summary>
public partial class TerminalControl : FrameworkElement
{
    private TerminalSession? _session;
    private readonly TerminalSelection _selection = new();
    private GhosttyTheme _theme;
    private DrawingVisual _visual;
    private Typeface _typeface;
    private double _cellWidth;
    private double _cellHeight;
    private double _fontSize;
    private int _cols;
    private int _rows;
    private bool _mouseDown;
    private int _scrollOffset; // Negative = scrolled into history, 0 = at bottom
    private bool _followOutput = true;
    private int _lastScrollbackCount;
    private int _renderQueued;
    private string _cursorStyle = "bar";
    private bool _cursorBlink = true;

    // Cursor blink timer
    private System.Windows.Threading.DispatcherTimer? _cursorTimer;
    private bool _cursorVisible = true;

    // Visual bell
    private DateTime _bellFlashUntil;
    private System.Windows.Threading.DispatcherTimer? _bellTimer;

    // URL detection
    private (int row, int startCol, int endCol, string url)? _hoveredUrl;
    private int _lastUrlRow = -1;
    private List<(int startCol, int endCol, string url)>? _cachedRowUrls;

    // Search highlights
    private List<(int row, int col, int length)> _searchMatches = [];
    private int _currentSearchMatch = -1;
    private HashSet<(int row, int col)>? _searchMatchSetCache;
    private HashSet<(int row, int col)>? _currentMatchSetCache;
    private static readonly HashSet<(int row, int col)> EmptyMatchSet = [];
    private readonly StringBuilder _inputLineBuffer = new();
    private bool _suppressNextEnterToShell;

    // Rendering caches to avoid per-frame allocations
    private readonly Dictionary<Color, SolidColorBrush> _brushCache = [];
    private readonly Dictionary<Color, Pen> _penCache = [];
    private Typeface? _typefaceBold;
    private Typeface? _typefaceItalic;
    private Typeface? _typefaceBoldItalic;
    private readonly StringBuilder _textRunBuffer = new();
    // Current ASCII run (one char per cell; sized with the row arrays).
    private char[] _runChars = [];
    private int _runLength;
    private TerminalCell[] _rowCells = [];
    // Reusable copy of the visible rows + cursor, taken under the session lock each frame so
    // drawing never reads the live buffer while the output thread mutates it.
    private readonly TerminalViewport _viewport = new();
    private Color[] _rowFg = [];
    private Color?[] _rowBg = [];
    // Shaped ASCII runs, replayed as glyph runs (see TextRunCache).
    private readonly TextRunCache _textRuns = new();
    // Selected text on a theme selection color without its own selection foreground.
    private readonly ReadableColorCache _selectionReadable = new(2.0);
    // Theme base colors, resolved once per theme (EffectiveForeground's contrast check used to run per cell).
    private bool _themeColorsValid;
    private TerminalColor _themeColorsFgKey;
    private TerminalColor _themeColorsBgKey;
    private Color _themeBg;
    private Color _themeFg;

    /// <summary>Fired when the pane wants focus.</summary>
    public event Action? FocusRequested;
    public event Action<string>? CommandSubmitted;
    public event Func<string, bool>? CommandInterceptRequested;
    public event Action? ClearRequested;
    public event Action<SplitDirection>? SplitRequested;
    public event Action? ZoomRequested;
    public event Action? ClosePaneRequested;
    public event Action? SearchRequested;
    /// <summary>The user typed or pasted into this pane (keyboard input written to the session).</summary>
    public event Action? UserInputWritten;

    /// <summary>Clears all event handlers (called before re-attaching to visual tree).</summary>
    public void ClearEventHandlers()
    {
        FocusRequested = null;
        CommandSubmitted = null;
        CommandInterceptRequested = null;
        ClearRequested = null;
        SplitRequested = null;
        ZoomRequested = null;
        ClosePaneRequested = null;
        SearchRequested = null;
        UserInputWritten = null;
        ThemeApplied = null;
        QuickKeysToggleRequested = null;
    }

    /// <summary>Whether this pane has notification state (blue ring).</summary>
    public static readonly DependencyProperty HasNotificationProperty =
        DependencyProperty.Register(nameof(HasNotification), typeof(bool), typeof(TerminalControl),
            new PropertyMetadata(false, OnHasNotificationChanged));

    public bool HasNotification
    {
        get => (bool)GetValue(HasNotificationProperty);
        set => SetValue(HasNotificationProperty, value);
    }

    /// <summary>Whether this pane is focused.</summary>
    public static readonly DependencyProperty IsPaneFocusedProperty =
        DependencyProperty.Register(nameof(IsPaneFocused), typeof(bool), typeof(TerminalControl),
            new PropertyMetadata(false, OnIsPaneFocusedChanged));

    public bool IsPaneFocused
    {
        get => (bool)GetValue(IsPaneFocusedProperty);
        set => SetValue(IsPaneFocusedProperty, value);
    }

    /// <summary>Whether the parent surface is currently zoomed.</summary>
    public bool IsSurfaceZoomed { get; set; }

    public TerminalControl()
    {
        // A Ghostty config file is an explicit user choice; otherwise start with the Shepherd Term theme from
        // Settings. (Before, terminals started with GhosttyTheme's muted fallback palette and only
        // picked up the Shepherd Term theme after a settings change.)
        _theme = GhosttyConfigReader.HasConfigFile()
            ? GhosttyConfigReader.ReadConfig()
            : ToGhosttyTheme(TerminalThemes.GetEffective(SettingsService.Current), SettingsService.Current.FontFamily, SettingsService.Current.FontSize);
        _visual = new DrawingVisual();
        AddVisualChild(_visual);
        AddLogicalChild(_visual);

        _fontSize = _theme.FontSize;
        _typeface = new Typeface(TerminalFontResolver.Resolve(_theme.FontFamily), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        var settings = SettingsService.Current;
        _cursorStyle = settings.CursorStyle;
        _cursorBlink = settings.CursorBlink;
        RefreshHighlightRules();
        RefreshBlockOptions();

        CalculateCellSize();

        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.Arrow;
        AllowDrop = true;

        _selection.SelectionChanged += () => RequestRender(System.Windows.Threading.DispatcherPriority.Render);

        // Cursor blink
        _cursorTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(530),
        };
        _cursorTimer.Tick += (_, _) =>
        {
            bool wasVisible = _cursorVisible;
            if (!_cursorBlink)
                _cursorVisible = true;
            else
                _cursorVisible = !_cursorVisible;

            if (_cursorVisible != wasVisible)
                RequestRender();
        };
        _cursorTimer.Start();
    }

    public void AttachSession(TerminalSession session)
    {
        if (_session != null)
        {
            _session.Redraw -= OnRedraw;
            _session.BellReceived -= OnBell;
        }

        _session = session;
        _inputLineBuffer.Clear();
        _selection.ClearSelection();
        _scrollOffset = 0;
        _followOutput = true;
        _lastScrollbackCount = _session.Buffer.ScrollbackCount;
        _session.Redraw += OnRedraw;
        _session.BellReceived += OnBell;

        // Always push this control's grid size to the newly attached session: a control that
        // is already laid out would otherwise keep a stale _cols/_rows and never resize it.
        _cols = 0;
        _rows = 0;
        CalculateTerminalSize();
        Render();
    }

    // Raised by the session on its output thread (or on the UI thread for resize/restore): it
    // must not touch the buffer or UI state, only schedule a render. The scroll-follow logic
    // runs on the UI thread inside Render, under the buffer lock.
    private void OnRedraw() => RequestRender();

    /// <summary>
    /// Keeps the viewport pinned to the bottom while following output, or frozen on the same
    /// history lines while the user is scrolled back. Call on the UI thread with the buffer lock held.
    /// </summary>
    private void UpdateScrollFollow(int currentScrollback)
    {
        var scrollbackDelta = currentScrollback - _lastScrollbackCount;

        if (_followOutput || _scrollOffset == 0)
        {
            // Live mode: always stick to bottom.
            _scrollOffset = 0;
            _followOutput = true;
        }
        else if (_scrollOffset < 0 && scrollbackDelta > 0)
        {
            // Freeze viewport while output is streaming.
            _scrollOffset -= scrollbackDelta;
        }

        _scrollOffset = Math.Clamp(_scrollOffset, -currentScrollback, 0);
        if (_scrollOffset == 0)
            _followOutput = true;

        _lastScrollbackCount = currentScrollback;
    }

    private void OnBell()
    {
        _bellFlashUntil = DateTime.UtcNow.AddMilliseconds(150);
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);

        _bellTimer ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(170),
        };
        // Restart the timer (handles rapid bell sequences)
        _bellTimer.Stop();
        _bellTimer.Tick -= OnBellTimerTick;
        _bellTimer.Tick += OnBellTimerTick;
        _bellTimer.Start();
    }

    private void OnBellTimerTick(object? sender, EventArgs e)
    {
        _bellTimer?.Stop();
        RequestRender();
    }

    // --- Search support ---

    public void SetSearchHighlights(List<(int row, int col, int length)> matches, int currentIndex)
    {
        _searchMatches = matches;
        _currentSearchMatch = currentIndex;
        RebuildSearchMatchCache();
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    public void ClearSearchHighlights()
    {
        _searchMatches = [];
        _currentSearchMatch = -1;
        _searchMatchSetCache = null;
        _currentMatchSetCache = null;
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    private void RebuildSearchMatchCache()
    {
        var matchSet = new HashSet<(int row, int col)>();
        foreach (var (mRow, mCol, mLen) in _searchMatches)
        {
            for (int i = 0; i < mLen; i++)
                matchSet.Add((mRow, mCol + i));
        }
        _searchMatchSetCache = matchSet;

        if (_currentSearchMatch >= 0 && _currentSearchMatch < _searchMatches.Count)
        {
            var curSet = new HashSet<(int row, int col)>();
            var (cmRow, cmCol, cmLen) = _searchMatches[_currentSearchMatch];
            for (int i = 0; i < cmLen; i++)
                curSet.Add((cmRow, cmCol + i));
            _currentMatchSetCache = curSet;
        }
        else
        {
            _currentMatchSetCache = null;
        }
    }

    // Render scheduling: any number of requests (output from the read thread, input, selection
    // drags, timers) collapse into one pending dispatch, and frames are capped at about one per
    // display frame. Output used to queue a Background render after every chunk, back to back,
    // which kept the UI thread ~90% busy while output streamed. A request soon after the last
    // frame waits for the next composition frame (CompositionTarget.Rendering), with a timer as
    // fallback when WPF isn't rendering (minimized, offscreen tests). An idle terminal still
    // renders an echo straight away.
    private static readonly TimeSpan MinFrameInterval = TimeSpan.FromMilliseconds(15);
    private static readonly TimeSpan DeferredFrameFallback = TimeSpan.FromMilliseconds(34);
    private long _lastRenderTimestamp;
    private bool _waitingForFrame;
    private System.Windows.Threading.DispatcherTimer? _frameFallbackTimer;

    /// <summary>A render is queued or waiting for the next frame (tests).</summary>
    internal bool IsRenderPending => Volatile.Read(ref _renderQueued) == 1;

    private void RequestRender(System.Windows.Threading.DispatcherPriority priority = System.Windows.Threading.DispatcherPriority.Render)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        if (Interlocked.Exchange(ref _renderQueued, 1) == 1)
            return;

        Dispatcher.BeginInvoke(RunQueuedRender, priority);
    }

    private void RunQueuedRender()
    {
        if (Volatile.Read(ref _renderQueued) == 0 || _waitingForFrame)
            return;

        var sinceLast = Stopwatch.GetElapsedTime(_lastRenderTimestamp);
        if (_lastRenderTimestamp != 0 && sinceLast < MinFrameInterval)
        {
            _waitingForFrame = true;
            CompositionTarget.Rendering += OnCompositionFrame;
            _frameFallbackTimer ??= CreateFrameFallbackTimer();
            _frameFallbackTimer.Start();
            return;
        }

        RenderQueuedFrame();
    }

    private System.Windows.Threading.DispatcherTimer CreateFrameFallbackTimer()
    {
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Render, Dispatcher)
        {
            Interval = DeferredFrameFallback,
        };
        timer.Tick += (_, _) => OnCompositionFrame(null, EventArgs.Empty);
        return timer;
    }

    private void OnCompositionFrame(object? sender, EventArgs e)
    {
        if (_waitingForFrame)
            RenderQueuedFrame();
    }

    private void RenderQueuedFrame()
    {
        if (_waitingForFrame)
        {
            _waitingForFrame = false;
            CompositionTarget.Rendering -= OnCompositionFrame;
            _frameFallbackTimer?.Stop();
        }

        // Cleared before drawing: a request that arrives while this frame draws schedules the next one.
        Interlocked.Exchange(ref _renderQueued, 0);
        Render();
    }

    // --- Layout ---

    private void CalculateCellSize()
    {
        var formattedText = new FormattedText(
            "M",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            _typeface,
            _fontSize,
            Brushes.White,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

        // Guard against degenerate metrics (e.g. a font that failed to load) so the grid math
        // below never divides by zero or produces an absurd number of columns.
        _cellWidth = formattedText.WidthIncludingTrailingWhitespace > 0.5
            ? formattedText.WidthIncludingTrailingWhitespace
            : Math.Max(1, _fontSize * 0.6);
        _cellHeight = formattedText.Height > 0.5
            ? formattedText.Height
            : Math.Max(1, _fontSize * 1.2);
    }

    private void CalculateTerminalSize()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || _cellWidth <= 0 || _cellHeight <= 0) return;

        UpdateGridLeft();
        int cols = Math.Max(1, (int)((ActualWidth - _gridLeft) / _cellWidth));
        int rows = Math.Max(1, (int)(ActualHeight / _cellHeight));

        if (cols != _cols || rows != _rows)
        {
            _cols = cols;
            _rows = rows;
            _session?.Resize(cols, rows);
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        CalculateTerminalSize();
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        // Glyph metrics are snapped per pixelsPerDip; re-measure when moving between monitors.
        CalculateCellSize();
        CalculateTerminalSize();
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    // --- Test/diagnostic accessors ---
    internal double CellWidth => _cellWidth;
    internal double CellHeight => _cellHeight;
    internal int Columns => _cols;
    internal int VisibleRows => _rows;
    internal Typeface PrimaryTypeface => _typeface;
    internal string CurrentInputLine => _inputLineBuffer.ToString();
    internal TerminalSession? Session => _session;
    internal TerminalSelection Selection => _selection;
    internal TextRunCache TextRuns => _textRuns;
    /// <summary>Frames drawn so far (tests).</summary>
    internal int FrameCount => _frameNumber;
    internal ReadableColorCache SelectionReadableColors => _selectionReadable;
    /// <summary>Number of Render calls that threw (and were swallowed); for tests/diagnostics.</summary>
    internal int RenderFailures { get; private set; }

    // --- Rendering ---

    private SolidColorBrush GetCachedBrush(Color color)
    {
        if (_brushCache.TryGetValue(color, out var brush))
            return brush;

        // Truecolor output can produce many distinct colors; don't let the cache grow without bound.
        if (_brushCache.Count >= 4096)
        {
            _brushCache.Clear();
            _penCache.Clear();
        }
        brush = new SolidColorBrush(color);
        brush.Freeze();
        _brushCache[color] = brush;
        return brush;
    }

    private void InvalidateRenderCaches()
    {
        _brushCache.Clear();
        _penCache.Clear();
        _textRuns.Clear();
        _selectionReadable.Clear();
        _themeColorsValid = false;
        _typefaceBold = null;
        _typefaceItalic = null;
        _typefaceBoldItalic = null;
    }

    private Typeface GetTypeface(bool bold, bool italic)
    {
        if (!bold && !italic) return _typeface;
        if (bold && !italic) return _typefaceBold ??= new Typeface(TerminalFontResolver.Resolve(_theme.FontFamily), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        if (!bold && italic) return _typefaceItalic ??= new Typeface(TerminalFontResolver.Resolve(_theme.FontFamily), FontStyles.Italic, FontWeights.Normal, FontStretches.Normal);
        return _typefaceBoldItalic ??= new Typeface(TerminalFontResolver.Resolve(_theme.FontFamily), FontStyles.Italic, FontWeights.Bold, FontStretches.Normal);
    }

    // Fallbacks used when a theme leaves its base colors unset (IsDefault).
    private static readonly Color FallbackBackground = Color.FromRgb(30, 30, 30);
    private static readonly Color FallbackForeground = Color.FromRgb(204, 204, 204);

    /// <summary>Theme background as an opaque WPF color.</summary>
    internal Color EffectiveBackground
    {
        get
        {
            EnsureThemeColors();
            return _themeBg;
        }
    }

    /// <summary>
    /// Theme foreground, guaranteed to be readable on the theme background so default-attribute
    /// text can never end up black-on-black (e.g. a theme with unset/identical colors).
    /// </summary>
    internal Color EffectiveForeground
    {
        get
        {
            EnsureThemeColors();
            return _themeFg;
        }
    }

    /// <summary>
    /// Resolves the theme's base colors once per theme instead of per cell. Keyed on the theme's
    /// raw colors as well as invalidated on theme change, so a theme object edited in place
    /// can't leave stale colors behind.
    /// </summary>
    private void EnsureThemeColors()
    {
        var fgKey = _theme.Foreground;
        var bgKey = _theme.Background;
        if (_themeColorsValid && fgKey.Equals(_themeColorsFgKey) && bgKey.Equals(_themeColorsBgKey))
            return;

        _themeBg = ComputeEffectiveBackground(bgKey);
        _themeFg = ComputeEffectiveForeground(fgKey, _themeBg);
        _themeColorsFgKey = fgKey;
        _themeColorsBgKey = bgKey;
        _themeColorsValid = true;
    }

    /// <summary>Uncached theme background (the definition <see cref="EffectiveBackground"/> caches).</summary>
    internal static Color ComputeEffectiveBackground(TerminalColor background) =>
        background.IsDefault ? FallbackBackground : Color.FromRgb(background.R, background.G, background.B);

    /// <summary>Uncached theme foreground (the definition <see cref="EffectiveForeground"/> caches).</summary>
    internal static Color ComputeEffectiveForeground(TerminalColor foreground, Color effectiveBackground)
    {
        var fg = foreground.IsDefault ? FallbackForeground : Color.FromRgb(foreground.R, foreground.G, foreground.B);
        return ColorContrast.Readable(fg, effectiveBackground, 1.5);
    }

    internal static double ContrastRatio(Color a, Color b) => ColorContrast.ContrastRatio(a, b);

    private static Color ContrastingColor(Color bg) => ColorContrast.ContrastingColor(bg);

    /// <summary>
    /// Resolves a cell's final colors: default fg/bg come from the theme, SGR 7 swaps them,
    /// and selection uses the theme selection colors (or inverts when the theme has none).
    /// A null background means "theme background" (nothing extra to paint).
    /// </summary>
    internal (Color Fg, Color? Bg) ResolveCellColors(TerminalAttribute attr, bool isSelected)
    {
        var themeBg = EffectiveBackground;
        var themeFg = EffectiveForeground;

        // Indexed colors (SGR 30-37, 90-97, 38;5;N, ...) resolve through the theme palette here.
        // Bold does not brighten palette 0-7 (Windows Terminal's default, "intense text as
        // bright" off): bold is rendered with a bold typeface only.
        Color fg = attr.Foreground.IsDefault ? themeFg : ToWpfColor(attr.Foreground);
        Color? bg = attr.Background.IsDefault ? null : ToWpfColor(attr.Background);

        // Inverse swaps the already palette-resolved colors.
        if (attr.Flags.HasFlag(CellFlags.Inverse))
        {
            var swappedFg = bg ?? themeBg;
            bg = fg;
            fg = swappedFg;
        }

        if (isSelected)
        {
            if (_theme.SelectionBackground is { IsDefault: false } selBg)
            {
                bg = ToWpfColor(selBg);
                if (_theme.SelectionForeground is { IsDefault: false } selFg)
                    fg = ToWpfColor(selFg);
                else
                    fg = _selectionReadable.Get(fg, bg.Value);
            }
            else
            {
                var swappedFg = bg ?? themeBg;
                bg = fg;
                fg = swappedFg;
            }
        }

        return (fg, bg);
    }

    /// <summary>The attribute parts <see cref="ResolveCellColors"/> depends on are equal.</summary>
    private static bool SameColors(in TerminalAttribute a, in TerminalAttribute b) =>
        ((a.Flags ^ b.Flags) & CellFlags.Inverse) == 0 && a.Foreground.Equals(b.Foreground) && a.Background.Equals(b.Background);

    /// <summary>
    /// Inclusive column range of <paramref name="row"/> inside the selection (same rule as
    /// <see cref="TerminalSelection.IsSelected"/>), or an empty range; computed once per row.
    /// </summary>
    internal static (int From, int To) SelectedColumns((SelectionPoint Start, SelectionPoint End)? range, int row)
    {
        if (range is not { } r || row < r.Start.Row || row > r.End.Row)
            return (int.MaxValue, int.MinValue);
        var (s, e) = r;
        int from = row == s.Row ? s.Col : int.MinValue;
        int to = row == e.Row ? e.Col : int.MaxValue;
        return (from, to);
    }

    /// <summary>Renders the terminal immediately (normally scheduled via the dispatcher).</summary>
    internal void Render()
    {
        if (_session == null) return;
        _lastRenderTimestamp = Stopwatch.GetTimestamp();

        try
        {
            var view = _viewport;

            // Copy everything the frame needs while holding the buffer lock (cheap: a few
            // thousand struct copies), then draw from the copy with the lock released so output
            // parsing is never blocked by WPF text layout.
            using (_session.LockForRead())
            {
                UpdateScrollFollow(_session.Buffer.ScrollbackCount);
                // Copies the viewport (remapping rows when collapsed command blocks are in view)
                // and snapshots the visible command blocks.
                PrepareViewport(view);
            }

            using var dc = _visual.RenderOpen();
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            // Background
            dc.DrawRectangle(GetCachedBrush(EffectiveBackground), null, new Rect(0, 0, ActualWidth, ActualHeight));

            int scrollbackCount = view.ScrollbackCount;
            bool isScrolledBack = view.ScrollOffset < 0;

            // Use cached search match sets (built once in SetSearchHighlights)
            var searchMatchSet = _searchMatchSetCache ?? EmptyMatchSet;
            var currentMatchSet = _currentMatchSetCache ?? EmptyMatchSet;
            var searchMatchBrush = searchMatchSet.Count > 0 ? GetCachedBrush(Color.FromArgb(100, 0xFB, 0xBF, 0x24)) : null;
            var currentMatchBrush = currentMatchSet.Count > 0 ? GetCachedBrush(Color.FromArgb(180, 0xFB, 0x92, 0x3C)) : null;

            var selRange = _selection.GetNormalizedRange();

            if (_rowCells.Length < _cols || _runChars.Length < _cols)
            {
                _rowCells = new TerminalCell[_cols];
                _rowFg = new Color[_cols];
                _rowBg = new Color?[_cols];
                _runChars = new char[_cols];
            }

            // The cell grid starts right of the command-block gutter.
            bool gridShifted = _gridLeft > 0;
            if (gridShifted)
                dc.PushTransform(new TranslateTransform(_gridLeft, 0));

            for (int visRow = 0; visRow < _rows; visRow++)
            {
                double y = visRow * _cellHeight;

                // Pass 1: resolve colors and paint backgrounds merged into runs (also avoids
                // hairline seams between adjacent cells at fractional cell widths).
                int bgRunStart = -1;
                Color? bgRunColor = null;
                var (selFrom, selTo) = SelectedColumns(selRange, visRow);
                // Neighbouring cells usually share attributes: resolve once per attribute run.
                bool haveMemo = false;
                TerminalAttribute memoAttr = default;
                bool memoSelected = false;
                Color memoFg = default;
                Color? memoBg = null;
                for (int c = 0; c < _cols; c++)
                {
                    var cell = view.CellAt(visRow, c);
                    _rowCells[c] = cell;
                    bool selected = c >= selFrom && c <= selTo;
                    if (!haveMemo || selected != memoSelected || !SameColors(cell.Attribute, memoAttr))
                    {
                        (memoFg, memoBg) = ResolveCellColors(cell.Attribute, selected);
                        memoAttr = cell.Attribute;
                        memoSelected = selected;
                        haveMemo = true;
                    }
                    var fg = memoFg;
                    var bg = memoBg;
                    _rowFg[c] = fg;
                    _rowBg[c] = bg;

                    if (bg != bgRunColor)
                    {
                        if (bgRunColor is { } runColor)
                            DrawCellRect(dc, GetCachedBrush(runColor), bgRunStart, c - bgRunStart, y);
                        bgRunStart = c;
                        bgRunColor = bg;
                    }
                }
                if (bgRunColor is { } lastRunColor)
                    DrawCellRect(dc, GetCachedBrush(lastRunColor), bgRunStart, _cols - bgRunStart, y);

                // Highlight rules: recolor default-foreground cells of this row (render-only).
                ApplyRowHighlights(visRow);

                // Search match highlight (behind text)
                if (currentMatchBrush != null || searchMatchBrush != null)
                {
                    for (int c = 0; c < _cols; c++)
                    {
                        if (currentMatchBrush != null && currentMatchSet.Contains((visRow, c)))
                            DrawCellRect(dc, currentMatchBrush, c, 1, y);
                        else if (searchMatchBrush != null && searchMatchSet.Contains((visRow, c)))
                            DrawCellRect(dc, searchMatchBrush, c, 1, y);
                    }
                }

                // URL hover highlight
                if (_hoveredUrl is { } url && visRow == url.row)
                {
                    var urlPen = new Pen(GetCachedBrush(Color.FromRgb(0x81, 0x8C, 0xF8)), 1);
                    urlPen.Freeze();
                    dc.DrawLine(urlPen,
                        new Point(url.startCol * _cellWidth, y + _cellHeight - 1),
                        new Point((url.endCol + 1) * _cellWidth, y + _cellHeight - 1));
                }

                // Pass 2: text, batched into runs of ASCII with identical style.
                int runStartCol = -1;
                Color runFgColor = default;
                bool runBold = false, runItalic = false, runDim = false;
                bool runUnderline = false, runStrikethrough = false;
                _runLength = 0;

                for (int c = 0; c < _cols; c++)
                {
                    var cell = _rowCells[c];
                    var flags = cell.Attribute.Flags;

                    // Hidden (SGR 8) and blank cells draw no glyphs; wide-char continuation
                    // cells ('\0', width 0) are covered by the glyph in the previous cell.
                    bool hasChar = cell.Character != '\0' && cell.Character != ' ' && !flags.HasFlag(CellFlags.Hidden);
                    if (!hasChar)
                    {
                        if (runStartCol >= 0)
                        {
                            FlushTextRun(dc, dpi, y, runStartCol, runFgColor, runBold, runItalic, runDim, runUnderline, runStrikethrough);
                            runStartCol = -1;
                        }
                        continue;
                    }

                    var fgColor = _rowFg[c];
                    bool bold = flags.HasFlag(CellFlags.Bold);
                    bool italic = flags.HasFlag(CellFlags.Italic);
                    bool dim = flags.HasFlag(CellFlags.Dim);
                    bool underline = flags.HasFlag(CellFlags.Underline);
                    bool strikethrough = flags.HasFlag(CellFlags.Strikethrough);

                    // Non-ASCII glyphs (icons, emoji, CJK, combining sequences) often come from
                    // fallback fonts with different advance widths, so draw each one on its own
                    // at its grid column instead of letting it shift the rest of the run.
                    if (cell.Character > '\x7E' || cell.Width == 2 || cell.Combining != null)
                    {
                        if (runStartCol >= 0)
                        {
                            FlushTextRun(dc, dpi, y, runStartCol, runFgColor, runBold, runItalic, runDim, runUnderline, runStrikethrough);
                            runStartCol = -1;
                        }

                        _textRunBuffer.Clear();
                        AppendGlyphText(_textRunBuffer, cell);
                        FlushTextRun(dc, dpi, y, c, fgColor, bold, italic, dim, underline, strikethrough,
                            cellCount: Math.Max(1, cell.Width), singleGlyph: true);
                        _textRunBuffer.Clear();
                        continue;
                    }

                    // Style changed? Flush the current run first
                    if (runStartCol >= 0 && (fgColor != runFgColor || bold != runBold ||
                        italic != runItalic || dim != runDim ||
                        underline != runUnderline || strikethrough != runStrikethrough))
                    {
                        FlushTextRun(dc, dpi, y, runStartCol, runFgColor, runBold, runItalic, runDim, runUnderline, runStrikethrough);
                        runStartCol = -1;
                    }

                    // Start new run or continue existing
                    if (runStartCol < 0)
                    {
                        runStartCol = c;
                        runFgColor = fgColor;
                        runBold = bold;
                        runItalic = italic;
                        runDim = dim;
                        runUnderline = underline;
                        runStrikethrough = strikethrough;
                        _runLength = 0;
                    }

                    _runChars[_runLength++] = cell.Character;
                }

                // Flush final run for this row
                if (runStartCol >= 0)
                    FlushTextRun(dc, dpi, y, runStartCol, runFgColor, runBold, runItalic, runDim, runUnderline, runStrikethrough);
            }

            // Cursor (only when viewing live buffer)
            if (!isScrolledBack && view.CursorVisible)
                DrawCursor(dc, view, dpi);

            DrawPlaceholderRows(dc, dpi);
            DrawFileLinkHover(dc);
            if (gridShifted)
                dc.Pop();

            // Command blocks: gutter marks, hover highlight + toolbar, sticky header (control coordinates).
            DrawBlockDecorations(dc, dpi, isScrolledBack);
            DrawOverlayTexts(dc, dpi);

            // Visual bell flash
            if (DateTime.UtcNow < _bellFlashUntil)
            {
                dc.DrawRectangle(GetCachedBrush(Color.FromArgb(25, 255, 255, 255)), null,
                    new Rect(0, 0, ActualWidth, ActualHeight));
            }

            // Notification ring / focus indicator (drawn last so cell backgrounds can't cover them)
            if (HasNotification)
            {
                var notifPen = new Pen(GetCachedBrush(Color.FromArgb(180, 0x63, 0x66, 0xF1)), 2);
                notifPen.Freeze();
                dc.DrawRoundedRectangle(null, notifPen, new Rect(1, 1, Math.Max(0, ActualWidth - 2), Math.Max(0, ActualHeight - 2)), 4, 4);
            }

            if (IsPaneFocused)
            {
                var focusPen = new Pen(GetCachedBrush(Color.FromArgb(50, 0x81, 0x8C, 0xF8)), 1);
                focusPen.Freeze();
                dc.DrawRectangle(null, focusPen, new Rect(0, 0, ActualWidth, ActualHeight));
            }

            // Scrollback indicator
            if (isScrolledBack)
            {
                int linesBack = -view.ScrollOffset;
                string indicator = $"[{linesBack}/{scrollbackCount}]";
                var indicatorText = new FormattedText(
                    indicator,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    _typeface,
                    10,
                    GetCachedBrush(Color.FromArgb(160, 0x81, 0x8C, 0xF8)),
                    dpi);
                double iw = indicatorText.WidthIncludingTrailingWhitespace + 12;
                double ih = indicatorText.Height + 4;
                double ix = ActualWidth - iw - 8;
                dc.DrawRoundedRectangle(
                    GetCachedBrush(Color.FromArgb(200, 0x14, 0x14, 0x14)), null,
                    new Rect(ix, 6, iw, ih), 4, 4);
                dc.DrawText(indicatorText, new Point(ix + 6, 8));
            }
        }
        catch (Exception ex)
        {
            RenderFailures++;
            Debug.WriteLine($"[TerminalControl] Render failed: {ex}");
        }
    }

    private static void AppendGlyphText(StringBuilder sb, TerminalCell cell)
    {
        sb.Append(cell.Character);
        if (cell.LowSurrogate != '\0')
            sb.Append(cell.LowSurrogate);
        if (cell.Combining != null)
            sb.Append(cell.Combining);
    }

    private void DrawCellRect(DrawingContext dc, Brush brush, int col, int count, double y) =>
        dc.DrawRectangle(brush, null, new Rect(col * _cellWidth, y, count * _cellWidth, _cellHeight));

    /// <summary>Effective cursor shape: an app's DECSCUSR request wins over the user setting.</summary>
    private (string Shape, bool Blink) GetCursorShape(int cursorStyle) => cursorStyle switch
    {
        1 => ("block", true),
        2 => ("block", false),
        3 => ("underline", true),
        4 => ("underline", false),
        5 => ("bar", true),
        6 => ("bar", false),
        _ => ((_cursorStyle ?? "bar").ToLowerInvariant(), _cursorBlink),
    };

    /// <summary>Cursor cell rectangle in DIPs (covers both cells of a wide character).</summary>
    internal Rect? GetCursorRect()
    {
        if (_session == null) return null;
        using (_session.LockForRead())
        {
            var buffer = _session.Buffer;
            if (buffer.Rows <= 0 || buffer.Cols <= 0) return null;

            int row = Math.Clamp(buffer.CursorRow, 0, buffer.Rows - 1);
            int col = Math.Clamp(buffer.CursorCol, 0, buffer.Cols - 1);
            var rect = CursorRect(row, col, buffer.Cols, (r, c) => buffer.CellAt(r, c));
            rect.X += _gridLeft;
            return rect;
        }
    }

    /// <summary>Cursor rect from the cursor position; steps back onto a wide glyph's first cell.</summary>
    private Rect CursorRect(int row, int col, int cols, Func<int, int, TerminalCell> cellAt)
    {
        var cell = cellAt(row, col);
        if (cell.Width == 0 && cell.Character == '\0' && col > 0 && cellAt(row, col - 1).Width == 2)
        {
            col--;
            cell = cellAt(row, col);
        }

        int span = cell.Width == 2 && col + 1 < cols ? 2 : 1;
        return new Rect(col * _cellWidth, row * _cellHeight, span * _cellWidth, _cellHeight);
    }

    /// <summary>Cell under a point in control coordinates (the gutter maps to column 0).</summary>
    private (int Row, int Col) CellFromPoint(Point pos) => (
        Math.Clamp((int)(pos.Y / _cellHeight), 0, Math.Max(0, _rows - 1)),
        Math.Clamp((int)((pos.X - _gridLeft) / _cellWidth), 0, Math.Max(0, _cols - 1)));

    private void DrawCursor(DrawingContext dc, TerminalViewport view, double dpi)
    {
        if (view.BufferRows <= 0 || view.BufferCols <= 0)
            return;

        // Only drawn for the live view, where view row == buffer row.
        var rect = CursorRect(view.CursorRow, view.CursorCol, view.BufferCols, view.CellAt);

        int row = (int)Math.Round(rect.Y / _cellHeight);
        int col = (int)Math.Round(rect.X / _cellWidth);
        if (row >= _rows || col >= _cols)
            return;

        var cell = view.CellAt(row, col);
        int cellSpan = (int)Math.Round(rect.Width / _cellWidth);
        var cursorColor = _theme.CursorColor is { IsDefault: false } cc ? ToWpfColor(cc) : EffectiveForeground;

        if (!IsPaneFocused)
        {
            // Unfocused panes show a hollow block so the cursor position stays visible.
            var pen = new Pen(GetCachedBrush(Color.FromArgb(160, cursorColor.R, cursorColor.G, cursorColor.B)), 1);
            pen.Freeze();
            dc.DrawRectangle(null, pen, new Rect(rect.X + 0.5, rect.Y + 0.5, Math.Max(0, rect.Width - 1), Math.Max(0, rect.Height - 1)));
            return;
        }

        var (shape, blink) = GetCursorShape(view.CursorStyle);
        if (blink && !_cursorVisible)
            return;

        var cursorBrush = GetCachedBrush(cursorColor);
        switch (shape)
        {
            case "block":
                dc.DrawRectangle(cursorBrush, null, rect);
                // Redraw the glyph under the block in the cell's background color so it stays legible.
                if (cell.Character != '\0' && cell.Character != ' ' && !cell.Attribute.Flags.HasFlag(CellFlags.Hidden))
                {
                    var (_, cellBg) = ResolveCellColors(cell.Attribute, isSelected: false);
                    var textColor = cellBg ?? EffectiveBackground;
                    if (ContrastRatio(textColor, cursorColor) < 1.5)
                        textColor = ContrastingColor(cursorColor);
                    var flags = cell.Attribute.Flags;
                    _textRunBuffer.Clear();
                    AppendGlyphText(_textRunBuffer, cell);
                    FlushTextRun(dc, dpi, rect.Y, col, textColor, flags.HasFlag(CellFlags.Bold), flags.HasFlag(CellFlags.Italic),
                        dim: false, underline: false, strikethrough: false, cellCount: cellSpan, singleGlyph: true);
                    _textRunBuffer.Clear();
                }
                break;
            case "underline":
                dc.DrawRectangle(cursorBrush, null, new Rect(rect.X, rect.Bottom - 2, rect.Width, 2));
                break;
            default:
                dc.DrawRectangle(cursorBrush, null, new Rect(rect.X, rect.Y, 2, rect.Height));
                break;
        }
    }

    /// <summary>
    /// Draws a batched text run and its decorations (underline/strikethrough).
    /// Single glyphs are fitted into their cells: fallback-font icons/emoji wider than the
    /// cell are scaled down, and wide glyphs are centered in their two cells.
    /// </summary>
    private void FlushTextRun(DrawingContext dc, double dpi, double y, int startCol,
        Color fgColor, bool bold, bool italic, bool dim, bool underline, bool strikethrough,
        int cellCount = -1, bool singleGlyph = false)
    {
        // ASCII runs come from _runChars, single glyphs (non-ASCII, cursor) from _textRunBuffer.
        int length = singleGlyph ? _textRunBuffer.Length : _runLength;
        if (length == 0) return;

        var brush = dim
            ? GetCachedBrush(Color.FromArgb(128, fgColor.R, fgColor.G, fgColor.B))
            : GetCachedBrush(fgColor);
        var tf = GetTypeface(bold, italic);

        double x = startCol * _cellWidth;
        double runWidth = (cellCount > 0 ? cellCount : length) * _cellWidth;

        if (singleGlyph)
        {
            // Drawn on its own and measured, exactly as before (fallback fonts, scaling, centering).
            var text = new FormattedText(
                _textRunBuffer.ToString(),
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                tf,
                _fontSize,
                brush,
                dpi);
            double glyphWidth = text.WidthIncludingTrailingWhitespace;
            if (glyphWidth > runWidth + 0.5)
            {
                double scale = runWidth / glyphWidth;
                dc.PushTransform(new ScaleTransform(scale, scale, x, y + _cellHeight / 2));
                dc.DrawText(text, new Point(x, y));
                dc.Pop();
            }
            else
            {
                double offset = cellCount == 2 ? Math.Max(0, (runWidth - glyphWidth) / 2) : 0;
                dc.DrawText(text, new Point(x + offset, y));
            }
        }
        else
        {
            var chars = _runChars.AsSpan(0, length);
            if (!_textRuns.TryDraw(dc, chars, tf, bold, italic, _fontSize, dpi, brush, new Point(x, y)))
            {
                var text = new FormattedText(chars.ToString(), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    tf, _fontSize, brush, dpi);
                dc.DrawText(text, new Point(x, y));
            }
        }

        if (underline)
            dc.DrawLine(GetCachedPen(brush), new Point(x, y + _cellHeight - 1), new Point(x + runWidth, y + _cellHeight - 1));

        if (strikethrough)
            dc.DrawLine(GetCachedPen(brush), new Point(x, y + _cellHeight / 2), new Point(x + runWidth, y + _cellHeight / 2));
    }

    private Pen GetCachedPen(SolidColorBrush brush)
    {
        if (_penCache.TryGetValue(brush.Color, out var pen))
            return pen;
        pen = new Pen(brush, 1);
        pen.Freeze();
        _penCache[brush.Color] = pen;
        return pen;
    }

    /// <summary>
    /// Converts a cell/theme color to WPF, resolving palette indices through the active theme's
    /// palette (16 entries normally; 256 if the theme defines them, else the xterm cube/greys).
    /// </summary>
    internal Color ToWpfColor(TerminalColor c)
    {
        if (c.IsDefault)
            return Colors.Transparent;

        var rgb = c.Resolve(_theme.Palette);
        return Color.FromRgb(rgb.R, rgb.G, rgb.B);
    }

    // --- Mouse reporting ---

    private bool IsMouseTrackingActive =>
        _session?.Buffer.MouseEnabled == true;

    private void SendMouseReport(int button, int col, int row, bool press)
    {
        if (_session == null) return;
        var buf = _session.Buffer;
        if (!buf.MouseEnabled) return;

        col = Math.Clamp(col, 0, buf.Cols - 1);
        row = Math.Clamp(row, 0, buf.Rows - 1);

        if (buf.MouseSgrExtended)
        {
            char suffix = press ? 'M' : 'm';
            _session.Write($"\x1b[<{button};{col + 1};{row + 1}{suffix}");
        }
        else if (press)
        {
            char cb = (char)(button + 32);
            char cx = (char)(col + 33);
            char cy = (char)(row + 33);
            _session.Write($"\x1b[M{cb}{cx}{cy}");
        }
    }

    // --- Keyboard input ---

    private void EnsureLiveView()
    {
        if (_session == null)
            return;

        if (_scrollOffset == 0 && _followOutput)
            return;

        _scrollOffset = 0;
        _followOutput = true;
        _lastScrollbackCount = _session.Buffer.ScrollbackCount;
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    internal void TrackInputText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\b':
                    if (_inputLineBuffer.Length > 0)
                        _inputLineBuffer.Length--;
                    break;

                case '\r':
                case '\n':
                    SubmitBufferedCommand(allowInterception: false);
                    break;

                default:
                    if (!char.IsControl(ch))
                    {
                        _inputLineBuffer.Append(ch);

                        if (_inputLineBuffer.Length > 4096)
                            _inputLineBuffer.Remove(0, _inputLineBuffer.Length - 4096);
                    }
                    break;
            }
        }
    }

    private void SubmitBufferedCommand(bool allowInterception)
    {
        var rawCommand = _inputLineBuffer.ToString();
        var command = rawCommand.Trim();
        _inputLineBuffer.Clear();

        if (string.IsNullOrWhiteSpace(command))
            return;

        if (allowInterception && TryInterceptCommand(command))
        {
            _suppressNextEnterToShell = true;

            // The command text has already been sent character-by-character to the shell.
            // Cancel the current input line so a subsequent newline from agent output
            // cannot execute the intercepted handler command.
            if (_session != null)
                _session.Write("\x03");
            return;
        }

        CommandSubmitted?.Invoke(command);
    }

    private bool TryInterceptCommand(string command)
    {
        var handlers = CommandInterceptRequested;
        if (handlers == null)
            return false;

        foreach (var callback in handlers.GetInvocationList().OfType<Func<string, bool>>())
        {
            try
            {
                if (callback(command))
                    return true;
            }
            catch
            {
                // Ignore handler failures to avoid breaking terminal input.
            }
        }

        return false;
    }

    private bool CopySelectionToClipboard()
    {
        if (_session == null || !_selection.HasSelection)
            return false;

        string text = GetSelectedTextLocked();
        if (string.IsNullOrEmpty(text))
            return false;

        Clipboard.SetText(text);
        _selection.ClearSelection();
        return true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_session == null) return;

        // Alt combos and F10 arrive as Key.System with the real key in SystemKey.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Keys consumed by an IME or a dead-key composition produce TextInput later; never
        // forward them here as well, or the character would be sent twice.
        if (key is Key.ImeProcessed or Key.DeadCharProcessed or Key.None)
            return;

        if (HandleKey(key, Keyboard.Modifiers))
            e.Handled = true;
    }

    /// <summary>
    /// Translates a key press into terminal input. Returns true when the key was consumed (in
    /// which case WPF will not raise TextInput for it). Printable characters return false and
    /// are delivered once, via <see cref="OnTextInput"/>.
    /// </summary>
    internal bool HandleKey(Key key, ModifierKeys modifiers)
    {
        if (_session == null) return false;

        bool ctrl = modifiers.HasFlag(ModifierKeys.Control);
        bool shift = modifiers.HasFlag(ModifierKeys.Shift);
        bool alt = modifiers.HasFlag(ModifierKeys.Alt);

        // Let application-level shortcuts bubble to MainWindow.
        // Ctrl+Alt combos (pane focus, and AltGr characters which arrive via TextInput),
        // Ctrl+Tab (surface cycling), Ctrl+Shift combos (split, zoom, search, etc.) and Alt+F4.
        if (ctrl && alt) return false;
        // Ctrl+Shift+Up/Down: previous/next command block (unbound before; falls through without blocks).
        if (ctrl && shift && (key is Key.Up or Key.Down) && NavigateBlocks(key == Key.Up ? -1 : 1)) return true;
        if (ctrl && shift) return false;
        if (ctrl && key == Key.Tab) return false;
        if (alt && key == Key.F4) return false;

        // Ctrl+Backspace: delete previous word (send Ctrl+W / unix-word-rubout)
        if (ctrl && key == Key.Back)
        {
            _inputLineBuffer.Clear();
            EnsureLiveView();
            WriteUserInput("\x17");
            return true;
        }

        // Terminal shortcuts
        if (ctrl && key == Key.C)
        {
            if (!CopySelectionToClipboard())
            {
                // Forward Ctrl+C to shell as interrupt when no selection is active.
                _inputLineBuffer.Clear();
                EnsureLiveView();
                WriteUserInput("\x03");
            }

            return true;
        }

        if ((ctrl && key == Key.V) || (shift && key == Key.Insert))
        {
            PasteFromClipboard();
            return true;
        }

        if (ctrl && key == Key.Insert)
        {
            _ = CopySelectionToClipboard();
            return true;
        }

        // Forward Ctrl+letter as control bytes (e.g. Ctrl+X => 0x18) for TUI apps like nano.
        if (ctrl && TryGetCtrlLetterSequence(key, out var ctrlSequence))
        {
            _inputLineBuffer.Clear();
            EnsureLiveView();
            WriteUserInput(ctrlSequence);
            return true;
        }

        // Alt+letter/digit => ESC prefix (meta), e.g. PSReadLine/readline word commands.
        if (alt && !ctrl && TryGetAltSequence(key, shift, out var altSequence))
        {
            EnsureLiveView();
            WriteUserInput(altSequence);
            return true;
        }

        bool appCursor = _session.Buffer.ApplicationCursorKeys;
        string? sequence = KeyToVtSequence(key, modifiers, appCursor);
        if (sequence == null)
            return false;

        if (key == Key.Back)
        {
            TrackInputText("\b");
        }
        else if (key == Key.Enter)
        {
            SubmitBufferedCommand(allowInterception: true);
            if (_suppressNextEnterToShell)
            {
                _suppressNextEnterToShell = false;
                return true;
            }
        }

        EnsureLiveView();
        WriteUserInput(sequence);
        _selection.ClearSelection();
        return true;
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        if (_session == null || string.IsNullOrEmpty(e.Text)) return;
        e.Handled = true;
        HandleTextInput(e.Text);
    }

    /// <summary>
    /// Sends typed text to the shell. Enter, Backspace, Tab, Escape and Ctrl+letters are
    /// written by <see cref="HandleKey"/>; their TextInput echoes are dropped here so each
    /// key reaches the shell exactly once.
    /// </summary>
    internal void HandleTextInput(string text)
    {
        if (_session == null || string.IsNullOrEmpty(text)) return;

        // KeyDown handles Enter (including intercepted commands); never send CR/LF twice.
        if (text.Contains('\r') || text.Contains('\n'))
            return;

        // Control characters (Ctrl+letter, Backspace, Tab, Escape) were already sent from
        // KeyDown; only printable text is forwarded from here.
        var printable = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (!char.IsControl(ch))
                printable.Append(ch);
        }

        if (printable.Length == 0)
            return;

        var toSend = printable.ToString();
        EnsureLiveView();
        TrackInputText(toSend);
        WriteUserInput(toSend);
        _selection.ClearSelection();
    }

    /// <summary>Writes keyboard/paste input to the session and reports it (Teams cancels questions the user answered here).</summary>
    private void WriteUserInput(string data)
    {
        if (_session == null) return;
        _navBlock = null;
        _session.Write(data);
        UserInputWritten?.Invoke();
    }

    private void PasteFromClipboard()
    {
        if (_session == null) return;
        if (!TryGetClipboardPasteText(out var text)) return;

        PasteText(text);
    }

    private void PasteText(string text)
    {
        if (_session == null || string.IsNullOrEmpty(text)) return;

        EnsureLiveView();
        TrackInputText(text);

        if (_session.Buffer.BracketedPasteMode)
            WriteUserInput("\x1b[200~" + text + "\x1b[201~");
        else
            WriteUserInput(text);
    }

    private static bool HasClipboardPasteContent()
    {
        try
        {
            return Clipboard.ContainsText()
                || Clipboard.ContainsFileDropList()
                || Clipboard.ContainsImage();
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetClipboardPasteText(out string text)
    {
        text = string.Empty;

        try
        {
            if (Clipboard.ContainsText())
            {
                text = Clipboard.GetText();
                return !string.IsNullOrEmpty(text);
            }

            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                var paths = files.Cast<string>()
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .ToArray();

                if (paths.Length > 0)
                {
                    text = string.Join(" ", paths.Select(QuotePathForShell));
                    return true;
                }
            }

            if (Clipboard.ContainsImage())
            {
                var image = Clipboard.GetImage();
                if (image != null)
                {
                    var tempPath = SaveBitmapSourceToTempFile(image);
                    if (!string.IsNullOrWhiteSpace(tempPath))
                    {
                        text = QuotePathForShell(tempPath);
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Ignore clipboard race/format exceptions and treat as unavailable.
        }

        return false;
    }

    private static string? SaveBitmapSourceToTempFile(BitmapSource image)
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "ShepherdTerm", "clipboard-images");
            Directory.CreateDirectory(dir);

            var fileName = $"sterm-clipboard-{DateTime.Now:yyyyMMdd-HHmmssfff}.png";
            var fullPath = Path.Combine(dir, fileName);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));

            using var stream = File.Create(fullPath);
            encoder.Save(stream);

            return fullPath;
        }
        catch
        {
            return null;
        }
    }

    private static string QuotePathForShell(string path)
    {
        if (path.IndexOfAny([' ', '\t', '\n', '\r', '"']) < 0)
            return path;

        return "\"" + path.Replace("\"", "\\\"") + "\"";
    }

    private static bool HasDropContent(IDataObject? data)
    {
        if (data == null)
            return false;

        try
        {
            return data.GetDataPresent(DataFormats.FileDrop)
                || data.GetDataPresent(DataFormats.UnicodeText)
                || data.GetDataPresent(DataFormats.Text)
                || data.GetDataPresent(DataFormats.Bitmap)
                || data.GetDataPresent("PNG");
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetDropPasteText(IDataObject? data, out string text)
    {
        text = string.Empty;
        if (data == null)
            return false;

        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop) &&
                data.GetData(DataFormats.FileDrop) is string[] files &&
                files.Length > 0)
            {
                text = string.Join(" ", files
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Select(QuotePathForShell));
                return !string.IsNullOrWhiteSpace(text);
            }

            if (data.GetDataPresent(DataFormats.UnicodeText) &&
                data.GetData(DataFormats.UnicodeText) is string unicodeText &&
                !string.IsNullOrEmpty(unicodeText))
            {
                text = unicodeText;
                return true;
            }

            if (data.GetDataPresent(DataFormats.Text) &&
                data.GetData(DataFormats.Text) is string plainText &&
                !string.IsNullOrEmpty(plainText))
            {
                text = plainText;
                return true;
            }

            if (TryGetDropBitmapSource(data, out var bitmap))
            {
                var tempPath = SaveBitmapSourceToTempFile(bitmap);
                if (!string.IsNullOrWhiteSpace(tempPath))
                {
                    text = QuotePathForShell(tempPath);
                    return true;
                }
            }
        }
        catch
        {
            // Ignore drag-data conversion failures.
        }

        return false;
    }

    private static bool TryGetDropBitmapSource(IDataObject data, out BitmapSource bitmap)
    {
        bitmap = null!;

        if (data.GetDataPresent(DataFormats.Bitmap))
        {
            var value = data.GetData(DataFormats.Bitmap);
            if (value is BitmapSource bitmapSource)
            {
                bitmap = bitmapSource;
                return true;
            }
        }

        if (data.GetDataPresent("PNG"))
        {
            var value = data.GetData("PNG");
            if (value is MemoryStream memoryStream)
            {
                memoryStream.Position = 0;
                var frame = BitmapFrame.Create(memoryStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                frame.Freeze();
                bitmap = frame;
                return true;
            }

            if (value is byte[] bytes && bytes.Length > 0)
            {
                using var stream = new MemoryStream(bytes, writable: false);
                var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                frame.Freeze();
                bitmap = frame;
                return true;
            }
        }

        return false;
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        base.OnDragEnter(e);
        e.Effects = HasDropContent(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        e.Effects = HasDropContent(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    protected override void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);
        Focus();
        FocusRequested?.Invoke();

        if (_session != null && TryGetDropPasteText(e.Data, out var text))
        {
            PasteText(text);
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    // --- Mouse input ---

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        FocusRequested?.Invoke();
        HandleLeftButtonDown(e.GetPosition(this), Keyboard.Modifiers, e.ClickCount);
        e.Handled = true;
    }

    /// <summary>Left click at a point (control coordinates); also driven directly by UI tests.</summary>
    internal void HandleLeftButtonDown(Point pos, ModifierKeys modifiers, int clickCount)
    {
        if (_cols <= 0 || _rows <= 0) return;

        var (row, col) = CellFromPoint(pos);

        // Block toolbar, collapsed-output placeholder, sticky header.
        if (TryHandleBlockClick(pos, row))
            return;

        // Ctrl+Click for URL opening
        if (modifiers.HasFlag(ModifierKeys.Control) && _hoveredUrl.HasValue)
        {
            try
            {
                Process.Start(new ProcessStartInfo(_hoveredUrl.Value.url) { UseShellExecute = true });
            }
            catch { }
            return;
        }

        // Ctrl+Click on a file path
        if (modifiers.HasFlag(ModifierKeys.Control) && TryOpenHoveredFileLink())
            return;

        // Mouse reporting (bypass selection when app requests mouse)
        if (IsMouseTrackingActive)
        {
            SendMouseReport(0, col, row, true);
            _mouseDown = true;
            CaptureMouse();
            return;
        }

        if (clickCount == 2 && _session != null)
        {
            using (_session.LockForRead())
                _selection.SelectWord(_session.Buffer, row, col, ScrollOffsetForRow(row));
        }
        else if (clickCount == 3 && _session != null)
        {
            _selection.SelectLine(row, _session.Buffer.Cols);
        }
        else
        {
            _selection.StartSelection(row, col);
            _mouseDown = true;
            CaptureMouse();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        HandleMouseMoveAt(e.GetPosition(this), Keyboard.Modifiers);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        ClearBlockHover();
    }

    /// <summary>Pointer moved to a point (control coordinates); also driven directly by UI tests.</summary>
    internal void HandleMouseMoveAt(Point pos, ModifierKeys modifiers)
    {
        if (_cols <= 0 || _rows <= 0) return;

        var (row, col) = CellFromPoint(pos);

        if (!_mouseDown)
            UpdateBlockHover(pos, row);

        // URL / file path detection (Ctrl held) — cache scanned links per row of the rendered view
        // (what is on screen, also when scrolled back or with collapsed blocks).
        if (modifiers.HasFlag(ModifierKeys.Control) && _session != null && row < _viewport.ViewRows)
        {
            // Only re-scan when the row (or the frame) changes
            if (row != _lastUrlRow || _linkScanFrame != _frameNumber)
            {
                _lastUrlRow = row;
                _linkScanFrame = _frameNumber;
                var rowCells = _viewport.Lines[row];
                string lineText = UrlDetector.GetRowText(rowCells.AsSpan(0, Math.Min(_viewport.ViewCols, rowCells.Length)));
                _cachedRowUrls = UrlDetector.FindUrls(lineText);
                _cachedRowText = lineText;
            }

            // Check cached URLs for hit at current column
            var oldHover = _hoveredUrl;
            _hoveredUrl = null;
            if (_cachedRowUrls != null)
            {
                foreach (var (startCol, endCol, url) in _cachedRowUrls)
                {
                    if (col >= startCol && col <= endCol)
                    {
                        _hoveredUrl = (row, startCol, endCol, url);
                        break;
                    }
                }
            }

            bool pathChanged = UpdateFileLinkHover(_hoveredUrl.HasValue ? null : _cachedRowText, row, col);
            Cursor = _hoveredUrl.HasValue || _hoveredPath != null ? Cursors.Hand : Cursors.Arrow;
            if (_hoveredUrl != oldHover || pathChanged)
                RequestRender(System.Windows.Threading.DispatcherPriority.Render);
        }
        else if (_hoveredUrl.HasValue || _hoveredPath != null)
        {
            _hoveredUrl = null;
            _hoveredPath = null;
            _lastUrlRow = -1;
            _cachedRowUrls = null;
            Cursor = Cursors.Arrow;
            RequestRender(System.Windows.Threading.DispatcherPriority.Render);
        }

        // Mouse reporting (motion events)
        if (IsMouseTrackingActive && _mouseDown)
        {
            var buf = _session!.Buffer;
            if (buf.MouseTrackingButton || buf.MouseTrackingAny)
            {
                SendMouseReport(32, col, row, true); // 32 = motion flag
            }
            return;
        }
        if (IsMouseTrackingActive && _session!.Buffer.MouseTrackingAny)
        {
            SendMouseReport(35, col, row, true); // 35 = no-button motion
            return;
        }

        // Selection drag
        if (_mouseDown && !IsMouseTrackingActive)
        {
            _selection.ExtendSelection(row, col);
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (IsMouseTrackingActive && _mouseDown && _cols > 0 && _rows > 0)
        {
            var (row, col) = CellFromPoint(e.GetPosition(this));
            SendMouseReport(0, col, row, false);
        }

        if (_mouseDown)
        {
            _mouseDown = false;
            ReleaseMouseCapture();
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);

        if (IsMouseTrackingActive)
        {
            if (_cols <= 0 || _rows <= 0) return;

            var (row, col) = CellFromPoint(e.GetPosition(this));
            SendMouseReport(2, col, row, true);
            return;
        }

        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
        };

        var menuItemStyle = new Style(typeof(MenuItem));
        menuItemStyle.Setters.Add(new Setter(Control.ForegroundProperty, new SolidColorBrush(Color.FromRgb(0xE2, 0xE2, 0xE9))));
        menuItemStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        menuItemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 5, 8, 5)));
        menuItemStyle.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));

        var separatorStyle = new Style(typeof(Separator));
        separatorStyle.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x3C))));
        separatorStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(4, 2, 4, 2)));

        menu.Resources.Add(typeof(MenuItem), menuItemStyle);
        menu.Resources.Add(typeof(Separator), separatorStyle);

        // Copy
        var copyItem = new MenuItem { Header = "Copy", InputGestureText = "Ctrl+C" };
        copyItem.Icon = MakeIcon("\uE8C8");
        copyItem.IsEnabled = _selection.HasSelection;
        copyItem.Click += (_, _) =>
        {
            if (_session != null)
            {
                string text = GetSelectedTextLocked();
                if (!string.IsNullOrEmpty(text)) Clipboard.SetText(text);
                _selection.ClearSelection();
            }
        };
        menu.Items.Add(copyItem);

        // Paste
        var pasteItem = new MenuItem { Header = "Paste", InputGestureText = "Ctrl+V" };
        pasteItem.Icon = MakeIcon("\uE77F");
        pasteItem.IsEnabled = HasClipboardPasteContent();
        pasteItem.Click += (_, _) => PasteFromClipboard();
        menu.Items.Add(pasteItem);

        // Select All
        var selectAllItem = new MenuItem { Header = "Select All" };
        selectAllItem.Icon = MakeIcon("\uE8B3");
        selectAllItem.Click += (_, _) =>
        {
            if (_session != null)
                _selection.SelectAll(_session.Buffer.Rows, _session.Buffer.Cols);
        };
        menu.Items.Add(selectAllItem);

        menu.Items.Add(new Separator());

        // Split Right
        var splitRight = new MenuItem { Header = "Split Right", InputGestureText = "Ctrl+D" };
        splitRight.Icon = MakeIcon("\uE745");
        splitRight.Click += (_, _) => SplitRequested?.Invoke(SplitDirection.Vertical);
        menu.Items.Add(splitRight);

        // Split Down
        var splitDown = new MenuItem { Header = "Split Down", InputGestureText = "Ctrl+Shift+D" };
        splitDown.Icon = MakeIcon("\uE74B");
        splitDown.Click += (_, _) => SplitRequested?.Invoke(SplitDirection.Horizontal);
        menu.Items.Add(splitDown);

        menu.Items.Add(new Separator());

        // Zoom
        var isZoomed = IsSurfaceZoomed;
        var zoom = new MenuItem
        {
            Header = isZoomed ? "Unzoom Pane" : "Zoom Pane",
            InputGestureText = "Ctrl+Shift+Z",
            IsCheckable = true,
            IsChecked = isZoomed,
        };
        zoom.Icon = MakeIcon(isZoomed ? "\uE73F" : "\uE740");
        zoom.Click += (_, _) => ZoomRequested?.Invoke();
        menu.Items.Add(zoom);

        // Close Pane
        var closePane = new MenuItem { Header = "Close Pane" };
        closePane.Icon = MakeIcon("\uE711");
        closePane.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
        closePane.Click += (_, _) => ClosePaneRequested?.Invoke();
        menu.Items.Add(closePane);

        menu.Items.Add(new Separator());

        // Clear Terminal
        var clear = new MenuItem { Header = "Clear Terminal" };
        clear.Icon = MakeIcon("\uE894");
        clear.Click += (_, _) =>
        {
            ClearRequested?.Invoke();
            ClearTerminalView();
        };
        menu.Items.Add(clear);

        // Search
        var search = new MenuItem { Header = "Search", InputGestureText = "Ctrl+Shift+F" };
        search.Icon = MakeIcon("\uE721");
        search.Click += (_, _) => SearchRequested?.Invoke();
        menu.Items.Add(search);

        AddQuickKeysMenuItem(menu);

        menu.IsOpen = true;
        e.Handled = true;
    }

    private static TextBlock MakeIcon(string glyph) =>
        new() { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12 };

    private void ClearTerminalView()
    {
        if (_session == null) return;

        using (_session.LockForRead())
        {
            _session.Buffer.ClearScreenAndScrollback();
            _session.Buffer.MoveCursorTo(0, 0);
            _session.Blocks.Clear();
            _lastScrollbackCount = _session.Buffer.ScrollbackCount;
        }
        _scrollOffset = 0;
        _followOutput = true;
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);

        // Ask shell to repaint prompt where supported.
        _session.Write("\x0c");
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_session == null) return;

        // Touchpads and smooth-scrolling mice send many small deltas per gesture (a fraction of the
        // 120-unit notch each). Accumulate them so scrolling is proportional, like Windows Terminal,
        // instead of moving a fixed amount per event.
        int lines = WheelLines(e.Delta);
        e.Handled = true;
        if (lines == 0) return;

        // Mouse wheel reporting: one report per line scrolled.
        if (IsMouseTrackingActive)
        {
            if (_cols <= 0 || _rows <= 0) return;

            var (row, col) = CellFromPoint(e.GetPosition(this));
            int button = lines < 0 ? 64 : 65; // 64 = scroll up, 65 = scroll down
            for (int i = 0; i < Math.Min(Math.Abs(lines), 10); i++)
                SendMouseReport(button, col, row, true);
            return;
        }

        ScrollByLines(lines);
    }

    /// <summary>Scrolls the view by view rows (negative = up); a collapsed block's placeholder counts as one row.</summary>
    internal void ScrollByLines(int lines)
    {
        if (_session == null) return;
        using (_session.LockForRead())
        {
            int scrollback = _session.Buffer.ScrollbackCount;
            _scratchHidden.Clear();
            CollectHiddenRanges(_scratchHidden);
            _scrollOffset = _scratchHidden.Count > 0
                ? BlockViewMap.Step(scrollback + Math.Clamp(_scrollOffset, -scrollback, 0), lines, scrollback, _scratchHidden) - scrollback
                : Math.Clamp(_scrollOffset + lines, -scrollback, 0);
            _followOutput = _scrollOffset == 0;
            _lastScrollbackCount = scrollback;
        }
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    private int _wheelRemainder;

    /// <summary>
    /// Lines to scroll for a wheel delta (negative = up), using the Windows "lines per notch"
    /// setting and carrying sub-line remainders between events.
    /// </summary>
    internal int WheelLines(int delta) => WheelLines(delta, LinesPerNotch(SettingsService.Current.ScrollLinesPerNotch, SystemParameters.WheelScrollLines), ref _wheelRemainder);

    /// <summary>The app's own "lines per notch" setting wins; 0 (or less) falls back to the Windows setting.</summary>
    internal static int LinesPerNotch(int appSetting, int windowsSetting) => appSetting > 0 ? appSetting : windowsSetting;

    internal static int WheelLines(int delta, int linesPerNotch, ref int remainder)
    {
        // A wheel direction change drops the leftover from the other direction.
        if (remainder != 0 && Math.Sign(remainder) != Math.Sign(delta))
            remainder = 0;

        // -1 means "one page per notch"; treat it as a generous 10 lines.
        if (linesPerNotch <= 0)
            linesPerNotch = 10;

        remainder += delta * linesPerNotch;
        int lines = remainder / Mouse.MouseWheelDeltaForOneLine;
        remainder -= lines * Mouse.MouseWheelDeltaForOneLine;
        return -lines;
    }

    // --- Visual tree ---

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _visual;

    internal static bool TryGetCtrlLetterSequence(Key key, out string sequence)
    {
        sequence = "";
        char? code = key switch
        {
            >= Key.A and <= Key.Z => (char)(key - Key.A + 1),
            Key.Space => '\0',                    // Ctrl+Space => NUL (PSReadLine MenuComplete)
            Key.OemOpenBrackets => '\x1b',        // Ctrl+[
            Key.Oem5 => '\x1c',                   // Ctrl+\ (US layout)
            Key.OemCloseBrackets => '\x1d',       // Ctrl+]
            _ => null,
        };

        if (code == null)
            return false;

        sequence = code.Value.ToString();
        return true;
    }

    /// <summary>Alt+letter/digit as ESC-prefixed meta sequences (xterm "metaSendsEscape").</summary>
    internal static bool TryGetAltSequence(Key key, bool shift, out string sequence)
    {
        sequence = "";
        if (key is >= Key.A and <= Key.Z)
        {
            var ch = (char)((shift ? 'A' : 'a') + (key - Key.A));
            sequence = "\x1b" + ch;
            return true;
        }

        if (key is >= Key.D0 and <= Key.D9 && !shift)
        {
            sequence = "\x1b" + (char)('0' + (key - Key.D0));
            return true;
        }

        return false;
    }

    /// <summary>
    /// Maps non-text keys to xterm VT input sequences. Modified cursor/editing/function keys
    /// use the xterm "CSI 1;m X" / "CSI n;m ~" forms (m = 1 + Shift + 2*Alt + 4*Ctrl), which
    /// ConPTY translates back into the modified key events PSReadLine expects (Ctrl+Left etc.).
    /// </summary>
    internal static string? KeyToVtSequence(Key key, ModifierKeys modifiers, bool appCursor)
    {
        int mod = 1
            + (modifiers.HasFlag(ModifierKeys.Shift) ? 1 : 0)
            + (modifiers.HasFlag(ModifierKeys.Alt) ? 2 : 0)
            + (modifiers.HasFlag(ModifierKeys.Control) ? 4 : 0);
        bool hasMod = mod > 1;

        char? cursorFinal = key switch
        {
            Key.Up => 'A',
            Key.Down => 'B',
            Key.Right => 'C',
            Key.Left => 'D',
            Key.Home => 'H',
            Key.End => 'F',
            _ => null,
        };
        if (cursorFinal is { } cf)
        {
            if (hasMod) return $"\x1b[1;{mod}{cf}";
            return appCursor ? $"\x1bO{cf}" : $"\x1b[{cf}";
        }

        char? ss3Final = key switch
        {
            Key.F1 => 'P',
            Key.F2 => 'Q',
            Key.F3 => 'R',
            Key.F4 => 'S',
            _ => null,
        };
        if (ss3Final is { } sf)
            return hasMod ? $"\x1b[1;{mod}{sf}" : $"\x1bO{sf}";

        int? tildeCode = key switch
        {
            Key.Insert => 2,
            Key.Delete => 3,
            Key.PageUp => 5,
            Key.PageDown => 6,
            Key.F5 => 15,
            Key.F6 => 17,
            Key.F7 => 18,
            Key.F8 => 19,
            Key.F9 => 20,
            Key.F10 => 21,
            Key.F11 => 23,
            Key.F12 => 24,
            _ => null,
        };
        if (tildeCode is { } tc)
            return hasMod ? $"\x1b[{tc};{mod}~" : $"\x1b[{tc}~";

        bool alt = modifiers.HasFlag(ModifierKeys.Alt);
        return key switch
        {
            Key.Enter => alt ? "\x1b\r" : "\r",
            Key.Escape => "\x1b",
            Key.Back => alt ? "\x1b\x7f" : "\x7f",
            Key.Tab => modifiers.HasFlag(ModifierKeys.Shift) ? "\x1b[Z" : "\t",
            _ => null,
        };
    }

    public void UpdateTheme(GhosttyTheme theme)
    {
        _theme = theme;
        _typeface = new Typeface(TerminalFontResolver.Resolve(theme.FontFamily), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        _fontSize = theme.FontSize;
        InvalidateRenderCaches();
        CalculateCellSize();
        CalculateTerminalSize();
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    public void UpdateSettings(TerminalTheme theme, string fontFamily, int fontSize)
    {
        UpdateSettings(ToGhosttyTheme(theme, fontFamily, fontSize), fontFamily, fontSize);
    }

    /// <summary>The theme currently used for drawing (for tests).</summary>
    internal GhosttyTheme CurrentTheme => _theme;

    internal static GhosttyTheme ToGhosttyTheme(TerminalTheme theme, string fontFamily, int fontSize) => new()
    {
        Background = theme.Background,
        Foreground = theme.Foreground,
        Palette = theme.Palette,
        SelectionBackground = theme.SelectionBg,
        CursorColor = theme.CursorColor,
        FontFamily = fontFamily,
        FontSize = fontSize,
    };

    public void UpdateSettings(GhosttyTheme theme, string fontFamily, int fontSize)
    {
        _theme = theme;
        _fontSize = fontSize;

        var settings = SettingsService.Current;
        _cursorStyle = settings.CursorStyle;
        _cursorBlink = settings.CursorBlink;
        RefreshHighlightRules();
        RefreshBlockOptions();

        _typeface = new Typeface(TerminalFontResolver.Resolve(fontFamily), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        InvalidateRenderCaches();
        CalculateCellSize();
        CalculateTerminalSize();
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
        ThemeApplied?.Invoke();
    }

    private static void OnHasNotificationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((TerminalControl)d).RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    private static void OnIsPaneFocusedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (TerminalControl)d;
        if ((bool)e.NewValue)
        {
            ctrl._cursorVisible = true;
            if (ctrl._cursorBlink)
                ctrl._cursorTimer?.Start();
        }
        ctrl.RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }
}
