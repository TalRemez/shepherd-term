using Avalonia.Controls;
using Avalonia.Media;

namespace ShepherdTerm.Avalonia.Terminal;

// Agent quick keys (see Controls/AgentQuickKeyBar): key presses sent like typing, the pane menu's
// on/off item, and the theme colors the bar follows.
public sealed partial class TerminalView
{
    /// <summary>"Show Quick Keys" in the pane menu was clicked.</summary>
    public event Action? QuickKeysToggleRequested;

    /// <summary>
    /// State of the pane menu's "Show Quick Keys" item: null = no item (not an agent pane, or the
    /// feature is off), true/false = checked or not.
    /// </summary>
    public bool? QuickKeysMenuChecked { get; set; }

    /// <summary>Effective theme background (what the empty grid is painted with).</summary>
    public Color ThemeBackgroundColor => ToColor(_builder.EffectiveBackground);

    /// <summary>Effective theme foreground.</summary>
    public Color ThemeForegroundColor => ToColor(_builder.EffectiveForeground);

    private static Color ToColor(uint argb) => Color.FromUInt32(argb | 0xFF000000);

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
            Focus();
            return;
        }

        EnsureLiveView();
        _selection.ClearSelection();
        Focus();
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

    partial void ExtendContextMenuQuickKeys(List<object> items)
    {
        if (QuickKeysMenuChecked is not bool shown)
            return;
        var item = new MenuItem
        {
            Header = "Show Quick Keys",
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = shown,
        };
        ToolTip.SetTip(item, "The agent key bar at the bottom of this pane");
        item.Click += (_, _) => QuickKeysToggleRequested?.Invoke();
        items.Add(new Separator());
        items.Add(item);
    }
}
