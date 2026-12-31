using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.Rendering;

namespace ShepherdTerm.Avalonia.Terminal;

// Warp-style command blocks (port of the WPF TerminalControl.Blocks): gutter marks, hover
// highlight and toolbar, render-only collapse, primary+Shift+Up/Down navigation, sticky command
// header. Blocks come from TerminalSession.Blocks (recorded from OSC 133 marks under the buffer
// lock); BlockLayout snapshots the visible ones while BuildFrame holds the lock for the viewport
// copy, and the frame builder draws them (gutter, highlight, placeholders, header, toolbar) into
// the frame. Input maps view rows through the same snapshot.
public sealed partial class TerminalView
{
    private readonly BlockLayout _blocks = new();
    private BlockOptions? _blockOptionsOverride;
    private CommandBlock? _hoverBlock;
    private int _hoverButton = -1;
    private CommandBlock? _navBlock;
    private bool _atPrompt;

    /// <summary>Options in use. Normally follows settings; setting it pins them (tests).</summary>
    public BlockOptions BlockFeatures
    {
        get => _blocks.Options;
        set
        {
            _blockOptionsOverride = value;
            ApplyBlockOptions(value);
        }
    }

    /// <summary>
    /// Pane header colors (Settings → Appearance → Pane header), also used by the sticky command
    /// header. Default = derived from the terminal background as before.
    /// </summary>
    public PaneHeaderColors StickyHeaderColors
    {
        get => _builder.HeaderColors;
        set
        {
            if (value == _builder.HeaderColors)
                return;
            _builder.HeaderColors = value;
            if (_builder.StickyBlock != null)
                RequestRender();
        }
    }

    /// <summary>Width of the block gutter left of the cell grid in DIPs (0 when off).</summary>
    public double GridLeft => _blocks.Options.GutterCells * _metrics.CellWidth;

    /// <summary>
    /// Copies text to the clipboard (block copies, palette action). Replaceable so tests never
    /// touch the user's clipboard.
    /// </summary>
    public Func<string, Task> ClipboardWriter { get; set; }

    private Task WriteClipboardAsync(string text) =>
        Clipboard is { } clipboard ? clipboard.SetTextAsync(text) : Task.CompletedTask;

    private void RefreshBlockOptions()
    {
        if (_blockOptionsOverride == null)
            ApplyBlockOptions(BlockOptions.FromSettings(SettingsService.Current));
    }

    private void ApplyBlockOptions(BlockOptions options)
    {
        if (options == _blocks.Options)
            return;
        _blocks.Options = options;
        _hoverBlock = null;
        _hoverButton = -1;
        _hoveredPath = null;
        _navBlock = null;
        UpdateGridSize();
        RequestRender();
    }

    // --- Test/diagnostic accessors ---

    public BlockLayout Blocks => _blocks;
    public CommandBlock? HoveredBlock => _hoverBlock;
    public CommandBlock? StickyHeaderBlock => _builder.StickyBlock;
    public IReadOnlyList<BlockToolbarButton> ToolbarButtons => _builder.ToolbarButtons;
    public int ScrollOffset => _scrollOffset;
    public TerminalSelection Selection => _selection;
    public bool IsPlaceholderRow(int row) => _blocks.IsPlaceholderRow(row);
    public string? PlaceholderText(int row) => _blocks.PlaceholderAt(row) is { } range ? BlockLayout.PlaceholderLabel(range) : null;

    /// <summary>Selected text as Copy would put it on the clipboard (collapsed rows mapped).</summary>
    public string SelectedText => GetSelectedTextLocked();

    private string GetSelectedTextLocked()
    {
        if (_session == null)
            return "";
        using (_session.LockForRead())
        {
            long evicted = _session.Buffer.LinesEvicted;
            return _blocks.RowMapActive
                ? _selection.GetSelectedText(_session.Buffer, row => _blocks.MappedLine(row, evicted))
                : _selection.GetSelectedText(_session.Buffer, _scrollOffset);
        }
    }

