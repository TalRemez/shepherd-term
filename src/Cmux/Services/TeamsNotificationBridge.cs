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
/// thread, then hands off to the (background) Teams sender. Also hosts the answer side
/// (<see cref="TeamsAskService"/>): question ids for question cards, and answers from the
/// OneDrive answers folder typed back into panes.
/// </summary>
public static class TeamsNotificationBridge
{
    private static readonly TimeSpan AnsweredToastDuration = TimeSpan.FromSeconds(8);
    private static MainViewModel? _viewModel;
    private static bool _attached;
    private static DispatcherTimer? _toastTimer;

    /// <summary>Resolves the webhook URL fresh on every send (cmux.env → user env → process env → saved).</summary>
    public static TeamsWebhookUrlResolver UrlResolver { get; } = TeamsWebhookUrlResolver.CreateDefault();

    /// <summary>Question cards and their answers (active whenever Teams forwarding is on).</summary>
    public static TeamsAskService Ask { get; } = new(
        () => TeamsAskOptions.FromSettings(SettingsService.Current),
        new TeamsPaneHost(() => _viewModel),
        TeamsQuestionStore.DefaultPath,
        TeamsAskLog.DefaultPath);

    /// <summary>The "recipient" sent with every payload: setting → Windows sign-in → learned from an answer.</summary>
    public static TeamsRecipientResolver Recipient { get; } = new(
        () => SettingsService.Current.TeamsRecipient,
        TeamsRecipientResolver.GetWindowsUpn,
        () => Ask.Store.LearnedAccount);

    public static TeamsNotificationService Service { get; } = new(() =>
        TeamsNotificationOptions.FromSettings(
            SettingsService.Current,
            () => UrlResolver.Resolve().Url,
            () => Recipient.Resolve().Upn));

    public static void Attach(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        if (_attached)
            return;
        _attached = true;
        App.NotificationService.NotificationAdded += OnNotificationAdded;

        Service.QuestionProvider = (notification, context) =>
            string.IsNullOrEmpty(notification.PaneId)
                ? null
                : Ask.IssueQuestion(
                    new TeamsPaneRef(notification.WorkspaceId, notification.SurfaceId, notification.PaneId),
                    context.WorkspaceName,
                    context.PaneTitle)?.Id;

        Ask.Processor.StatusChanged += _ => UpdateIndicator();
        Ask.Processor.Answered += OnAnswered;
        SettingsService.SettingsChanged += ApplyAskSettings;
        if (Application.Current != null)
            Application.Current.Exit += (_, _) => Ask.Stop();
        ApplyAskSettings();
    }

    /// <summary>Starts/stops the answers watcher to match the current settings (off the UI thread).</summary>
    public static void ApplyAskSettings()
    {
        _ = Task.Run(() =>
        {
            try { Ask.Apply(); }
            catch { /* answers must never take the app down */ }
            UpdateIndicator();
        });
    }

    private static void UpdateIndicator()
    {
        try
        {
            var running = Ask.IsRunning;
            var tooltip = running ? $"Answers from Teams are on. {Ask.Processor.LastStatus}" : "";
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

    /// <summary>Small in-app toast in the status bar: "Answered from Teams → pane".</summary>
    private static void OnAnswered(TeamsAnsweredEvent e)
    {
        if (e.Question.IsTest)
            return;
        try
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_viewModel == null) return;
                _viewModel.TeamsInboundLabel = $"Answered from Teams → {e.PaneLabel}";
                _toastTimer?.Stop();
                _toastTimer = new DispatcherTimer { Interval = AnsweredToastDuration };
                _toastTimer.Tick += (_, _) =>
                {
                    _toastTimer?.Stop();
                    if (_viewModel != null)
                        _viewModel.TeamsInboundLabel = MainViewModel.TeamsIdleLabel;
                };
                _toastTimer.Start();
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
