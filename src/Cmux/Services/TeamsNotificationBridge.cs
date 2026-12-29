using System.Windows;
using System.Windows.Threading;
using Cmux.Core.Config;
using Cmux.Core.Models;
using Cmux.Core.Services;
using Cmux.ViewModels;

namespace Cmux.Services;

/// <summary>
/// Wires <see cref="NotificationService"/> to <see cref="TeamsNotificationService"/>:
/// resolves workspace/pane names, working directory, focus and agent state on the UI
/// thread, then hands off to the (background) Teams sender. Also hosts the inbound side
/// (<see cref="TeamsInboundService"/>): reply codes on outbound cards, and replies from the
/// OneDrive inbox routed back into panes.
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

    /// <summary>Inbound replies (off unless enabled in Settings and paired).</summary>
    public static TeamsInboundService Inbound { get; } = new(
        () => TeamsInboundOptions.FromSettings(SettingsService.Current),
        new TeamsInboundPaneHost(() => _viewModel),
        async (card, ct) => await Service.SendCardAsync(card, ct).ConfigureAwait(false),
        TeamsInboundStateStore.DefaultPath,
        TeamsInboundLog.DefaultPath);

    public static void Attach(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        if (_attached)
            return;
        _attached = true;
        App.NotificationService.NotificationAdded += OnNotificationAdded;

        Service.ReplyCodeProvider = (notification, context) =>
            string.IsNullOrEmpty(notification.PaneId)
                ? null
                : Inbound.IssueReplyCode(
                    new TeamsPaneRef(notification.WorkspaceId, notification.SurfaceId, notification.PaneId),
                    context.WorkspaceName,
                    context.PaneTitle,
                    string.IsNullOrWhiteSpace(notification.Body) ? notification.Title : $"{notification.Title}: {notification.Body}");

        Inbound.Processor.StatusChanged += _ => UpdateIndicator();
        SettingsService.SettingsChanged += ApplyInboundSettings;
        if (Application.Current != null)
            Application.Current.Exit += (_, _) => Inbound.Stop();
        ApplyInboundSettings();
    }

    /// <summary>Starts/stops the inbox watcher to match the current settings (off the UI thread).</summary>
    public static void ApplyInboundSettings()
    {
        _ = Task.Run(() =>
        {
            try { Inbound.Apply(); }
            catch { /* inbound must never take the app down */ }
            UpdateIndicator();
        });
    }

    private static void UpdateIndicator()
    {
        try
        {
            var running = Inbound.IsRunning;
            var pairing = Inbound.Processor.Pairing;
            var tooltip = !running
                ? ""
                : pairing == null
                    ? $"Teams replies on, not paired yet (Settings → Notifications). {Inbound.Processor.LastStatus}"
                    : $"Teams replies on, paired with {pairing.DisplayName ?? "your account"}. {Inbound.Processor.LastStatus}";

            Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_viewModel == null) return;
                _viewModel.TeamsInboundActive = running;
                _viewModel.TeamsInboundTooltip = tooltip;
            });
        }
        catch
        {
        }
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
