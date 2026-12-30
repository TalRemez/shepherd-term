using System.Windows;
using System.Windows.Threading;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.ViewModels;

namespace ShepherdTerm.Services;

/// <summary>
/// <see cref="ITeamsPaneHost"/> over the live view models. Lookups and writes run on the UI
/// thread (same path as keyboard input).
/// </summary>
public sealed class TeamsPaneHost : ITeamsPaneHost
{
    private static readonly TimeSpan InvokeTimeout = TimeSpan.FromSeconds(5);
    private readonly Func<MainViewModel?> _viewModel;

    public TeamsPaneHost(Func<MainViewModel?> viewModel) => _viewModel = viewModel;

    public TeamsPaneInfo? FindPane(TeamsPaneRef pane) => OnUi(() =>
    {
        var (workspace, surface, session) = Resolve(pane);
        if (workspace == null || surface == null || session == null)
            return null;
        var title = surface.GetPaneTitle(pane.PaneId, string.IsNullOrWhiteSpace(session.Title) ? surface.Surface.Name : session.Title);
        return new TeamsPaneInfo(workspace.Name, title);
    });

    public bool Write(TeamsPaneRef pane, byte[] data) => OnUi(() =>
    {
        var (_, _, session) = Resolve(pane);
        if (session == null)
            return false;
        session.Write(data);
        return true;
    });

    /// <summary>
    /// Subscribes to the pane's raw output (local ConPTY and daemon-fed sessions alike). The handler
    /// runs on the read thread outside the buffer lock; unsubscribing needs no UI hop.
    /// </summary>
    public IDisposable? WatchOutput(TeamsPaneRef pane, Action<byte[]> onOutput)
    {
        var session = OnUi(() => Resolve(pane).Session);
        if (session == null)
            return null;
        void Handler(byte[] data)
        {
            try { onOutput(data); } catch { }
        }
        session.RawOutputReceived += Handler;
        return new Unsubscribe(() => session.RawOutputReceived -= Handler);
    }

    /// <summary>
    /// Prompt count (read on the UI thread, like every lookup) and whether the shell has a child
    /// process (Toolhelp snapshot, off the UI thread).
    /// </summary>
    public TeamsPaneSnapshot? Snapshot(TeamsPaneRef pane)
    {
        var state = OnUi(() => Resolve(pane).Session is { } s ? new SessionState(s.PromptCount, s.ShellProcessId) : null);
        if (state == null)
            return null;
        var hasChild = state.ShellPid is int pid ? ShellChildProcesses.HasChild(pid) : null;
        return new TeamsPaneSnapshot(state.PromptCount, hasChild);
    }

    /// <summary>Every open pane (workspace → tab → split leaves) with its names, on the UI thread.</summary>
    public IReadOnlyList<TeamsPaneEntry> ListPanes() => OnUi<IReadOnlyList<TeamsPaneEntry>>(() =>
    {
        var result = new List<TeamsPaneEntry>();
        var viewModel = _viewModel();
        if (viewModel == null)
            return result;
        foreach (var workspace in viewModel.Workspaces)
        {
            foreach (var surface in workspace.Surfaces)
            {
                foreach (var leaf in surface.RootNode.GetLeaves())
                {
                    if (string.IsNullOrWhiteSpace(leaf.PaneId) || surface.GetSession(leaf.PaneId) is not { } session)
                        continue;
                    var title = surface.GetPaneTitle(leaf.PaneId, string.IsNullOrWhiteSpace(session.Title) ? surface.Surface.Name : session.Title);
                    result.Add(new TeamsPaneEntry(new TeamsPaneRef(workspace.Workspace.Id, surface.Surface.Id, leaf.PaneId), workspace.Name, title));
                }
            }
        }
        return result;
    }) ?? [];

    private sealed record SessionState(long PromptCount, int? ShellPid);

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        private Action? _action = action;
        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }

    private (WorkspaceViewModel? Workspace, SurfaceViewModel? Surface, TerminalSession? Session) Resolve(TeamsPaneRef pane)
    {
        var workspace = _viewModel()?.Workspaces.FirstOrDefault(w => w.Workspace.Id == pane.WorkspaceId);
        var surface = workspace?.Surfaces.FirstOrDefault(s => s.Surface.Id == pane.SurfaceId);
        var session = surface?.GetSession(pane.PaneId);
        return (workspace, surface, session);
    }

    private static T? OnUi<T>(Func<T?> func)
    {
        try
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
                return default;
            if (dispatcher.CheckAccess())
                return func();
            return dispatcher.Invoke(func, DispatcherPriority.Normal, CancellationToken.None, InvokeTimeout);
        }
        catch
        {
            return default;
        }
    }
}
