using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

public class NotificationServiceTests
{
    private static void Add(NotificationService s, string ws, string body = "b", string title = "t") =>
        s.AddNotification(ws, "surf", "pane", title, null, body, NotificationSource.Osc9);

    [Fact]
    public void Add_InsertsNewestFirst_AndIsUnread()
    {
        var s = new NotificationService();
        Add(s, "w", "first");
        Add(s, "w", "second");
        s.Notifications.Select(n => n.Body).Should().Equal("second", "first");
        s.UnreadCount.Should().Be(2);
        s.Notifications[0].Source.Should().Be(NotificationSource.Osc9);
    }

    [Fact]
    public void Add_RaisesEvents()
    {
        var s = new NotificationService();
        TerminalNotification? added = null;
        int unreadChanged = 0;
        s.NotificationAdded += n => added = n;
        s.UnreadCountChanged += () => unreadChanged++;
        s.AddNotification("w", "sf", null, "Title", "Sub", "Body", NotificationSource.Cli);
        added!.Title.Should().Be("Title");
        added.Subtitle.Should().Be("Sub");
        added.PaneId.Should().BeNull();
        unreadChanged.Should().Be(1);
    }

    [Fact]
    public void Add_CapsAt500_DroppingOldest()
    {
        var s = new NotificationService();
        for (int i = 0; i < 510; i++)
            Add(s, "w", "n" + i);
        s.Notifications.Should().HaveCount(500);
        s.Notifications[0].Body.Should().Be("n509");
        s.Notifications[^1].Body.Should().Be("n10");
    }

    [Fact]
    public void MarkAsRead_SingleNotification()
    {
        var s = new NotificationService();
        Add(s, "w");
        Add(s, "w");
        int changed = 0;
        s.UnreadCountChanged += () => changed++;
        s.MarkAsRead(s.Notifications[1].Id);
        s.UnreadCount.Should().Be(1);
        s.Notifications[1].IsRead.Should().BeTrue();
        changed.Should().Be(1);
    }

    [Fact]
    public void MarkAsRead_UnknownId_NoEvent()
    {
        var s = new NotificationService();
        Add(s, "w");
        int changed = 0;
        s.UnreadCountChanged += () => changed++;
        s.MarkAsRead("nope");
        changed.Should().Be(0);
        s.UnreadCount.Should().Be(1);
    }

    [Fact]
    public void MarkWorkspaceAsRead_OnlyThatWorkspace()
    {
        var s = new NotificationService();
        Add(s, "a"); Add(s, "b"); Add(s, "a");
        s.MarkWorkspaceAsRead("a");
        s.GetUnreadCount("a").Should().Be(0);
        s.GetUnreadCount("b").Should().Be(1);
        s.UnreadCount.Should().Be(1);
    }

    [Fact]
    public void MarkAllAsRead_ClearsUnread()
    {
        var s = new NotificationService();
        Add(s, "a"); Add(s, "b");
        s.MarkAllAsRead();
        s.UnreadCount.Should().Be(0);
        s.GetLatestUnread().Should().BeNull();
    }

    [Fact]
    public void GetLatestUnread_SkipsReadOnes()
    {
        var s = new NotificationService();
        Add(s, "w", "old");
        Add(s, "w", "new");
        s.MarkAsRead(s.Notifications[0].Id);
        s.GetLatestUnread()!.Body.Should().Be("old");
    }

    [Fact]
    public void GetLatestText_ReturnsNewestBodyForWorkspace_EvenIfRead()
    {
        var s = new NotificationService();
        Add(s, "a", "a1");
        Add(s, "b", "b1");
        Add(s, "a", "a2");
        s.MarkAllAsRead();
        s.GetLatestText("a").Should().Be("a2");
        s.GetLatestText("b").Should().Be("b1");
        s.GetLatestText("zzz").Should().BeNull();
    }

    [Fact]
    public void Clear_RemovesAll()
    {
        var s = new NotificationService();
        Add(s, "a");
        int changed = 0;
        s.UnreadCountChanged += () => changed++;
        s.Clear();
        s.Notifications.Should().BeEmpty();
        s.UnreadCount.Should().Be(0);
        changed.Should().Be(1);
    }

    [Fact]
    public void ConcurrentAdds_DoNotLoseOrCorrupt()
    {
        var s = new NotificationService();
        Parallel.For(0, 400, i => Add(s, "w", "n" + i));
        s.Notifications.Should().HaveCount(400);
        s.Notifications.Select(n => n.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Notification_Record_Defaults()
    {
        var n = new TerminalNotification { WorkspaceId = "w", SurfaceId = "s", Title = "t", Body = "b" };
        n.Id.Should().NotBeNullOrEmpty();
        n.IsRead.Should().BeFalse();
        n.Timestamp.Kind.Should().Be(DateTimeKind.Utc);
    }
}
