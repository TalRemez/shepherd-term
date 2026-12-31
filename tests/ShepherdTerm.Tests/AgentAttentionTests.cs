using ShepherdTerm.Core.Platform;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Integration;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>The configurable "needs you" sources (Settings → Agent attention) and their defaults.</summary>
public class AgentAttentionTests
{
    private const string Pane = "pane-1";

    private sealed class Harness
    {
        public DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        public PaneActivityOptions Options = new();
        public PaneActivityTracker Tracker { get; }

        public Harness() => Tracker = new PaneActivityTracker(() => Now, () => Options);

        public PaneActivity State(string pane = Pane)
        {
            Tracker.Tick();
            return Tracker.GetState(pane);
        }

        public void Advance(double seconds) => Now += TimeSpan.FromSeconds(seconds);
    }

    // ── Notifications / Teams ───────────────────────────────────

    [Theory]
    [InlineData(true, PaneActivity.NeedsInput)]
    [InlineData(false, PaneActivity.None)]
    public void Notification_FollowsItsToggle(bool on, PaneActivity expected)
    {
        var h = new Harness { Options = new PaneActivityOptions { NotificationsMeanAttention = on } };
        h.Tracker.OnAttention(Pane, AttentionSource.Notification);
        h.State().Should().Be(expected);
    }

    [Theory]
    [InlineData(true, PaneActivity.NeedsInput)]
    [InlineData(false, PaneActivity.None)]
    public void TeamsQuestion_FollowsItsToggle(bool on, PaneActivity expected)
    {
        var h = new Harness { Options = new PaneActivityOptions { TeamsQuestionsMeanAttention = on } };
        h.Tracker.OnAttention(Pane, AttentionSource.TeamsQuestion);
        h.State().Should().Be(expected);
    }

    [Fact]
    public void Sources_AreIndependent()
    {
        var h = new Harness { Options = new PaneActivityOptions { NotificationsMeanAttention = false } };
        h.Tracker.OnAttention(Pane, AttentionSource.TeamsQuestion);
        h.State().Should().Be(PaneActivity.NeedsInput, "Teams questions are still on");
    }

    // ── Hooks ───────────────────────────────────────────────────

    private static Dictionary<string, string> HookArgs(string eventName, string state) => new()
    {
        ["paneId"] = Pane,
        ["agent"] = "claude",
        ["event"] = eventName,
        ["state"] = state,
        ["sessionId"] = "abc-123",
        ["message"] = "Claude needs your permission",
    };

    private static (PaneActivityTracker Tracker, PaneAgentSessionStore Store, AgentHookHandler Handler, List<AgentHookNotification> Notes) Hook(bool reports, bool notifications)
    {
        var tracker = new PaneActivityTracker();
        var store = new PaneAgentSessionStore(null, TimeSpan.FromMilliseconds(10));
        var notes = new List<AgentHookNotification>();
        var handler = new AgentHookHandler(tracker, store)
        {
            Notify = notes.Add,
            ReportsEnabled = () => reports,
            NotificationsEnabled = () => notifications,
        };
        return (tracker, store, handler, notes);
    }

    [Fact]
    public void Hooks_On_NeedsInputAndNotification()
    {
        var (tracker, _, handler, notes) = Hook(reports: true, notifications: true);
        handler.Handle(HookArgs("Notification", "needs-input"));
        tracker.GetState(Pane).Should().Be(PaneActivity.NeedsInput);
        notes.Should().ContainSingle();
    }

    [Fact]
    public void Hooks_Off_IgnoresStateAndNotification_ButKeepsTheSessionForResume()
    {
        var (tracker, store, handler, notes) = Hook(reports: false, notifications: true);

        handler.Handle(HookArgs("Notification", "needs-input")).Should().Contain("\"ok\":true");
        handler.Handle(HookArgs("UserPromptSubmit", "working"));
        tracker.Tick();

        tracker.GetState(Pane).Should().Be(PaneActivity.None);
        notes.Should().BeEmpty();
        store.Get(Pane)!.SessionId.Should().Be("abc-123");
    }

    [Fact]
    public void HookNotification_Off_StillNeedsInput_ButNoShepherdTermNotification()
    {
        var (tracker, _, handler, notes) = Hook(reports: true, notifications: false);
        handler.Handle(HookArgs("Notification", "needs-input"));
        tracker.GetState(Pane).Should().Be(PaneActivity.NeedsInput);
        notes.Should().BeEmpty();
    }

    // ── Bell ────────────────────────────────────────────────────

    [Fact]
    public void Bell_FromFocusedPane_IgnoredByDefault()
    {
        var h = new Harness();
        h.Tracker.SetFocus(Pane, appActive: true);
        h.Tracker.OnBell(Pane);
        h.State().Should().Be(PaneActivity.None);
    }

