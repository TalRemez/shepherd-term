using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Services.Updates;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>The "Shepherd Term X.Y.Z is available" toast: text, buttons and their events (no network, no install).</summary>
public class UpdateBannerTests
{
    private static ReleaseInfo Release(string tag) => ReleaseInfo.Parse(
        $$"""{ "tag_name": "{{tag}}", "html_url": "https://github.com/TalRemez/shepherd-term/releases/tag/{{tag}}", "assets": [] }""")!;

    private static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    [Fact]
    public void ShowRelease_OffersUpdateNotesAndSkip() => Sta.Run(() =>
    {
        var banner = new UpdateBanner();
        banner.ShowRelease(Release("v1.2.3"));
        banner.Measure(new Size(800, 200));
        banner.Arrange(new Rect(banner.DesiredSize));

        banner.MessageText.Should().StartWith("Shepherd Term 1.2.3 is available");
        ((string)banner.UpdateButton.Content).Should().Be("Update");
        ((string)banner.NotesButton.Content).Should().Be("Release notes");
        ((string)banner.SkipButton.Content).Should().Be("Skip this version");
        AutomationProperties.GetName(banner.CloseButton).Should().Be("Dismiss");
        banner.DesiredSize.Width.Should().BeGreaterThan(0);
    });

    [Fact]
    public void Buttons_RaiseTheirEvents() => Sta.Run(() =>
    {
        var banner = new UpdateBanner();
        banner.ShowRelease(Release("v1.2.3"));
        var events = new List<string>();
        banner.UpdateRequested += () => events.Add("update");
        banner.NotesRequested += () => events.Add("notes");
        banner.SkipRequested += () => events.Add("skip");
        banner.Dismissed += () => events.Add("dismiss");

        Click(banner.UpdateButton);
        Click(banner.NotesButton);
        Click(banner.SkipButton);
        Click(banner.CloseButton);

        events.Should().Equal("update", "notes", "skip", "dismiss");
    });

    [Fact]
    public void Busy_DisablesUpdateAndSkip_ErrorReenablesThem() => Sta.Run(() =>
    {
        var banner = new UpdateBanner();
        banner.ShowRelease(Release("v1.2.3"));

        banner.ShowBusy("Downloading…");
        banner.UpdateButton.IsEnabled.Should().BeFalse();
        banner.SkipButton.IsEnabled.Should().BeFalse();
        banner.NotesButton.IsEnabled.Should().BeTrue();
        banner.DetailText.Should().Be("Downloading…");

        banner.ShowError("SHA-256 mismatch");
        banner.UpdateButton.IsEnabled.Should().BeTrue();
        banner.DetailText.Should().Be("SHA-256 mismatch");
    });
}
