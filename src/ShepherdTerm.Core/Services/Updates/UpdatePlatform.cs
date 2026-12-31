using System.Runtime.InteropServices;
using ShepherdTerm.Core.Platform;

namespace ShepherdTerm.Core.Services.Updates;

/// <summary>
/// Which release asset belongs to this computer. Release assets are named
/// <c>ShepherdTerm-&lt;version&gt;-&lt;rid&gt;&lt;extension&gt;</c>, each with a <c>.sha256</c> next to it:
/// <list type="bullet">
/// <item><c>win-x64</c>: <c>.zip</c> (the only asset the in-app updater installs; <see cref="ReleaseInfo.ZipAsset"/>)</item>
/// <item><c>osx-arm64</c>, <c>osx-x64</c>: <c>.dmg</c> and <c>.zip</c> (scripts/package-macos.sh)</item>
/// <item><c>linux-x64</c>: <c>.tar.gz</c> (scripts/package-linux.sh)</item>
/// </list>
/// Off Windows the asset is only ever linked (opened in the browser), never downloaded by the app.
/// </summary>
public static class UpdatePlatform
{
    public const string WindowsX64 = "win-x64";
    public const string MacArm64 = "osx-arm64";
    public const string MacX64 = "osx-x64";
    public const string LinuxX64 = "linux-x64";

    /// <summary>The RID of this computer's release assets, or null when no release is built for it.</summary>
    public static string? CurrentRid { get; } = RidFor(HostOs.Current, RuntimeInformation.OSArchitecture);

    /// <summary>
    /// The release RID for an OS and (OS, not process) architecture: an x64 build running under
    /// Rosetta is still offered the Apple silicon download. Windows on Arm runs the x64 build.
    /// </summary>
    public static string? RidFor(OsKind os, Architecture architecture) => (os, architecture) switch
    {
        (OsKind.Windows, Architecture.X64 or Architecture.Arm64) => WindowsX64,
        (OsKind.MacOS, Architecture.Arm64) => MacArm64,
        (OsKind.MacOS, Architecture.X64) => MacX64,
        (OsKind.Linux, Architecture.X64) => LinuxX64,
        _ => null,
    };

    /// <summary>The package extensions published for <paramref name="rid"/>, preferred first.</summary>
    public static IReadOnlyList<string> PackageExtensions(string? rid) => rid switch
    {
        WindowsX64 => [".zip"],
        MacArm64 or MacX64 => [".dmg", ".zip"],
        LinuxX64 => [".tar.gz"],
        _ => [],
    };

    /// <summary>The asset name for a version, RID and extension (what the packaging scripts write).</summary>
    public static string AssetName(SemVersion version, string rid, string extension) =>
        $"ShepherdTerm-{version}-{rid}{extension}";

    /// <summary>The preferred package of <paramref name="release"/> for <paramref name="rid"/> (dmg before zip on macOS), or null.</summary>
    public static ReleaseAsset? PackageFor(ReleaseInfo release, string? rid)
    {
        foreach (var extension in PackageExtensions(rid))
        {
            if (release.AssetFor(rid!, extension) is { } asset)
                return asset;
        }
        return null;
    }

    /// <summary>The URL as an https link on github.com (release pages and asset downloads), else null.</summary>
    public static Uri? GitHubLink(string? url) =>
        url != null && ReleaseInfo.IsHttpsUrl(url, "github.com") ? new Uri(url) : null;
}
