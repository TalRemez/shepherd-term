using System.Text;
using Avalonia.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.Terminal;

// Pane behaviour around the terminal: events for the split host, the typed-command tracker
// (command history), the context menu and live settings.
public sealed partial class TerminalView
{
    private readonly StringBuilder _inputLine = new();

    /// <summary>The user pressed Enter on a typed line (command history / command log).</summary>
    public event Action<string>? CommandSubmitted;
    public event Action<SplitDirection>? SplitRequested;
    public event Action? ZoomRequested;
    public event Action? ClosePaneRequested;
    public event Action? ClearRequested;
    public event Action? SearchRequested;

    /// <summary>Whether the pane's tab is zoomed (context menu label).</summary>
    public bool IsSurfaceZoomed { get; set; }

    internal string CurrentInputLine => _inputLine.ToString();

    /// <summary>Follows what the user types (best effort, like the WPF control) to record submitted commands.</summary>
    internal void TrackInputText(string text)
    {
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\b':
                    if (_inputLine.Length > 0) _inputLine.Length--;
                    break;
                case '\r':
                case '\n':
                    SubmitBufferedCommand();
                    break;
                default:
                    if (!char.IsControl(ch))
                    {
                        _inputLine.Append(ch);
                        if (_inputLine.Length > 4096)
                            _inputLine.Remove(0, _inputLine.Length - 4096);
                    }
                    break;
            }
        }
    }

    private Func<string, bool>? _commandIntercept;

    /// <summary>
    /// Offered each typed line when Enter is pressed, before the Enter reaches the shell (the agent's
    /// <c>/agent …</c> handler). A handler that returns true takes the line: the Enter is swallowed and
    /// Ctrl+C cancels the line the shell already echoed (as the WPF control does).
    /// </summary>
    public event Func<string, bool>? CommandInterceptRequested
    {
        add
        {
            if (_commandIntercept == null && value != null)
                AddHandler(KeyDownEvent, OnInterceptKeyDown, global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
            _commandIntercept += value;
        }
        remove => _commandIntercept -= value;
    }

    // Tunnel phase on the view itself: runs before OnKeyDown, which would send the Enter.
    private void OnInterceptKeyDown(object? sender, global::Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == global::Avalonia.Input.Key.Enter && e.KeyModifiers == global::Avalonia.Input.KeyModifiers.None && TryInterceptTypedCommand())
            e.Handled = true;
    }

    /// <summary>Offers the typed line to <see cref="CommandInterceptRequested"/>; true when a handler took it.</summary>
    internal bool TryInterceptTypedCommand()
    {
        var handlers = _commandIntercept;
        var command = _inputLine.ToString().Trim();
        if (handlers == null || _session == null || command.Length == 0)
            return false;
        foreach (var handler in handlers.GetInvocationList().Cast<Func<string, bool>>())
        {
            bool taken;
            try { taken = handler(command); }
            catch (Exception ex)
            {
                // A failing handler must never break typing.
                System.Diagnostics.Debug.WriteLine($"[TerminalView] command intercept failed: {ex.Message}");
                continue;
            }
            if (!taken)
                continue;
            _inputLine.Clear();
            // The line was already sent to the shell character by character: cancel it, so a later
            // newline (the agent's reply) can't run the handler command.
            _session.Write("\x03");
            return true;
        }
        return false;
    }

    private void SubmitBufferedCommand()
    {
        var command = _inputLine.ToString().Trim();
        _inputLine.Clear();
        if (command.Length > 0)
            CommandSubmitted?.Invoke(command);
    }

    private ContextMenu BuildContextMenu()
    {
        var copy = new MenuItem { Header = "Copy", InputGesture = Shortcuts.Gesture("C", terminalCopy: true), IsEnabled = _selection.HasSelection };
        copy.Click += (_, _) => _ = CopySelectionAsync();
        var paste = new MenuItem { Header = "Paste", InputGesture = Shortcuts.Gesture("V", terminalCopy: true) };
        paste.Click += (_, _) => _ = PasteAsync();
        var selectAll = new MenuItem { Header = "Select All" };
        selectAll.Click += (_, _) =>
        {
            if (_session != null)
                _selection.SelectAll(_session.Buffer.Rows, _session.Buffer.Cols);
        };
        var splitRight = new MenuItem { Header = "Split Right", InputGesture = Shortcuts.Gesture("D") };
        splitRight.Click += (_, _) => SplitRequested?.Invoke(SplitDirection.Vertical);
        var splitDown = new MenuItem { Header = "Split Down", InputGesture = Shortcuts.Gesture("D", shift: true) };
        splitDown.Click += (_, _) => SplitRequested?.Invoke(SplitDirection.Horizontal);
        var zoom = new MenuItem { Header = IsSurfaceZoomed ? "Unzoom Pane" : "Zoom Pane", InputGesture = Shortcuts.Gesture("Z", shift: true) };
        zoom.Click += (_, _) => ZoomRequested?.Invoke();
        var close = new MenuItem { Header = "Close Pane" };
        close.Click += (_, _) => ClosePaneRequested?.Invoke();
        var clear = new MenuItem { Header = "Clear Terminal" };
        clear.Click += (_, _) =>
        {
            ClearRequested?.Invoke();
            ClearTerminalView();
        };
        var search = new MenuItem { Header = "Search", InputGesture = Shortcuts.Gesture("F", shift: true) };
        search.Click += (_, _) => SearchRequested?.Invoke();
        var items = new List<object>
        {
            copy, paste, selectAll, new Separator(), splitRight, splitDown, new Separator(), zoom, close, new Separator(), clear, search,
        };
        // Feature partials add their entries (command blocks, agent quick keys).
        ExtendContextMenuBlocks(items);
        ExtendContextMenuQuickKeys(items);
        return new ContextMenu { ItemsSource = items };
    }

    partial void ExtendContextMenuBlocks(List<object> items);
    partial void ExtendContextMenuQuickKeys(List<object> items);

    // Edit menu (macOS menu bar): the same actions as the context menu.
    internal void CopyFromMenu() => _ = CopySelectionAsync();
    internal void PasteFromMenu() => _ = PasteAsync();

    internal void SelectAllFromMenu()
    {
        if (_session != null)
            _selection.SelectAll(_session.Buffer.Rows, _session.Buffer.Cols);
    }

    internal void ClearFromMenu()
    {
        ClearRequested?.Invoke();
        ClearTerminalView();
    }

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
        RequestRender();
        _session.Write("\x0c"); // ask the shell to repaint its prompt
    }

    /// <summary>Re-reads theme, font, cursor and highlight settings (Settings window, Ghostty config).</summary>
    public void ApplySettings()
    {
        var settings = SettingsService.Current;
        _theme = GhosttyConfigReader.HasConfigFile()
            ? GhosttyConfigReader.ReadConfig()
            : ToGhosttyTheme(TerminalThemes.GetEffective(settings), settings.FontFamily, settings.FontSize);
        _builder.Theme = _theme;
        _builder.Highlighting = HighlightRuleSet.FromSettings(settings);
        _cursorStyle = settings.CursorStyle;
        _cursorBlink = settings.CursorBlink;
        OptionAsMeta = settings.OptionAsMeta;
        RefreshBlockOptions();
        UpdateMetrics();
        RequestRender();
    }
}
