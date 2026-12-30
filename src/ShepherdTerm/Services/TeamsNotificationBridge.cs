using System.Windows;
using System.Windows.Threading;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.ViewModels;

namespace ShepherdTerm.Services;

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
    /// <summary>How often deferred questions are checked (idle threshold, expiry, focus).</summary>
    private static readonly TimeSpan PendingCheckInterval = TimeSpan.FromSeconds(5);
    private static MainViewModel? _viewModel;
    private static bool _attached;
    private static DispatcherTimer? _toastTimer;
    private static DispatcherTimer? _pendingTimer;
    private static Window? _mainWindow;
    private static bool? _lastFocused;
    private static readonly TeamsPaneHost PaneHost = new(() => _viewModel);

    /// <summary>Resolves the webhook URL fresh on every send (sterm.env → user env → process env → saved).</summary>
    public static TeamsWebhookUrlResolver UrlResolver { get; } = TeamsWebhookUrlResolver.CreateDefault();

    /// <summary>Question cards and their answers (active whenever Teams forwarding is on).</summary>
    public static TeamsAskService Ask { get; } = new(
        () => TeamsAskOptions.FromSettings(SettingsService.Current),
        PaneHost,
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

    /// <summary>The "Message an agent" card kept in the Teams chat (Settings → Keep a "Message an agent" card).</summary>
    public static TeamsMessageCardService MessageCards { get; } = new(
        Ask,
        IsTeamsConfigured,
        PaneHost.ListPanes,
        () => Recipient.Resolve().Upn,
        json => Service.SendJsonAsync(UrlResolver.Resolve().Url, json));

    /// <summary>Teams forwarding is on and a webhook URL resolves (Away toggle availability).</summary>
    public static bool IsTeamsConfigured() =>
        SettingsService.Current.TeamsNotificationsEnabled && !string.IsNullOrWhiteSpace(UrlResolver.Resolve().Url);

    public static void Attach(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        viewModel.TeamsAway.Changed += OnAwayChanged;
        if (_attached)
            return;
        _attached = true;
        App.NotificationService.NotificationAdded += OnNotificationAdded;

        Service.QuestionProvider = TeamsForwarding.QuestionProvider(Ask);
        // "Still waiting" cards take the same path as any pane question: context on the UI thread,
        // then the focus / Away / defer rules in the Teams service.
        Ask.FollowUps.Send = SendFollowUp;
        // "<pane> had already finished; your answer was not typed": straight to Teams, no rate limit.
        Ask.Processor.NotifyUser = SendNotice;

        Service.Log = Ask.Log;
        Service.PaneExists = pane => PaneHost.FindPane(pane) != null;
        Service.PendingChanged += _ => UpdateIndicator();

        Ask.Processor.StatusChanged += _ => UpdateIndicator();
        Ask.Processor.Answered += OnAnswered;
        SettingsService.SettingsChanged += ApplyAskSettings;
        SettingsService.SettingsChanged += RefreshAway;
        SettingsService.SettingsChanged += () => RefreshMessageCard("settings");
        if (Application.Current != null)
            Application.Current.Exit += (_, _) => Ask.Stop();
        ApplyAskSettings();
        RefreshMessageCard("startup");

        if (Application.Current != null)
        {
            _pendingTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = PendingCheckInterval };
            _pendingTimer.Tick += (_, _) => CheckPending();
            _pendingTimer.Start();
        }
    }

    /// <summary>
    /// Tracks the main window's focus: deactivating or minimizing it sends questions that waited
    /// because Shepherd Term was focused.
    /// </summary>
    public static void AttachWindow(Window window)
    {
        _mainWindow = window;
        window.Activated += (_, _) => ReportFocus();
        window.StateChanged += (_, _) => ReportFocus();
        // Deactivated also fires when focus moves to another Shepherd Term window (Settings, dialogs):
        // look again once WPF has activated the new window.
        window.Deactivated += (_, _) =>
            window.Dispatcher.BeginInvoke(DispatcherPriority.Background, ReportFocus);
    }

    /// <summary>"Away from Shepherd Term" switched: log it, and send deferred questions right away when turned on.</summary>
    private static void OnAwayChanged(bool away)
    {
        try
        {
            Ask.Log.Write($"AWAY {(away ? "on" : "off")} pending={Service.PendingCount}");
            _ = Task.Run(() => Service.OnAwayChanged(away));
            UpdateIndicator();
        }
        catch (Exception ex)
        {
            TeamsForwarding.LogError(Ask.Log, "away", ex);
        }
    }

    /// <summary>Settings changed (Teams on/off, URL): re-evaluate the Away toggle.</summary>
    private static void RefreshAway()
    {
        try
        {
            Application.Current?.Dispatcher.BeginInvoke(() => _viewModel?.TeamsAway.Refresh());
        }
        catch (Exception ex)
        {
            TeamsForwarding.LogError(Ask.Log, "away refresh", ex);
        }
    }

    /// <summary>
    /// The user typed into a pane: cancels its deferred (unsent) questions and any pending "still
    /// waiting" follow-up. Per keystroke; cheap.
    /// </summary>
    public static void OnLocalInput(string paneId)
    {
        Service.OnLocalInput(paneId);
        Ask.FollowUps.OnLocalInput(paneId);
    }

    private static Task SendFollowUp(TerminalNotification notification)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            Ask.Log.Write($"ERROR follow-up pane={notification.PaneId ?? "-"}: no UI dispatcher, not forwarded");
            return Task.CompletedTask;
        }
        TeamsForwarding.Forward(notification, dispatcher, Service, ResolveContext, Ask.Log);
        return Task.CompletedTask;
    }

    private static Task SendNotice(TerminalNotification notification)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            Ask.Log.Write($"ERROR notice pane={notification.PaneId ?? "-"}: no UI dispatcher, not forwarded");
            return Task.CompletedTask;
        }
        dispatcher.BeginInvoke(() =>
        {
            TeamsNotificationContext context;
            try { context = ResolveContext(notification); }
            catch (Exception ex)
            {
                TeamsForwarding.LogError(Ask.Log, $"resolve context pane={notification.PaneId ?? "-"}", ex);
                context = new TeamsNotificationContext();
            }
            _ = Task.Run(() => Service.SendNoticeAsync(notification, context));
        });
        return Task.CompletedTask;
    }

    /// <summary>The pane closed: its deferred questions are dropped.</summary>
    public static void OnPaneClosed(string paneId)
    {
        try
        {
            Service.OnPaneClosed(paneId);
            Ask.FollowUps.OnPaneClosed(paneId);
        }
        catch (Exception ex) { TeamsForwarding.LogError(Ask.Log, "pane closed", ex); }
    }

    /// <summary>Is a Shepherd Term window active and the main window not minimized? Must run on the UI thread.</summary>
    private static bool IsAppFocused()
    {
        if (_mainWindow?.WindowState == System.Windows.WindowState.Minimized)
            return false;
        return Application.Current?.Windows.OfType<Window>().Any(w => w.IsActive) == true;
    }

    private static void ReportFocus()
    {
        try
        {
            var focused = IsAppFocused();
            if (_lastFocused == focused)
                return;
            _lastFocused = focused;
            _ = Task.Run(() => Service.OnAppFocusChanged(focused));
        }
        catch (Exception ex)
        {
            TeamsForwarding.LogError(Ask.Log, "focus", ex);
        }
    }

    private static void CheckPending()
    {
        // Re-check focus every tick too: window events can be missed (e.g. leaving Shepherd Term from the Settings window).
        ReportFocus();
        if (Service.PendingCount > 0)
            _ = Task.Run(Service.ProcessPendingAsync);
        RefreshMessageCard("tick");
    }

    /// <summary>
    /// Posts the "Message an agent" card if one is due (none yet, used, expired, or the pane set
    /// changed; the service throttles). Off the UI thread; a no-op while the setting is off.
    /// </summary>
    private static void RefreshMessageCard(string trigger)
    {
        try
        {
            var s = SettingsService.Current;
            if (!s.TeamsNotificationsEnabled || !s.TeamsMessageCardEnabled)
                return;
            _ = Task.Run(() => MessageCards.TickAsync(trigger));
        }
        catch (Exception ex)
        {
            TeamsForwarding.LogError(Ask.Log, "message card", ex);
        }
    }

    /// <summary>Starts/stops the answers watcher to match the current settings (off the UI thread).</summary>
    public static void ApplyAskSettings()
    {
        _ = Task.Run(() =>
        {
            try { Ask.Apply(); }
            catch (Exception ex) { TeamsForwarding.LogError(Ask.Log, "apply answer settings", ex); /* answers must never take the app down */ }
            UpdateIndicator();
        });
    }

    private static void UpdateIndicator()
    {
        try
        {
            var running = Ask.IsRunning;
            var pending = Service.PendingCount;
            var away = SettingsService.Current.TeamsAway;
            var tooltip = running ? $"Answers from Teams are on. {Ask.Processor.LastStatus}" : "";
            if (running && away)
                tooltip += " Away from Shepherd Term is on: questions and notifications go to Teams right away.";
            if (running && pending > 0)
                tooltip += $" {pending} question{(pending == 1 ? "" : "s")} waiting: sent to Teams when you switch away from Shepherd Term or go idle, cancelled if you answer in the pane.";
            Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_viewModel == null) return;
                _viewModel.TeamsInboundActive = running;
                _viewModel.TeamsInboundTooltip = tooltip;
                if (_toastTimer?.IsEnabled != true)
                    _viewModel.TeamsInboundLabel = MainViewModel.TeamsLabel(pending, away);
            });
        }
        catch (Exception ex)
        {
            TeamsForwarding.LogError(Ask.Log, "status indicator", ex);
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
                        _viewModel.TeamsInboundLabel = MainViewModel.TeamsLabel(Service.PendingCount, SettingsService.Current.TeamsAway);
                };
                _toastTimer.Start();
            });
        }
        catch (Exception ex)
        {
            TeamsForwarding.LogError(Ask.Log, "answered toast", ex);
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
            {
                Ask.Log.Write($"ERROR notification pane={notification.PaneId ?? "-"}: no UI dispatcher, not forwarded");
                return;
            }

            TeamsForwarding.Forward(notification, dispatcher, Service, ResolveContext, Ask.Log);
        }
        catch (Exception ex)
        {
            // Never let Teams forwarding affect the notification pipeline.
            TeamsForwarding.LogError(Ask.Log, $"notification pane={notification.PaneId ?? "-"}", ex);
        }
    }

    /// <summary>Builds the context for a notification. Must run on the UI thread.</summary>
    public static TeamsNotificationContext ResolveContext(TerminalNotification notification)
    {
        var isActive = TeamsForwarding.IsAnyWindowActive();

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
