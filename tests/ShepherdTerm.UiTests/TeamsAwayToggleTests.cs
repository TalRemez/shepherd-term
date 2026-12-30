using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.ViewModels;
using ShepherdTerm.Views;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>
/// The "Away from Shepherd Term" pill: clicking it toggles and persists <see cref="ShepherdSettings.TeamsAway"/>,
/// and it is disabled (with a hint) until Teams is set up. Settings are in-memory: never the real file.
/// </summary>
public class TeamsAwayToggleTests
{
    private sealed class Harness
    {
        public ShepherdSettings Settings { get; } = new() { TeamsNotificationsEnabled = true };
        public int Saves { get; private set; }
        public bool Configured { get; set; } = true;
        public DateTimeOffset Now { get; set; } = new(2026, 12, 29, 13, 0, 0, TimeSpan.Zero);
        public List<bool> Changes { get; } = [];
        public TeamsAwayState State { get; }

        public Harness(bool configured = true)
        {
            Configured = configured;
            State = new TeamsAwayState(() => Settings, _ => Saves++, () => Configured, () => Now);
            State.Changed += Changes.Add;
        }
    }

    private static TeamsAwayToggle Render(TeamsAwayState state)
    {
        var control = new TeamsAwayToggle { DataContext = state };
        control.Measure(new Size(400, 40));
        control.Arrange(new Rect(0, 0, 400, 40));
        control.UpdateLayout();
        Sta.DoEvents();
        return control;
    }

    private static void Click(Button button)
    {
        var invoke = (IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke);
        invoke.Invoke();
        Sta.DoEvents();
    }

    private static string Caption(TeamsAwayToggle control) =>
        FindText(control.Button, "Caption")!.Text;

    private static TextBlock? FindText(Button button, string name) =>
        button.Template.FindName(name, button) as TextBlock;

    [Fact]
    public void Click_TurnsAwayOn_PersistsIt_AndShowsHighlightedLabel()
    {
        Sta.Run(() =>
        {
            var h = new Harness();
            var control = Render(h.State);
            control.Button.IsEnabled.Should().BeTrue();
            Caption(control).Should().Be("Away");

            Click(control.Button);

            h.Settings.TeamsAway.Should().BeTrue();
            h.Saves.Should().Be(1);
            h.Changes.Should().Equal(true);
            h.State.IsActive.Should().BeTrue();
            Caption(control).Should().Be("Away: Teams on");

            Click(control.Button);
            h.Settings.TeamsAway.Should().BeFalse();
            h.Changes.Should().Equal(true, false);
            Caption(control).Should().Be("Away");
        });
    }

    [Fact]
    public void WithoutWebhook_IsDisabled_WithSetupHint()
    {
        Sta.Run(() =>
        {
            var h = new Harness(configured: false);
            var control = Render(h.State);

            control.Button.IsEnabled.Should().BeFalse();
            control.Button.ToolTip.Should().Be("Set up Teams in Settings → Notifications first");
            ToolTipService.GetShowOnDisabled(control.Button).Should().BeTrue();

            h.State.Set(true);
            h.Settings.TeamsAway.Should().BeFalse();
            h.Saves.Should().Be(0);
        });
    }

    [Fact]
    public void Configured_HasExplainingTooltip()
    {
        Sta.Run(() =>
        {
            var control = Render(new Harness().State);
            control.Button.ToolTip.Should().Be(TeamsAwayState.AvailableToolTip);
            ((string)control.Button.ToolTip).Should().StartWith("Send agent questions to Teams right away, even while Shepherd Term is open");
        });
    }

    [Fact]
    public void PersistedAway_IsShownOnStartup()
    {
        Sta.Run(() =>
        {
            var settings = new ShepherdSettings { TeamsNotificationsEnabled = true, TeamsAway = true };
            var state = new TeamsAwayState(() => settings, _ => { }, () => true);
            Caption(Render(state)).Should().Be("Away: Teams on");
        });
    }

    [Fact]
    public void Refresh_PicksUpTeamsBeingSetUp()
    {
        Sta.Run(() =>
        {
            var h = new Harness(configured: false);
            var control = Render(h.State);
            control.Button.IsEnabled.Should().BeFalse();

            h.Configured = true;
            h.State.Refresh();
            Sta.DoEvents();
            control.Button.IsEnabled.Should().BeTrue();
        });
    }

    [Fact]
    public void UserReturned_TurnsAwayOff_OnlyWhenOptedIn_AndAfterGracePeriod()
    {
        var h = new Harness();
        h.State.Set(true);

        h.Now += TimeSpan.FromMinutes(5);
        h.State.UserReturned();
        h.State.IsAway.Should().BeTrue("auto-off is off by default");

        h.Settings.TeamsAwayAutoOff = true;
        h.State.Set(false);
        h.State.Set(true);
        h.Now += TimeSpan.FromSeconds(1);
        h.State.UserReturned();
        h.State.IsAway.Should().BeTrue("input right after turning it on is not coming back");

        h.Now += TeamsAwayState.ReturnGracePeriod;
        h.State.UserReturned();
        h.State.IsAway.Should().BeFalse();
        h.Settings.TeamsAway.Should().BeFalse();
    }

    [Fact]
    public void MainWindow_HostsTheAwayToggle()
    {
        var field = typeof(MainWindow).GetField("TeamsAwayToggleControl", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        field.Should().NotBeNull("the Away pill must be in the main window's title bar");
        field!.FieldType.Should().Be(typeof(TeamsAwayToggle));
    }

    [Fact]
    public void StatusLabel_ShowsAway()
    {
        MainViewModel.TeamsLabel(0, away: true).Should().Be("Teams ⇄ away");
        MainViewModel.TeamsLabel(2, away: true).Should().Be("Teams ⇄ away (2 waiting)");
        MainViewModel.TeamsLabel(0).Should().Be("Teams ⇄");
    }
}
