using System.Windows;
using System.Windows.Threading;
using Cmux.Core.Services;
using Cmux.Core.Terminal;
using Cmux.ViewModels;

namespace Cmux.Services;

/// <summary>
/// <see cref="ITeamsInboundPaneHost"/> over the live view models. Lookups and writes run on the UI
/// thread (same path as keyboard input); screen reads copy lines under the session's SyncRoot.
/// </summary>
public sealed class TeamsInboundPaneHost : ITeamsInboundPaneHost
{
    private static readonly TimeSpan InvokeTimeout = TimeSpan.FromSeconds(5);
    private readonly Func<MainViewModel?> _viewModel;

    public TeamsInboundPaneHost(Func<MainViewModel?> viewModel) => _viewModel = viewModel;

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

    public IReadOnlyList<string>? ReadScreen(TeamsPaneRef pane)
    {
        var session = OnUi(() => Resolve(pane).Session);
        if (session == null)
            return null;

        var lines = new List<string>();
        lock (session.SyncRoot)
        {
            var buffer = session.Buffer;
            for (var row = 0; row < buffer.Rows; row++)
                lines.Add(buffer.GetLineText(row));
        }
        return lines;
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