    /// <summary>The scroll offset that makes <see cref="TerminalSelection"/> read the line shown in <paramref name="row"/>. Lock held.</summary>
    private int ScrollOffsetForRow(int row)
    {
        if (!_blocks.RowMapActive)
            return _scrollOffset;
        int line = _blocks.MappedLine(row, _session!.Buffer.LinesEvicted);
        return line < 0 ? _scrollOffset : line - _session.Buffer.ScrollbackCount - row;
    }

    // --- Input ---

    private void UpdateBlockHover(Point pos, int row)
    {
        if (!_blocks.Active)
        {
            ClearBlockHover();
            return;
        }

        int button = -1;
        var buttons = _builder.ToolbarButtons;
        for (int i = 0; i < buttons.Count; i++)
        {
            if (buttons[i].Contains(pos.X, pos.Y))
            {
                button = i;
                break;
            }
        }

        var block = button >= 0 ? _hoverBlock : _blocks.BlockAtRow(row);
        if (block != _hoverBlock || button != _hoverButton || _navBlock != null)
        {
            _hoverBlock = block;
            _hoverButton = button;
            _navBlock = null;
            RequestRender();
        }
    }

    public void ClearBlockHover()
    {
        if (_hoverBlock == null && _hoverButton < 0)
            return;
        _hoverBlock = null;
        _hoverButton = -1;
        RequestRender();
    }

    /// <summary>Toolbar buttons, placeholder rows (expand) and the sticky header (jump). True when handled.</summary>
    private bool TryHandleBlockClick(Point pos, int row)
    {
        if (!_blocks.Active || _session == null)
            return false;

        foreach (var button in _builder.ToolbarButtons)
        {
            if (!button.Contains(pos.X, pos.Y))
                continue;
            if (button.Enabled && _hoverBlock != null)
                RunBlockAction(_hoverBlock, button.Action);
            return true;
        }

        if (_builder.StickyBlock is { } sticky)
        {
            var (x, y, w, h) = _builder.StickyRect;
            if (pos.X >= x && pos.X < x + w && pos.Y >= y && pos.Y < y + h)
            {
                ScrollToBlock(sticky);
                return true;
            }
        }

        if (pos.X >= GridLeft && _blocks.PlaceholderAt(row) is { Block: { } collapsed })
        {
            SetBlockCollapsed(collapsed, false);
            return true;
        }

        return false;
    }

    private void RunBlockAction(CommandBlock block, BlockAction action)
    {
        if (_session == null)
            return;
        switch (action)
        {
            case BlockAction.CopyCommand:
                CopyBlockText(block.Command, "Copied command");
                break;
            case BlockAction.CopyOutput:
                CopyBlockText(_session.Blocks.GetOutputText(block), "Copied output");
                break;
            case BlockAction.CopyBoth:
                CopyBlockText(_session.Blocks.GetCommandAndOutputText(block), "Copied command and output");
                break;
            case BlockAction.ToggleCollapse:
                SetBlockCollapsed(block, !block.IsCollapsed);
                break;
            case BlockAction.Rerun:
                RerunBlock(block);
                break;
        }
    }

    private void CopyBlockText(string? text, string what)
    {
        if (string.IsNullOrEmpty(text))
        {
            ShowToast("Nothing to copy");
            return;
        }
        _ = ClipboardWriter(text);
        int lines = text.Count(c => c == '\n') + 1;
        ShowToast(lines > 1 ? $"{what} ({lines.ToString("N0", CultureInfo.InvariantCulture)} lines)" : what);
    }

    /// <summary>Copies the output of the most recent finished command (palette, context menu).</summary>
    public bool CopyLastCommandOutput()
    {
        var text = _session?.Blocks.GetLastOutputText();
        if (string.IsNullOrEmpty(text))
        {
            ShowToast("No command output recorded yet (needs shell integration: OSC 133)");
            return false;
        }
        _ = ClipboardWriter(text);
        ShowToast("Copied last command output");
        return true;
    }

