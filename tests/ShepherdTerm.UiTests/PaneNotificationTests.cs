using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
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
/// A pane's own OSC notification (raised on the session's read thread) must reach Teams through
/// the same wiring the app uses: SurfaceViewModel → PaneNotificationRelay → NotificationService
/// (bound to a ListBox, as in the notification panel) → TeamsForwarding → TeamsNotificationService.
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
    public void PaneOsc_ThroughBridgeForwarding_IssuesQuestionAndSendsCard()
    {
        var root = Path.Combine(Path.GetTempPath(), "sterm-uitest-teams-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Sta.Run(() =>
            {
                var handler = new RecordingHandler();
                var pane = new TeamsPaneRef("ws-1", "surf-1", "pane-1");
                var ask = new TeamsAskService(
                    () => new TeamsAskOptions { Enabled = true, AnswersFolder = Path.Combine(root, "answers") },
                    new OnePaneHost(pane),
                    Path.Combine(root, "teams-ask-state.json"),
                    Path.Combine(root, "teams-inbound.log"));
                var teams = new TeamsNotificationService(
                    () => new TeamsNotificationOptions
                    {
                        Enabled = true,
                        WebhookUrl = "https://example.invalid/workflows/hook",
                        OnlyWhenInactive = false,
                        OnlyAgentNotifications = false,
                        TwoWay = true,
                        MinIntervalSeconds = 0,
                    },
                    handler)
                {
                    QuestionProvider = TeamsForwarding.QuestionProvider(ask),
                    Log = ask.Log,
                };

                var notifications = new NotificationService();
                var list = new ListBox { ItemsSource = notifications.Notifications };
                _ = list.Items.Count;
                var dispatcher = Dispatcher.CurrentDispatcher;
                notifications.NotificationAdded += n => TeamsForwarding.Forward(
                    n, dispatcher, teams,
                    _ => new TeamsNotificationContext { WorkspaceName = "Backend", PaneTitle = "Claude", IsAppActive = true },
                    ask.Log);

                var session = new TerminalSession("pane-1");
                PaneNotificationRelay.Wire(session, notifications, pane.WorkspaceId, pane.SurfaceId, pane.PaneId, dispatcher);
                _ = Task.Run(() => session.FeedOutput(Encoding.UTF8.GetBytes(Osc777)));

                var logPath = Path.Combine(root, "teams-inbound.log");
                string Log()
                {
                    // The dispatch runs on a background task and may be appending right now.
                    try
                    {
                        using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        return new StreamReader(stream).ReadToEnd();
                    }
                    catch (IOException) { return ""; }
                }
                PumpUntil(() => Log().Contains("DISPATCH"));

                Log().Should().Contain("ISSUED q=");
                Log().Should().Contain("DISPATCH outcome=Sent kind=question pane=pane-1 src=Osc9");
                handler.Bodies.Should().ContainSingle().Which.Should().Contain("\"kind\":\"question\"");
            });
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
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

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class OnePaneHost(TeamsPaneRef pane) : ITeamsPaneHost
    {
        public TeamsPaneInfo? FindPane(TeamsPaneRef p) => p.PaneId == pane.PaneId ? new TeamsPaneInfo("Backend", "Claude") : null;
        public bool Write(TeamsPaneRef p, byte[] data) => p.PaneId == pane.PaneId;
    }
}