    [Fact]
    public void Bell_FromFocusedPane_MarksIt_WhenTheSubOptionIsOn()
    {
        var h = new Harness { Options = new PaneActivityOptions { BellFromFocusedPane = true } };
        h.Tracker.SetFocus(Pane, appActive: true);
        h.Tracker.OnBell(Pane);
        h.State().Should().Be(PaneActivity.NeedsInput);
        h.Tracker.GetInfo(Pane).Acknowledged.Should().BeTrue("the user is looking at it: no workspace flash");
    }

    [Fact]
    public void Bell_FocusedSubOption_NeedsTheBellSource()
    {
        var h = new Harness { Options = new PaneActivityOptions { BellMeansAttention = false, BellFromFocusedPane = true } };
        h.Tracker.SetFocus(Pane, appActive: true);
        h.Tracker.OnBell(Pane);
        h.State().Should().Be(PaneActivity.None);
    }

    [Fact]
    public void Bell_BurstWithinTheDebounce_IsOneEvent()
    {
        var h = new Harness();
        h.Tracker.SetFocus("other", appActive: true);
        h.Tracker.OnBell(Pane);
        h.State().Should().Be(PaneActivity.NeedsInput);

        // The user answers right away; the rest of the burst must not mark the pane again.
        h.Tracker.OnLocalInput(Pane);
        h.Advance(0.5);
        h.Tracker.OnBell(Pane);
        h.Advance(1);
        h.Tracker.OnBell(Pane);
        h.State().Should().Be(PaneActivity.Idle);
    }

    [Fact]
    public void Bell_BurstDoesNotUnacknowledge()
    {
        var h = new Harness();
        h.Tracker.SetFocus("other", appActive: true);
        h.Tracker.OnBell(Pane);
        h.Tracker.Tick();
        h.Tracker.SetFocus(Pane, appActive: false); // switched away from Shepherd Term, then back
        h.Tracker.SetFocus(Pane, appActive: true);
        h.Tracker.Tick();
        h.Tracker.GetInfo(Pane).Acknowledged.Should().BeTrue();

        h.Tracker.SetFocus("other", appActive: true);
        h.Advance(1);
        h.Tracker.OnBell(Pane);
        h.Tracker.Tick();
        h.Tracker.GetInfo(Pane).Acknowledged.Should().BeTrue("same burst: no new flash");
    }

    [Fact]
    public void Bell_AfterTheDebounce_IsANewEvent()
    {
        var h = new Harness();
        h.Tracker.SetFocus("other", appActive: true);
        h.Tracker.OnBell(Pane);
        h.Tracker.OnLocalInput(Pane);
        h.Advance(2.5);
        h.Tracker.OnBell(Pane);
        h.State().Should().Be(PaneActivity.NeedsInput);
    }

    [Fact]
    public void Bell_DebounceIsPerPane()
    {
        var h = new Harness();
        h.Tracker.SetFocus("other", appActive: true);
        h.Tracker.OnBell(Pane);
        h.Tracker.OnBell("pane-2");
        h.State("pane-2").Should().Be(PaneActivity.NeedsInput);
    }

    [Fact]
    public void Bell_IgnoredBellsDontStartTheDebounce()
    {
        var h = new Harness();
        h.Tracker.SetFocus(Pane, appActive: true);
        h.Tracker.OnBell(Pane); // focused: ignored
        h.Tracker.SetFocus("other", appActive: true);
        h.Advance(0.5);
        h.Tracker.OnBell(Pane);
        h.State().Should().Be(PaneActivity.NeedsInput);
    }

    // ── Settings → options, defaults ────────────────────────────

    [Fact]
    public void Options_FromSettings_MapEverySource()
    {
        var s = new ShepherdSettings
        {
            AgentStatusBellMeansAttention = false,
            AttentionBellFromFocusedPane = true,
            AttentionBellDebounceSeconds = 5,
            AttentionFromNotifications = false,
            AttentionFromTeamsQuestions = false,
            AgentStatusWorkingWindowSeconds = 7,
        };
        var o = PaneActivityOptions.FromSettings(s);
        o.BellMeansAttention.Should().BeFalse();
        o.BellFromFocusedPane.Should().BeTrue();
        o.BellDebounce.Should().Be(TimeSpan.FromSeconds(5));
        o.NotificationsMeanAttention.Should().BeFalse();
        o.TeamsQuestionsMeanAttention.Should().BeFalse();
        o.WorkingWindow.Should().Be(TimeSpan.FromSeconds(7));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(1000, 60)]
    [InlineData(double.NaN, 2)]
    public void Options_BellDebounce_IsClamped(double seconds, double expected)
    {
        PaneActivityOptions.FromSettings(new ShepherdSettings { AttentionBellDebounceSeconds = seconds })
            .BellDebounce.Should().Be(TimeSpan.FromSeconds(expected));
    }

    [Fact]
    public void Defaults_SourcesOn_FocusedBellOff_SoundOff()
    {
        AssertDefaults(new ShepherdSettings());
    }

