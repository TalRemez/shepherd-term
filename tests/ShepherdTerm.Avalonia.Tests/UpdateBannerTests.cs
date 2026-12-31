using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using FluentAssertions;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Avalonia.Views;
using ShepherdTerm.Core.Platform;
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

    private const string Download = "https://github.com/TalRemez/shepherd-term/releases/download/v1.2.3/";

    // A bare name is published under Download; a full URL is used as is.
    private static string AssetJson(string nameOrUrl)
    {
        var url = nameOrUrl.Contains("://", StringComparison.Ordinal) ? nameOrUrl : Download + nameOrUrl;
        var name = url[(url.LastIndexOf('/') + 1)..];
        return $$"""{ "name": "{{name}}", "browser_download_url": "{{url}}" }""";
    }

    private static ReleaseInfo ReleaseWith(params string[] assets) => ReleaseInfo.Parse(
        $$"""{ "tag_name": "v1.2.3", "html_url": "https://github.com/TalRemez/shepherd-term/releases/tag/v1.2.3", "assets": [ {{string.Join(",", assets.Select(AssetJson))}} ] }""")!;

    private static readonly string[] MacAndLinux =
    [
        "ShepherdTerm-1.2.3-win-x64.zip", "ShepherdTerm-1.2.3-win-x64.zip.sha256",
        "ShepherdTerm-1.2.3-osx-arm64.zip", "ShepherdTerm-1.2.3-osx-arm64.dmg", "ShepherdTerm-1.2.3-osx-arm64.dmg.sha256",
        "ShepherdTerm-1.2.3-osx-x64.zip", "ShepherdTerm-1.2.3-osx-x64.dmg", "ShepherdTerm-1.2.3-osx-x64.dmg.sha256",
        "ShepherdTerm-1.2.3-linux-x64.tar.gz", "ShepherdTerm-1.2.3-linux-x64.tar.gz.sha256",
    ];

    [AvaloniaFact]
    public void OnMac_OffersThisComputersDmg_AsALink_NeverUpdate()
    {
        var release = ReleaseWith(MacAndLinux);
        var banner = new UpdateBanner();
        banner.ShowRelease(release, canInstall: false, UpdateHub.OfferedDownload(release, canInstall: false, "osx-arm64"));
        var events = new List<string>();
        banner.DownloadRequested += () => events.Add("download");

        banner.UpdateButton.IsVisible.Should().BeFalse("macOS never installs in-app");
        banner.DownloadButton.IsVisible.Should().BeTrue();
        ((string)banner.DownloadButton.Content!).Should().Be("Download ShepherdTerm-1.2.3-osx-arm64.dmg");
        AutomationProperties.GetName(banner.DownloadButton).Should().Be("Download ShepherdTerm-1.2.3-osx-arm64.dmg");
        ((string)banner.NotesButton.Content!).Should().Be("Open release page");
        banner.MessageText.Should().Contain("1.2.3 is available").And.Contain("download it");
        UpdateHub.DownloadLink(banner.DownloadAsset)!.AbsoluteUri.Should().Be(Download + "ShepherdTerm-1.2.3-osx-arm64.dmg");

        Click(banner.DownloadButton);
        events.Should().Equal("download");
    }

    [AvaloniaFact]
    public void WhereUpdateInstalls_NoDownloadButton()
    {
        var release = ReleaseWith(MacAndLinux);
        var banner = new UpdateBanner();
        banner.ShowRelease(release, canInstall: true, release.AssetFor("win-x64", ".zip"));

        banner.DownloadButton.IsVisible.Should().BeFalse("Windows keeps the Update flow");
        banner.DownloadAsset.Should().BeNull();
        banner.UpdateButton.IsVisible.Should().BeTrue();
        UpdateHub.OfferedDownload(release, canInstall: true, "win-x64").Should().BeNull();
    }

    [Theory]
    [InlineData("osx-arm64", "ShepherdTerm-1.2.3-osx-arm64.dmg")]
    [InlineData("osx-x64", "ShepherdTerm-1.2.3-osx-x64.dmg")]
    [InlineData("linux-x64", "ShepherdTerm-1.2.3-linux-x64.tar.gz")]
    [InlineData("win-x64", "ShepherdTerm-1.2.3-win-x64.zip")]
    [InlineData("linux-arm64", null)]
    [InlineData(null, null)]
    public void OfferedDownload_IsThisComputersPackage(string? rid, string? expected)
    {
        (UpdateHub.OfferedDownload(ReleaseWith(MacAndLinux), canInstall: false, rid)?.Name).Should().Be(expected);
    }

    [Fact]
    public void OfferedDownload_OnlyGitHubLinks_AndNoneWhenTheReleaseLacksIt()
    {
        UpdateHub.OfferedDownload(ReleaseWith("https://example.com/ShepherdTerm-1.2.3-osx-arm64.dmg"), false, "osx-arm64")
            .Should().BeNull("only github.com downloads are linked");
        UpdateHub.OfferedDownload(ReleaseWith("ShepherdTerm-1.2.3-osx-x64.dmg"), false, "osx-arm64")
            .Should().BeNull("an Apple silicon Mac isn't sent the Intel build");
        UpdateHub.OfferedDownload(ReleaseWith("ShepherdTerm-1.2.3-osx-arm64.zip"), false, "osx-arm64")!.Name
            .Should().Be("ShepherdTerm-1.2.3-osx-arm64.zip", "the zip when there is no dmg");
        UpdateHub.DownloadLink(null).Should().BeNull();
    }

    [Fact]
    public void BrowserStartInfo_IsOpenOrXdgOpen_WithTheUrlAsOneArgument()
    {
        var url = new Uri(Download + "ShepherdTerm-1.2.3-osx-arm64.dmg");

        var mac = UpdateHub.BrowserStartInfo(url, OsKind.MacOS)!;
        mac.FileName.Should().Be("/usr/bin/open");
        mac.UseShellExecute.Should().BeFalse();
        mac.ArgumentList.Should().Equal(url.AbsoluteUri);
        mac.Arguments.Should().BeEmpty();

        var linux = UpdateHub.BrowserStartInfo(url, OsKind.Linux)!;
        linux.FileName.Should().Be("xdg-open");
        linux.ArgumentList.Should().Equal(url.AbsoluteUri);

        UpdateHub.BrowserStartInfo(url, OsKind.Windows).Should().BeNull("Windows uses Avalonia's launcher, as before");
        UpdateHub.BrowserStartInfo(new Uri("https://example.com/x.dmg"), OsKind.MacOS).Should().BeNull();
        UpdateHub.BrowserStartInfo(new Uri("http://github.com/x"), OsKind.MacOS).Should().BeNull();
        UpdateHub.BrowserStartInfo(new Uri("file:///Applications/Calculator.app"), OsKind.MacOS).Should().BeNull();
        UpdateHub.BrowserStartInfo(null, OsKind.Linux).Should().BeNull();
    }

    [Fact]
    public void CheckNowText_NamesThePackageOffWindows()
    {
        var available = new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, ReleaseWith(MacAndLinux));

        SettingsWindow.CheckResultText(available, installsInApp: false, "osx-arm64")
            .Should().Contain("download ShepherdTerm-1.2.3-osx-arm64.dmg");
        SettingsWindow.CheckResultText(available, installsInApp: false, "linux-arm64")
            .Should().Be("Version 1.2.3 is available on the releases page.");
        SettingsWindow.CheckResultText(available, installsInApp: true, "win-x64")
            .Should().Contain("install it from the update notice");
        SettingsWindow.CheckResultText(new UpdateCheckResult(UpdateCheckStatus.UpToDate), false, "osx-arm64")
            .Should().Be("You're up to date.");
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
