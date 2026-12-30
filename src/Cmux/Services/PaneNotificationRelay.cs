using System.Windows.Threading;
using Cmux.Core.Models;
using Cmux.Core.Services;
using Cmux.Core.Terminal;

namespace Cmux.Services;

/// <summary>
/// Turns a pane's OSC 9/99/777 notifications into <see cref="NotificationService"/> entries.
/// </summary>
public static class PaneNotificationRelay
{
    /// <summary>
    /// Wires <paramref name="session"/>'s notifications to <paramref name="notifications"/> for the
    /// given pane. <see cref="TerminalSession.NotificationReceived"/> fires on the session's read
    /// thread (ConPTY reader or daemon listener), but NotificationService is UI-affine: its
    /// collection is bound to the notification panel's ListBox and the toast handler reads
    /// Application.MainWindow. Adding from the read thread threw inside the collection-changed
    /// notification, after the entry was inserted but before NotificationAdded fired, so the
    /// unread entry appeared while the Teams bridge never saw it (and TerminalSession swallowed
    /// the exception). Always add on the UI dispatcher.
    /// </summary>
    public static void Wire(
        TerminalSession session,
        NotificationService notifications,
        string workspaceId,
        string surfaceId,
        string paneId,
        Dispatcher? dispatcher)
    {
        session.NotificationReceived += (title, subtitle, body) =>
        {
            void Add() => notifications.AddNotification(
                workspaceId, surfaceId, paneId,
                title, subtitle, body, NotificationSource.Osc9);

            if (dispatcher == null || dispatcher.CheckAccess())
                Add();
            else
                dispatcher.BeginInvoke(Add);
        };
    }
}