    [Fact]
    public void OldSettingsFile_WithoutTheNewKeys_GetsTheDefaults()
    {
        const string json = """{ "fontFamily": "Consolas", "agentStatusPulse": false, "agentStatusBellMeansAttention": true }""";
        var s = SettingsService.Deserialize(json, out var recovered);
        recovered.Should().BeFalse();
        s.FontFamily.Should().Be("Consolas");
        s.AgentStatusPulse.Should().BeFalse();
        AssertDefaults(s);
    }

    private static void AssertDefaults(ShepherdSettings s)
    {
        s.AttentionFromNotifications.Should().BeTrue();
        s.AttentionFromHooks.Should().BeTrue();
        s.AttentionHookCreatesNotification.Should().BeTrue();
        s.AgentStatusBellMeansAttention.Should().BeTrue();
        s.AttentionBellFromFocusedPane.Should().BeFalse();
        s.AttentionBellDebounceSeconds.Should().Be(2);
        s.AttentionFromTeamsQuestions.Should().BeTrue();
        s.AttentionPlaySound.Should().BeFalse();
        s.AgentStatusFlashTaskbar.Should().BeTrue();
        s.AgentStatusPopWindow.Should().BeTrue();
        s.AgentStatusFlashWorkspaces.Should().BeTrue();
        s.ClaudeNotifChannelRemembered.Should().BeFalse();
        s.ClaudePreviousNotifChannel.Should().BeNull();
        var o = PaneActivityOptions.FromSettings(s);
        o.Should().BeEquivalentTo(new PaneActivityOptions(), "the settings defaults and the tracker defaults agree");
    }

    [Fact]
    public void PatchFile_SetsOnlyTheGivenKeys()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sterm-test-patch-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "settings.json");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, """{ "fontSize": 20, "futureKey": [1, 2] }""");
            var memo = new ShepherdSettings { ClaudeNotifChannelRemembered = true, ClaudePreviousNotifChannel = "iterm2", FontSize = 99 };

            SettingsService.PatchFile(path, memo, ClaudeBellOption.MemoKeys).Should().BeTrue();

            var s = SettingsService.ReadFile(path);
            s.FontSize.Should().Be(20, "only the memo keys are written");
            s.ClaudeNotifChannelRemembered.Should().BeTrue();
            s.ClaudePreviousNotifChannel.Should().Be("iterm2");
            File.ReadAllText(path).Should().Contain("futureKey");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    // ── Sound throttle, sterm.exe locator ────────────────────────

    [Fact]
    public void Throttle_AllowsOncePerInterval()
    {
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var throttle = new Throttle(TimeSpan.FromSeconds(5), () => now);
        throttle.TryEnter().Should().BeTrue();
        now += TimeSpan.FromSeconds(4.9);
        throttle.TryEnter().Should().BeFalse();
        now += TimeSpan.FromSeconds(0.1);
        throttle.TryEnter().Should().BeTrue();
    }

    [Fact]
    public void Locator_PrefersTheInstall_OverADevBuild()
    {
        var devDir = @"C:\src\ShepherdTerm\src\ShepherdTerm\bin\Debug\net10.0-windows10.0.17763.0";
        var installed = @"C:\Users\me\AppData\Local\Programs\ShepherdTerm\sterm.exe";
        var exists = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { HostOs.Join(OsKind.Windows, devDir, "sterm.exe"), installed };

        StermExeLocator.Find(OsKind.Windows, devDir, n => n == "LOCALAPPDATA" ? @"C:\Users\me\AppData\Local" : null, exists.Contains)
            .Should().Be(installed);
    }

    [Fact]
    public void Locator_UsesTheAppFolder_WhenItIsAnInstall()
    {
        var appDir = @"D:\Tools\ShepherdTerm";
        StermExeLocator.Find(OsKind.Windows, appDir, n => n == "LOCALAPPDATA" ? @"C:\Users\me\AppData\Local" : null, p => p.StartsWith(appDir, StringComparison.OrdinalIgnoreCase))
            .Should().Be(@"D:\Tools\ShepherdTerm\sterm.exe");
    }

    [Fact]
    public void Locator_FallsBackToPath_ThenToTheBuild()
    {
        var devDir = @"C:\src\ShepherdTerm\src\ShepherdTerm\bin\Debug\net10.0-windows10.0.17763.0";
        Func<string, string?> env = n => n switch
        {
            "LOCALAPPDATA" => @"C:\Users\me\AppData\Local",
            "PATH" => @"C:\Windows;E:\bin",
            _ => null,
        };
        StermExeLocator.Find(OsKind.Windows, devDir, env, p => p is @"E:\bin\sterm.exe" || p.StartsWith(devDir, StringComparison.Ordinal))
            .Should().Be(@"E:\bin\sterm.exe");
        StermExeLocator.Find(OsKind.Windows, devDir, env, p => p.StartsWith(devDir, StringComparison.Ordinal))
            .Should().Be(HostOs.Join(OsKind.Windows, devDir, "sterm.exe"));
        StermExeLocator.Find(OsKind.Windows, devDir, env, _ => false).Should().BeNull();
    }
}
