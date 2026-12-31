using System.Net;
using System.Runtime.InteropServices;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Platform;
using ShepherdTerm.Core.Services.Updates;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// The per-platform release asset contract (ShepherdTerm-&lt;version&gt;-&lt;rid&gt;&lt;ext&gt; + .sha256):
/// Windows keeps its zip, macOS gets dmg/zip per architecture, Linux a tarball. No network.
/// </summary>
public class UpdatePlatformAssetTests
{
    private const string Base = "https://github.com/TalRemez/shepherd-term/releases/download/v1.2.0/";

    private static string MultiPlatformJson(params string[] names)
    {
        var assets = string.Join(",", names.Select(n => $$"""{ "name": "{{n}}", "size": 10, "browser_download_url": "{{Base}}{{n}}" }"""));
        return $$"""
            { "tag_name": "v1.2.0", "html_url": "https://github.com/TalRemez/shepherd-term/releases/tag/v1.2.0", "assets": [ {{assets}} ] }
            """;
    }

    private static readonly string[] AllAssets =
    [
        "ShepherdTerm-1.2.0-win-x64.zip", "ShepherdTerm-1.2.0-win-x64.zip.sha256",
        "ShepherdTerm-1.2.0-osx-arm64.zip", "ShepherdTerm-1.2.0-osx-arm64.zip.sha256",
        "ShepherdTerm-1.2.0-osx-arm64.dmg", "ShepherdTerm-1.2.0-osx-arm64.dmg.sha256",
        "ShepherdTerm-1.2.0-osx-x64.zip", "ShepherdTerm-1.2.0-osx-x64.zip.sha256",
        "ShepherdTerm-1.2.0-osx-x64.dmg", "ShepherdTerm-1.2.0-osx-x64.dmg.sha256",
        "ShepherdTerm-1.2.0-linux-x64.tar.gz", "ShepherdTerm-1.2.0-linux-x64.tar.gz.sha256",
    ];

    private static ReleaseInfo Release(params string[] names) => ReleaseInfo.Parse(MultiPlatformJson(names))!;

