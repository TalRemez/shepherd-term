using System.Text;
using System.Windows.Controls;
using System.Windows.Threading;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>
/// A pane's own OSC notification (raised on the session's read thread) must reach the
/// NotificationAdded subscribers (toast, pane status, dashboard) through the same wiring the app
/// uses: SurfaceViewModel → PaneNotificationRelay → NotificationService (bound to a ListBox, as in
/// the notification panel).
/// </summary>
public class PaneNotificationTests
{
    private const string Osc777 = "\u001b]777;notify;Agent needs input;Continue? (y/n)\u0007";

    [Fact]
    public void PaneOsc_RaisedOnReadThread_WithBoundNotificationList_ReachesNotificationAdded()
    {
        Sta.Run(() =>
        {
            var notifications = new NotificationService();
            var list = new ListBox { ItemsSource = notifications.Notifications };
            _ = list.Items.Count;
            var added = new List<TerminalNotification>();
            notifications.NotificationAdded += n => added.Add(n);

            var session = new TerminalSession("pane-1");
            PaneNotificationRelay.Wire(session, notifications, "ws-1", "surf-1", "pane-1", Dispatcher.CurrentDispatcher);
            var feed = Task.Run(() => session.FeedOutput(Encoding.UTF8.GetBytes(Osc777)));

            PumpUntil(() => feed.IsCompleted && added.Count > 0);

            added.Should().ContainSingle();
            var n = added[0];
            (n.WorkspaceId, n.SurfaceId, n.PaneId, n.Source).Should().Be(("ws-1", "surf-1", "pane-1", NotificationSource.Osc9));
            n.Title.Should().Be("Agent needs input");
            notifications.Notifications.Should().ContainSingle();
        });
    }

    [Fact]
    public void PaneOsc_UpdateMarker_IsStrippedAndMarkedAsUpdate()
    {
        Sta.Run(() =>
        {
            var notifications = new NotificationService();
            var added = new List<TerminalNotification>();
            notifications.NotificationAdded += n => added.Add(n);

            var session = new TerminalSession("pane-1");
            PaneNotificationRelay.Wire(session, notifications, "ws-1", "surf-1", "pane-1", Dispatcher.CurrentDispatcher);
            var feed = Task.Run(() => session.FeedOutput(Encoding.UTF8.GetBytes("\u001b]777;notify;[update] Claude;Tests passed\u0007")));

            PumpUntil(() => feed.IsCompleted && added.Count > 0);

            added.Should().ContainSingle();
            added[0].IsUpdate.Should().BeTrue("an update doesn't wait for a reply");
            (added[0].Title, added[0].Body).Should().Be(("Claude", "Tests passed"));
        });
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Sta.DoEvents();
            Thread.Sleep(10);
        }
    }
}
