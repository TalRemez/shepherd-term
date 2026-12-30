using ShepherdTerm.Core.Services.Layouts;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Services;

/// <summary><see cref="IStartupPane"/> over a real session (layout preset startup commands).</summary>
public sealed class LayoutStartupPane : IStartupPane
{
    private readonly TerminalSession _session;

    public LayoutStartupPane(TerminalSession session)
    {
        _session = session;
        _session.RawOutputReceived += _ => OutputReceived?.Invoke();
    }

    public string PaneId => _session.PaneId;
    public long PromptCount => _session.PromptCount;
    public event Action? OutputReceived;

    /// <summary>A shell that drew its prompt moved the cursor (or scrolled).</summary>
    public bool HasOutput
    {
        get
        {
            lock (_session.SyncRoot)
                return _session.Buffer.CursorRow > 0 || _session.Buffer.CursorCol > 0 || _session.Buffer.ScrollbackCount > 0;
        }
    }

    public void Type(string text) => _session.Write(text);
    public void PressEnter() => _session.Write("\r");
    public bool ShowNotice(string text) => _session.WriteLocalNotice(text);
}
