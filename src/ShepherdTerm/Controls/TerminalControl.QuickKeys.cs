using System.Windows.Controls;
using System.Windows.Media;

namespace ShepherdTerm.Controls;

// Agent quick keys (see AgentQuickKeyBar): key presses sent like typing, the pane menu's on/off item,
// and the theme colors the bar follows.
public partial class TerminalControl
{
    /// <summary>The terminal theme changed (the quick-key bar follows its colors).</summary>
    public event Action? ThemeApplied;

    /// <summary>"Show Quick Keys" in the pane menu was clicked.</summary>
    public event Action? QuickKeysToggleRequested;

    /// <summary>
    /// State of the pane menu's "Show Quick Keys" item: null = no item (not an agent pane, or the
    /// feature is off), true/false = checked or not.
    /// </summary>
    public bool? QuickKeysMenuChecked { get; set; }

    /// <summary>Effective theme background (what the empty grid is painted with).</summary>
    public Color ThemeBackgroundColor
    {
        get
        {
            EnsureThemeColors();
            return _themeBg;
        }
    }

    /// <summary>Effective theme foreground.</summary>
    public Color ThemeForegroundColor
    {
        get
        {
            EnsureThemeColors();
            return _themeFg;
        }
    }

    /// <summary>
    /// Sends key presses the way typing does: each chunk is a separate write through the session
    /// (<see cref="Core.Terminal.TerminalSession.Write(byte[])"/> → DaemonWrite), with
    /// <paramref name="gap"/> between them so the app reads distinct key presses (Claude Code treats
    /// several keys in one read as a paste). Counts as local input (<see cref="UserInputWritten"/>,
    /// per press, like keystrokes): it answers a pane that needs you. Focus returns to the terminal.
    /// </summary>
    public async Task SendKeyPressesAsync(IReadOnlyList<byte[]> chunks, TimeSpan gap)
    {
        var session = _session;
        if (session == null || chunks.Count == 0)
        {
            FocusTerminal();
            return;
        }

        EnsureLiveView();
        _navBlock = null;
        _selection.ClearSelection();
        FocusTerminal();
        for (int i = 0; i < chunks.Count; i++)
        {
            if (i > 0 && gap > TimeSpan.Zero)
                await Task.Delay(gap);
            // The pane may have been closed or re-attached while we waited.
            if (!ReferenceEquals(session, _session))
                return;
            session.Write(chunks[i]);
            UserInputWritten?.Invoke();
        }
    }

    private void FocusTerminal()
    {
        FocusRequested?.Invoke();
        Focus();
        System.Windows.Input.Keyboard.Focus(this);
    }

    private void AddQuickKeysMenuItem(ContextMenu menu)
    {
        if (QuickKeysMenuChecked is not bool shown)
            return;
        menu.Items.Add(new Separator());
        var item = new MenuItem
        {
            Header = "Show Quick Keys",
            IsCheckable = true,
            IsChecked = shown,
            ToolTip = "The agent key bar at the bottom of this pane",
        };
        item.Icon = MakeIcon("\uE765");
        item.Click += (_, _) => QuickKeysToggleRequested?.Invoke();
        menu.Items.Add(item);
    }
}
