using Avalonia.Threading;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.Services;

/// <summary>
/// Turns a pane's OSC 9/99/777 notifications into <see cref="NotificationService"/> entries.
/// <see cref="TerminalSession.NotificationReceived"/> fires on the read thread, but the service is
/// UI-affine (bound to the notification panel; adding from the read thread once lost the
/// NotificationAdded event, AGENTS.md), so entries are always added on the UI thread.
/// </summary>
public static class PaneNotificationRelay
{
    public static void Wire(TerminalSession session, NotificationService notifications, string workspaceId, string surfaceId, string paneId)
    {
        session.NotificationReceived += (title, subtitle, body) =>
        {
            // "[update] …" marks an update that doesn't wait for a reply (like `sterm notify --update`).
            var update = NotificationUpdateMarker.TryStrip(title, body, out var cleanTitle, out var cleanBody);
            void Add() => notifications.AddNotification(
                workspaceId, surfaceId, paneId,
                update ? (cleanTitle.Length > 0 ? cleanTitle : "Terminal") : title, subtitle, update ? cleanBody : body,
                NotificationSource.Osc9, update: update);

            if (Dispatcher.UIThread.CheckAccess())
                Add();
            else
                Dispatcher.UIThread.Post(Add);
        };
    }
}