    [Fact]
    public async Task CheckedRelease_FromTheFakeApi_OffersEachPlatformItsAsset()
    {
        var handler = new UpdateServiceTests.FakeHandler().Enqueue(HttpStatusCode.OK, MultiPlatformJson(AllAssets));
        var service = new UpdateService(new HttpClient(handler), SemVersion.Parse("1.1.0")!, () => new ShepherdSettings()) { IsSupported = true };

        var result = await service.CheckAsync(manual: true);

        result.Status.Should().Be(UpdateCheckStatus.UpdateAvailable);
        var release = result.Release!;
        UpdatePlatform.PackageFor(release, "win-x64")!.Name.Should().Be("ShepherdTerm-1.2.0-win-x64.zip");
        UpdatePlatform.PackageFor(release, "osx-arm64")!.Name.Should().Be("ShepherdTerm-1.2.0-osx-arm64.dmg");
        UpdatePlatform.PackageFor(release, "osx-x64")!.Name.Should().Be("ShepherdTerm-1.2.0-osx-x64.dmg");
        UpdatePlatform.PackageFor(release, "linux-x64")!.Name.Should().Be("ShepherdTerm-1.2.0-linux-x64.tar.gz");
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public void WindowsZip_IsUnchanged_AmongTheOtherPlatformsAssets()
    {
        var release = Release(AllAssets);

        release.ZipAsset!.Name.Should().Be("ShepherdTerm-1.2.0-win-x64.zip");
        release.ChecksumAsset!.Name.Should().Be("ShepherdTerm-1.2.0-win-x64.zip.sha256");
        release.AssetFor("win-x64", ".zip").Should().Be(release.ZipAsset);
        release.ChecksumFor(release.ZipAsset).Should().Be(release.ChecksumAsset);
    }

    [Fact]
    public void WindowsZip_IsNotPickedFromMacOrLinuxAssets()
    {
        var release = Release("ShepherdTerm-1.2.0-osx-arm64.zip", "ShepherdTerm-1.2.0-osx-arm64.zip.sha256", "ShepherdTerm-1.2.0-linux-x64.tar.gz");

        release.ZipAsset.Should().BeNull("the Windows updater only installs the win-x64 zip");
        release.ChecksumAsset.Should().BeNull();
        UpdatePlatform.PackageFor(release, "win-x64").Should().BeNull();
    }

    [Theory]
    [InlineData("osx-arm64", ".dmg", "ShepherdTerm-1.2.0-osx-arm64.dmg")]
    [InlineData("osx-arm64", ".zip", "ShepherdTerm-1.2.0-osx-arm64.zip")]
    [InlineData("osx-x64", ".dmg", "ShepherdTerm-1.2.0-osx-x64.dmg")]
    [InlineData("osx-x64", ".zip", "ShepherdTerm-1.2.0-osx-x64.zip")]
    [InlineData("OSX-ARM64", ".DMG", "ShepherdTerm-1.2.0-osx-arm64.dmg")]
    [InlineData("linux-x64", ".tar.gz", "ShepherdTerm-1.2.0-linux-x64.tar.gz")]
    public void AssetFor_PicksTheArchitecturesPackage_AndItsChecksum(string rid, string extension, string expected)
    {
        var release = Release(AllAssets);

        var asset = release.AssetFor(rid, extension)!;
        asset.Name.Should().Be(expected);
        asset.DownloadUrl.Should().Be(Base + expected);
        release.ChecksumFor(asset)!.Name.Should().Be(expected + ".sha256");
    }

    [Fact]
    public void MacArm64_DoesNotFallBackToTheIntelBuild()
    {
        var release = Release("ShepherdTerm-1.2.0-osx-x64.dmg", "ShepherdTerm-1.2.0-osx-x64.dmg.sha256");

        release.AssetFor("osx-arm64", ".dmg").Should().BeNull();
        UpdatePlatform.PackageFor(release, "osx-arm64").Should().BeNull();
        UpdatePlatform.PackageFor(release, "osx-x64")!.Name.Should().Be("ShepherdTerm-1.2.0-osx-x64.dmg");
    }

    [Fact]
    public void Mac_FallsBackToTheZip_WhenThereIsNoDmg()
    {
        var release = Release("ShepherdTerm-1.2.0-osx-arm64.zip", "ShepherdTerm-1.2.0-osx-arm64.zip.sha256");

        UpdatePlatform.PackageFor(release, "osx-arm64")!.Name.Should().Be("ShepherdTerm-1.2.0-osx-arm64.zip");
    }

    [Fact]
    public void MissingAssetsOrChecksums_AreNull()
    {
        var release = Release("ShepherdTerm-1.2.0-osx-arm64.dmg", "other-1.2.0-linux-x64.tar.gz", "ShepherdTerm-linux-x64.tar.gz");

        release.ChecksumFor(release.AssetFor("osx-arm64", ".dmg")).Should().BeNull("no .sha256 published");
        release.ChecksumFor(null).Should().BeNull();
        release.AssetFor("linux-x64", ".tar.gz").Should().BeNull("not a ShepherdTerm-<version>- asset");
        release.AssetFor("osx-arm64", ".dmg.sha256").Should().BeNull();
        release.AssetFor("", ".dmg").Should().BeNull();
        release.AssetFor("osx-arm64", "dmg").Should().BeNull("the extension includes the dot");
        UpdatePlatform.PackageFor(release, null).Should().BeNull();
        UpdatePlatform.PackageFor(release, "linux-arm64").Should().BeNull();
        Release().AssetFor("osx-arm64", ".dmg").Should().BeNull();
    }

    [Theory]
    [InlineData(OsKind.Windows, Architecture.X64, "win-x64")]
    [InlineData(OsKind.Windows, Architecture.Arm64, "win-x64")]
    [InlineData(OsKind.MacOS, Architecture.Arm64, "osx-arm64")]
    [InlineData(OsKind.MacOS, Architecture.X64, "osx-x64")]
    [InlineData(OsKind.Linux, Architecture.X64, "linux-x64")]
    [InlineData(OsKind.Linux, Architecture.Arm64, null)]
    [InlineData(OsKind.Windows, Architecture.X86, null)]
    public void RidFor_MapsOsAndArchitecture(OsKind os, Architecture arch, string? expected)
    {
        UpdatePlatform.RidFor(os, arch).Should().Be(expected);
    }

    [Fact]
    public void CurrentRid_MatchesThisMachine()
    {
        UpdatePlatform.CurrentRid.Should().Be(UpdatePlatform.RidFor(HostOs.Current, RuntimeInformation.OSArchitecture));
        if (OperatingSystem.IsWindows())
            UpdatePlatform.CurrentRid.Should().Be("win-x64");
    }

    [Fact]
    public void AssetName_IsWhatThePackagingScriptsWrite()
    {
        UpdatePlatform.AssetName(SemVersion.Parse("1.2.0")!, "osx-arm64", ".dmg").Should().Be("ShepherdTerm-1.2.0-osx-arm64.dmg");
        UpdatePlatform.AssetName(SemVersion.Parse("v2.0.0-beta.1")!, "linux-x64", ".tar.gz").Should().Be("ShepherdTerm-2.0.0-beta.1-linux-x64.tar.gz");
    }

    [Theory]
    [InlineData("https://github.com/TalRemez/shepherd-term/releases/download/v1.2.0/x.dmg", true)]
    [InlineData("https://GitHub.com/TalRemez/shepherd-term/releases/tag/v1.2.0", true)]
    [InlineData("http://github.com/TalRemez/shepherd-term/releases/tag/v1.2.0", false)]
    [InlineData("https://evil.example/github.com/x.dmg", false)]
    [InlineData("https://github.com.evil.example/x.dmg", false)]
    [InlineData("file:///Applications/x.app", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void GitHubLink_OnlyHttpsGitHub(string? url, bool ok)
    {
        (UpdatePlatform.GitHubLink(url) != null).Should().Be(ok);
    }
}
