using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using FluentAssertions;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Core.Services.Updates;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>The "Shepherd Term X.Y.Z is available" banner: text, buttons and their events (no network, no install).</summary>
public class UpdateBannerTests
{
    private static ReleaseInfo Release(string tag, string? url = null) => ReleaseInfo.Parse(
        $$"""{ "tag_name": "{{tag}}", "html_url": "{{url ?? $"https://github.com/TalRemez/shepherd-term/releases/tag/{tag}"}}", "assets": [] }""")!;

    private static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public void ShowRelease_OffersUpdateNotesAndSkip()
    {
        var banner = new UpdateBanner();
        banner.ShowRelease(Release("v1.2.3"));
        var window = new Window { Width = 800, Height = 200, Content = banner };
        window.Show();

        banner.MessageText.Should().StartWith("Shepherd Term 1.2.3 is available");
        banner.UpdateButton.IsVisible.Should().BeTrue();
        ((string)banner.UpdateButton.Content!).Should().Be("Update");
        ((string)banner.NotesButton.Content!).Should().Be("Release notes");
        ((string)banner.SkipButton.Content!).Should().Be("Skip this version");
        AutomationProperties.GetName(banner.CloseButton).Should().Be("Dismiss");
        banner.Bounds.Width.Should().BeGreaterThan(0);
        window.Close();
    }

    [AvaloniaFact]
    public void WithoutInstall_OnlyTheReleasePageAndSkip()
    {
        var banner = new UpdateBanner();
        banner.ShowRelease(Release("v1.2.3"), canInstall: false);

        banner.CanInstall.Should().BeFalse();
        banner.UpdateButton.IsVisible.Should().BeFalse("macOS/Linux never download or install");
        ((string)banner.NotesButton.Content!).Should().Be("Open release page");
        banner.SkipButton.IsVisible.Should().BeTrue();
        banner.MessageText.Should().Contain("1.2.3 is available").And.NotContain("Update,");
    }

    [AvaloniaFact]
    public void Buttons_RaiseTheirEvents()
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
    }

    [AvaloniaFact]
    public void Busy_DisablesUpdateAndSkip_ErrorReenablesThem()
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
    }

    [Fact]
    public void Install_OnlyOnWindows_FromAnInstalledFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sterm-update-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            UpdateHub.CanInstallIn(dir, isWindows: true).Should().BeFalse("no installed Shepherd Term in the folder");
            File.WriteAllText(Path.Combine(dir, UpdaterScriptBuilder.AppExe), "");
            UpdateHub.CanInstallIn(dir, isWindows: true).Should().BeTrue();
            UpdateHub.CanInstallIn(dir, isWindows: false).Should().BeFalse("macOS/Linux: release page only");
            UpdateHub.CanInstallIn(@"C:\src\shepherd-term\src\ShepherdTerm.Avalonia\bin\Debug\net10.0", isWindows: true)
                .Should().BeFalse("a build folder is never overwritten");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ReleasePage_IsOnlyAnHttpsLink()
    {
        UpdateHub.ReleasePage(Release("v1.2.3"))!.Host.Should().Be("github.com");
        UpdateHub.ReleasePage(Release("v1.2.3", "file:///etc/passwd")).Should().BeNull();
        UpdateHub.ReleasePage(Release("v1.2.3", "http://example.com/x")).Should().BeNull();
        UpdateHub.ReleasePage(null).Should().BeNull();
    }
}
