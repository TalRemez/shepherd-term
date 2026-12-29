using System.Windows;
using Cmux.Core.Config;
using Cmux.Core.Models;
using Cmux.Core.Services;
using Cmux.ViewModels;

namespace Cmux.Services;

/// <summary>
/// Wires <see cref="NotificationService"/> to <see cref="TeamsNotificationService"/>:
/// resolves workspace/pane names, working directory, focus and agent state on the UI
/// thread, then hands off to the (background) Teams sender.
/// </summary>
public static class TeamsNotificationBridge
{
    private static MainViewModel? _viewModel;
    private static bool _attached;

    /// <summary>Resolves the webhook URL fresh on every send (cmux.env → user env → process env → saved).</summary>
    public static TeamsWebhookUrlResolver UrlResolver { get; } = TeamsWebhookUrlResolver.CreateDefault();

    public static TeamsNotificationService Service { get; } = new(() =>
        TeamsNotificationOptions.FromSettings(
            SettingsService.Current,
            () => UrlResolver.Resolve().Url));

    public static void Attach(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        if (_attached)
            return;
        _attached = true;
        App.NotificationService.NotificationAdded += OnNotificationAdded;
    }

    private static void OnNotificationAdded(TerminalNotification notification)
    {
        try
        {
            if (!SettingsService.Current.TeamsNotificationsEnabled)
                return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
                return;

            dispatcher.BeginInvoke(() =>
            {
                try
                {
                    Service.Enqueue(notification, ResolveContext(notification));
                }
                catch
                {
                    // Never let Teams forwarding affect the notification pipeline.
                }
            });
        }
        catch
        {
        }
    }

    /// <summary>Builds the context for a notification. Must run on the UI thread.</summary>
    public static TeamsNotificationContext ResolveContext(TerminalNotification notification)
    {
        var app = Application.Current;
        var isActive = app?.Windows.OfType<Window>().Any(w => w.IsActive) == true;

        var workspace = _viewModel?.Workspaces.FirstOrDefault(w => w.Workspace.Id == notification.WorkspaceId);
        var surface = workspace?.Surfaces.FirstOrDefault(s => s.Surface.Id == notification.SurfaceId);

        string? paneTitle = surface?.Surface.Name;
        string? workingDirectory = workspace?.WorkingDirectory;
        if (surface != null && !string.IsNullOrEmpty(notification.PaneId))
        {
            var session = surface.GetSession(notification.PaneId);
            paneTitle = surface.GetPaneTitle(notification.PaneId, string.IsNullOrWhiteSpace(session?.Title) ? surface.Surface.Name : session!.Title);
            if (!string.IsNullOrWhiteSpace(session?.WorkingDirectory))
                workingDirectory = session!.WorkingDirectory;
        }

        var isAgent = (workspace != null && workspace.DetectedAgent != AgentType.None)
            || TeamsNotificationService.LooksLikeAgentNotification(notification);

        return new TeamsNotificationContext
        {
            WorkspaceName = workspace?.Name,
            PaneTitle = paneTitle,
            WorkingDirectory = workingDirectory,
            IsAppActive = isActive,
            IsAgent = isAgent,
        };
    }
}
