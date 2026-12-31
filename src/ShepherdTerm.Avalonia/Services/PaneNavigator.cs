using ShepherdTerm.Avalonia.ViewModels;

namespace ShepherdTerm.Avalonia.Services;

/// <summary>
/// "Go to this pane" for the agent dashboard, the notification panel and OS notification clicks:
/// selects the pane's workspace and tab and focuses the pane. UI thread only.
/// </summary>
public static class PaneNavigator
{
    /// <summary>
    /// Navigates to the pane (found by id first, so a pane moved to another tab still works), else to
    /// the workspace/tab the ids name. False when nothing matches.
    /// </summary>
    public static bool NavigateTo(MainViewModel? viewModel, string? workspaceId, string? surfaceId, string? paneId)
    {
        if (viewModel == null)
            return false;
        WorkspaceViewModel? workspace = null;
        SurfaceViewModel? surface = null;
        if (!string.IsNullOrEmpty(paneId))
        {
            foreach (var ws in viewModel.Workspaces)
            {
                surface = ws.Surfaces.FirstOrDefault(s => s.PaneIds.Contains(paneId));
                if (surface != null)
                {
                    workspace = ws;
                    break;
                }
            }
        }
        workspace ??= viewModel.Workspaces.FirstOrDefault(w => w.Workspace.Id == workspaceId);
        surface ??= workspace?.Surfaces.FirstOrDefault(s => s.Surface.Id == surfaceId);
        if (workspace == null)
            return false;
        viewModel.SelectedWorkspace = workspace;
        if (surface == null)
            return true;
        workspace.SelectedSurface = surface;
        if (!string.IsNullOrEmpty(paneId) && surface.PaneIds.Contains(paneId))
            surface.FocusPane(paneId);
        return true;
    }

    /// <summary>The workspace and tab holding a live pane (its session exists), or null.</summary>
    public static (WorkspaceViewModel Workspace, SurfaceViewModel Surface)? Find(MainViewModel? viewModel, string? paneId)
    {
        if (viewModel == null || string.IsNullOrEmpty(paneId))
            return null;
        foreach (var workspace in viewModel.Workspaces)
            foreach (var surface in workspace.Surfaces)
                if (surface.GetSession(paneId) != null)
                    return (workspace, surface);
        return null;
    }

    /// <summary>"workspace / pane" for a live pane, or null.</summary>
    public static string? PaneLabel(MainViewModel? viewModel, string paneId) =>
        Find(viewModel, paneId) is ({ } workspace, { } surface)
            ? $"{workspace.Name} / {surface.GetPaneTitle(paneId, surface.GetSession(paneId)?.Title)}"
            : null;
}