    /// <summary>Collapses/expands a block's output (render-only).</summary>
    public bool SetBlockCollapsed(CommandBlock block, bool collapsed)
    {
        if (_session == null)
            return false;
        if (collapsed && !_blocks.Options.Collapse)
            return false;
        if (!_session.Blocks.SetCollapsed(block, collapsed))
        {
            ShowToast("Collapse works once the output has scrolled into history");
            return false;
        }
        RequestRender();
        return true;
    }

    /// <summary>Types the block's command at the prompt, without Enter (never runs anything).</summary>
    public bool RerunBlock(CommandBlock block)
    {
        if (_session == null)
            return false;
        var text = CommandBlockTracker.SanitizeForRetype(block.Command);
        if (text.Length == 0)
            return false;
        if (!_session.Blocks.IsAtPrompt)
        {
            ShowToast("Re-run: the shell is still busy");
            return false;
        }
        EnsureLiveView();
        TrackInputText(text);
        WriteUserInput(text);
        Focus();
        return true;
    }

    /// <summary>primary+Shift+Up / Down: scrolls to the previous / next block's prompt. False when there are no blocks.</summary>
    public bool NavigateBlocks(int direction)
    {
        if (_session == null || !_blocks.Options.Enabled)
            return false;

        using (_session.LockForRead())
        {
            var buffer = _session.Buffer;
            var tracker = _session.Blocks;
            if (buffer.IsAlternateScreen || tracker.Blocks.Count == 0)
                return false;

            int scrollback = buffer.ScrollbackCount;
            long top = buffer.LinesEvicted + scrollback + Math.Clamp(_scrollOffset, -scrollback, 0);
            if (_blocks.RowMapActive && _blocks.RowAbs.Length > 0 && _blocks.RowAbs[0] >= 0)
                top = _blocks.RowAbs[0];

            var target = direction < 0 ? tracker.PreviousBefore(top) : tracker.NextAfter(top);
            if (target != null)
                ScrollToLineLocked(target.PromptLine);
            else if (direction > 0)
                ScrollToLineLocked(long.MaxValue);
            _navBlock = target;
        }

        RequestRender();
        return true;
    }

    private void ScrollToBlock(CommandBlock block)
    {
        if (_session == null)
            return;
        using (_session.LockForRead())
            ScrollToLineLocked(block.PromptLine);
        _navBlock = block;
        RequestRender();
    }

    /// <summary>Puts an absolute line at the top of the view (or the live view when it is on the screen). Lock held.</summary>
    private void ScrollToLineLocked(long absLine)
    {
        var buffer = _session!.Buffer;
        int scrollback = buffer.ScrollbackCount;
        long line = absLine == long.MaxValue ? long.MaxValue : absLine - buffer.LinesEvicted;
        _scrollOffset = (int)Math.Clamp(line - scrollback, -scrollback, 0);
        _followOutput = _scrollOffset == 0;
        _lastScrollbackCount = scrollback;
    }

    partial void ExtendContextMenuBlocks(List<object> items)
    {
        if (_session == null || !_blocks.Options.Enabled)
            return;
        var copyLast = new MenuItem { Header = "Copy Last Command Output" };
        copyLast.Click += (_, _) => CopyLastCommandOutput();
        items.Add(new Separator());
        items.Add(copyLast);
        if (_hoverBlock is { } block)
        {
            var collapse = new MenuItem
            {
                Header = block.IsCollapsed ? "Expand Command Output" : "Collapse Command Output",
                IsEnabled = block.IsCollapsed || _session.Blocks.CanCollapse(block),
            };
            collapse.Click += (_, _) => SetBlockCollapsed(block, !block.IsCollapsed);
            items.Add(collapse);
        }
    }

    // --- Toast ---

    private string? _toastText;
    private DispatcherTimer? _toastTimer;

    /// <summary>The last toast shown (also after it faded), for tests.</summary>
    public string? LastToast { get; private set; }

    /// <summary>Shows a small message at the bottom of the pane for a few seconds.</summary>
    public void ShowToast(string text)
    {
        LastToast = text;
        _toastText = text;
        if (_toastTimer == null)
        {
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer.Stop();
                _toastText = null;
                RequestRender();
            };
        }
        _toastTimer.Stop();
        _toastTimer.Start();
        RequestRender();
    }
}
