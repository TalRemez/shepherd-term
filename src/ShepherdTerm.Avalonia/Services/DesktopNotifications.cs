using Avalonia.Controls;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Platform;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Services;

/// <summary>
/// OS notifications for new Shepherd Term notifications while the main window isn't active (the WPF
/// app's toast wiring in App.xaml.cs). <see cref="NotificationService"/> stays UI-affine: entries
/// arrive on the UI thread (pane OSC notifications through <see cref="PaneNotificationRelay"/>, CLI
/// ones from the pipe handler), and a click on the OS notification comes back through the
/// dispatcher: it raises the window, jumps to the pane and marks the entry read.
/// </summary>
public static class DesktopNotifications
{
    private static Window? _window;
    private static MainViewModel? _viewModel;
    private static NotificationService? _service;

    /// <summary>Test seam: what gets shown (default: <see cref="OsNotifications.Show"/>).</summary>
    internal static Action<OsNotification> Sink { get; set; } = OsNotifications.Show;

    /// <summary>Starts showing OS notifications for the window's model (once).</summary>
    public static void Attach(Window window, MainViewModel? viewModel, NotificationService service)
    {
        _window = window;
        _viewModel = viewModel;
        if (!ReferenceEquals(_service, service))
        {
            if (_service != null)
                _service.NotificationAdded -= OnNotificationAdded;
            _service = service;
            service.NotificationAdded += OnNotificationAdded;
        }
        if (Interlocked.Exchange(ref _activationHooked, 1) == 0)
        {
            OsNotifications.Activated += id => Dispatcher.UIThread.Post(() => Activate(id));
            OsNotifications.Prepare(); // macOS: native notifications ask for permission once, now
        }
    }

    private static int _activationHooked;

    private static void OnNotificationAdded(TerminalNotification notification)
    {
        // The window is UI-affine: hop over if a notification arrives off-thread anyway.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnNotificationAdded(notification));
            return;
        }
        if (_window == null || _window.IsActive)
            return;
        var workspace = _viewModel?.Workspaces.FirstOrDefault(w => w.Workspace.Id == notification.WorkspaceId);
        Sink(new OsNotification(
            notification.Title,
            notification.Body,
            workspace != null ? $"Workspace: {workspace.Name}" : null,
            notification.Id));
    }

    /// <summary>An OS notification was clicked (UI thread): bring the app to that pane.</summary>
    internal static void Activate(string notificationId)
    {
        try
        {
            var notification = _service?.Notifications.FirstOrDefault(n => n.Id == notificationId);
            if (_window != null)
            {
                if (_window.WindowState == global::Avalonia.Controls.WindowState.Minimized)
                    _window.WindowState = global::Avalonia.Controls.WindowState.Normal;
                _window.Activate();
            }
            if (notification == null)
                return;
            PaneNavigator.NavigateTo(_viewModel, notification.WorkspaceId, notification.SurfaceId, notification.PaneId);
            _service?.MarkAsRead(notification.Id);
        }
        catch (Exception ex)
        {
            AppServices.Log($"[Notifications] activation failed: {ex.GetType().Name}");
        }
    }
}
