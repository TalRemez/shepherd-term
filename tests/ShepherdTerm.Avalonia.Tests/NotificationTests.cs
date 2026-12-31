using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using FluentAssertions;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Platform;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>The notification panel, the pane → NotificationService relay and the OS notification glue.</summary>
public class NotificationTests
{
    private const string Osc777 = "\u001b]777;notify;Agent needs input;Continue? (y/n)\u0007";

    private static NotificationService Service(int count, int read = 0)
    {
        var service = new NotificationService();
        for (int i = 0; i < count; i++)
            service.AddNotification("ws-1", "tab-1", $"pane-{i}", $"Title {i}", null, $"Body {i}", NotificationSource.Cli);
        foreach (var n in service.Notifications.Reverse().Take(read))
            service.MarkAsRead(n.Id);
        return service;
    }

    private static (NotificationPanel Panel, Window Window) Shown(NotificationService service)
    {
        var panel = new NotificationPanel(service, n => $"Backend / {n.PaneId}");
        var window = new Window { Width = 800, Height = 600, Content = new Panel { Children = { panel } } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (panel, window);
    }

    private static IEnumerable<T> Descendants<T>(ILogical root) where T : class => root.GetLogicalDescendants().OfType<T>();

    [AvaloniaFact]
    public void Panel_ListsNewestFirst_UnreadMarkedNotByColorOnly()
    {
        var service = Service(3, read: 1); // "Title 0" (oldest) is read
        var (panel, _) = Shown(service);

        panel.RowElements.Select(r => ((TerminalNotification)r.Tag!).Title).Should().Equal("Title 2", "Title 1", "Title 0");
        panel.SummaryText.Should().Be("2 unread");
        var unread = panel.RowElements[0];
        Descendants<TextBlock>(unread).Select(t => t.Text).Should().Contain(["●", "✉", "Backend / pane-2", "Body 2"]);
        AutomationProperties.GetName(unread).Should().StartWith("Unread: Notification: Title 2");
        var read = panel.RowElements[2];
        Descendants<TextBlock>(read).Select(t => t.Text).Should().NotContain("●");
        AutomationProperties.GetName(read).Should().StartWith("Notification: Title 0");
    }

    [AvaloniaFact]
    public void Panel_QuestionsAndUpdates_HaveTheirOwnMark()
    {
        var service = new NotificationService();
        service.AddNotification("ws", "tab", "p", "Deploy?", null, "Continue?", NotificationSource.Cli, ask: true);
        service.AddNotification("ws", "tab", "p", "Progress", null, "Half way", NotificationSource.Cli, update: true);
        var (panel, _) = Shown(service);

        Descendants<TextBlock>(panel.RowElements[0]).Select(t => t.Text).Should().Contain("ℹ");
        Descendants<TextBlock>(panel.RowElements[1]).Select(t => t.Text).Should().Contain("?");
    }

    [AvaloniaFact]
    public void ClickingAnEntry_MarksItRead_AndAsksToGoToItsPane()
    {
        var service = Service(2);
        var (panel, window) = Shown(service);
        var navigated = new List<TerminalNotification>();
        panel.NavigateRequested += navigated.Add;
        var row = panel.RowElements[1];
        var point = row.TranslatePoint(new Point(80, 14), window)!.Value;

        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        navigated.Select(n => n.PaneId).Should().Equal("pane-0");
        service.Notifications.Single(n => n.PaneId == "pane-0").IsRead.Should().BeTrue();
        service.UnreadCount.Should().Be(1);
        panel.SummaryText.Should().Be("1 unread", "the list follows the change");
    }

    [AvaloniaFact]
    public void MarkOne_MarkAll_AndClear()
    {
        var service = Service(3);
        var (panel, _) = Shown(service);

        Descendants<Button>(panel.RowElements[0]).Single(b => AutomationProperties.GetName(b) == "Mark as read")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        service.UnreadCount.Should().Be(2);

        panel.MarkAllButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        service.UnreadCount.Should().Be(0);
        panel.SummaryText.Should().Be("All read");
        panel.MarkAllButton.IsEnabled.Should().BeFalse();

        panel.ClearButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        service.Notifications.Should().BeEmpty();
        panel.RowElements.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void HiddenPanel_DoesNoWork_UntilShown()
    {
        var service = Service(1);
        var (panel, _) = Shown(service);
        panel.IsVisible = false;

        service.AddNotification("ws-1", "tab-1", "pane-x", "New one", null, "", NotificationSource.Osc9);
        Dispatcher.UIThread.RunJobs();
        panel.RowElements.Should().HaveCount(1, "no rebuild while hidden");

        panel.IsVisible = true;
        panel.RowElements.Should().HaveCount(2);
    }

    [AvaloniaFact]
    public void CloseButton_RaisesCloseRequested()
    {
        var (panel, _) = Shown(Service(0));
        bool closed = false;
        panel.CloseRequested += () => closed = true;
        panel.CloseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        closed.Should().BeTrue();
        Descendants<TextBlock>(panel).Should().Contain(t => t.Text == "No notifications yet");
    }

    [AvaloniaFact]
    public void PaneOsc_RaisedOnReadThread_WithShownPanel_ReachesNotificationAdded()
    {
        var notifications = new NotificationService();
        Shown(notifications);
        var added = new List<TerminalNotification>();
        notifications.NotificationAdded += added.Add;

        var session = new TerminalSession("pane-1");
        PaneNotificationRelay.Wire(session, notifications, "ws-1", "surf-1", "pane-1");
        var feed = Task.Run(() => session.FeedOutput(Encoding.UTF8.GetBytes(Osc777)));

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!(feed.IsCompleted && added.Count > 0) && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }

        added.Should().ContainSingle();
        var n = added[0];
        (n.WorkspaceId, n.SurfaceId, n.PaneId, n.Source).Should().Be(("ws-1", "surf-1", "pane-1", NotificationSource.Osc9));
        n.Title.Should().Be("Agent needs input");
        notifications.Notifications.Should().ContainSingle();
    }

    [AvaloniaFact]
    public void OsNotification_OnlyWhileTheWindowIsNotActive_AndClickMarksRead()
    {
        var shown = new List<OsNotification>();
        var previous = DesktopNotifications.Sink;
        DesktopNotifications.Sink = shown.Add;
        try
        {
            var service = new NotificationService();
            var window = new Window(); // never shown: not active
            DesktopNotifications.Attach(window, null, service);

            service.AddNotification("ws-1", "tab-1", "pane-1", "Agent needs input", null, "Continue?", NotificationSource.Osc9);

            shown.Should().ContainSingle();
            shown[0].Title.Should().Be("Agent needs input");
            shown[0].Body.Should().Be("Continue?");
            shown[0].NotificationId.Should().Be(service.Notifications[0].Id);

            DesktopNotifications.Activate(shown[0].NotificationId);
            service.Notifications[0].IsRead.Should().BeTrue("clicking the OS notification acknowledges it");
        }
        finally
        {
            DesktopNotifications.Sink = previous;
        }
    }

    [Fact]
    public void Clean_DropsControlCharacters_AndCaps()
    {
        OsNotifications.Clean("a\u001b[31mred\u0007\tb\r\nc", 100).Should().Be("a[31mred b \nc");
        var capped = OsNotifications.Clean(new string('x', 500), 50);
        capped.Should().HaveLength(50).And.EndWith("…");
        OsNotifications.Clean(null, 10).Should().BeEmpty();
    }

    [Fact]
    public void Mac_PassesTextsAsArguments_NeverInTheScript()
    {
        const string hostile = "\"); do shell script \"touch /tmp/pwned\" --";
        var psi = OsNotifications.MacStartInfo(hostile, "-body", "Workspace: x");
        var args = psi.ArgumentList.ToList();

        psi.FileName.Should().Be("/usr/bin/osascript");
        psi.UseShellExecute.Should().BeFalse();
        args.Where((_, i) => i < 6 && i % 2 == 1).Should().OnlyContain(s => !s.Contains("pwned"), "the script text is fixed");
        args[1].Should().Be("on run argv");
        args.Skip(6).Should().Equal(hostile, " -body", "Workspace: x");
    }

    [Fact]
    public void Linux_EndsOptionsBeforeTheTexts_AndEscapesMarkup()
    {
        var psi = OsNotifications.LinuxStartInfo("/usr/bin/notify-send", "-t 0", "<b>x</b> & y", withAction: true);
        var args = psi.ArgumentList.ToList();

        args.Should().Contain(["--action=default=Open", "--wait"]);
        args.IndexOf("--").Should().Be(args.Count - 3);
        args[^2].Should().Be("-t 0");
        args[^1].Should().Be("&lt;b&gt;x&lt;/b&gt; &amp; y");
        psi.UseShellExecute.Should().BeFalse();
    }
}
