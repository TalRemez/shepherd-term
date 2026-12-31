using FluentAssertions;
using ShepherdTerm.Avalonia.Platform;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>macOS notification and Dock decisions (pure; the Objective-C calls only run on a Mac).</summary>
public class MacPlatformTests
{
    [Theory]
    [InlineData("com.talremez.shepherdterm", true, MacNotificationAuthorization.Pending, false, MacNotifier.Native)]
    [InlineData("com.talremez.shepherdterm", true, MacNotificationAuthorization.Granted, false, MacNotifier.Native)]
    [InlineData(null, true, MacNotificationAuthorization.Granted, false, MacNotifier.OsaScript)]       // dotnet run / unbundled
    [InlineData("", true, MacNotificationAuthorization.Pending, false, MacNotifier.OsaScript)]
    [InlineData("com.talremez.shepherdterm", false, MacNotificationAuthorization.Pending, false, MacNotifier.OsaScript)]
    [InlineData("com.talremez.shepherdterm", true, MacNotificationAuthorization.Failed, false, MacNotifier.OsaScript)]
    [InlineData("com.talremez.shepherdterm", true, MacNotificationAuthorization.Granted, true, MacNotifier.OsaScript)]   // a native call failed
    [InlineData("com.talremez.shepherdterm", true, MacNotificationAuthorization.Denied, false, MacNotifier.None)]      // the user said no
    public void Notifier_NativeOnlyFromABundle_FallsBackOnFailure_RespectsDenial(
        string? bundleId, bool framework, MacNotificationAuthorization authorization, bool failed, MacNotifier expected) =>
        MacNotificationPolicy.Choose(bundleId, framework, authorization, failed).Should().Be(expected);

    [Theory]
    [InlineData(true, false, MacNotificationAuthorization.Granted)]
    [InlineData(false, false, MacNotificationAuthorization.Denied)]
    [InlineData(false, true, MacNotificationAuthorization.Failed)]
    public void Authorization_FromTheCompletionHandler(bool granted, bool error, MacNotificationAuthorization expected) =>
        MacNotificationPolicy.FromCompletion(granted, error).Should().Be(expected);

    [Theory]
    [InlineData(0, null)]
    [InlineData(-1, null)]
    [InlineData(3, "3")]
    [InlineData(99, "99")]
    [InlineData(250, "99+")]
    public void DockBadge_ClearsAtZero(int count, string? expected) =>
        PlatformIntegration.BadgeLabel(count).Should().Be(expected);

    [Theory]
    [InlineData(ShepherdTerm.Core.Platform.OsKind.MacOS, "https://example.com/a?b=1", "/usr/bin/open", new[] { "https://example.com/a?b=1" })]
    [InlineData(ShepherdTerm.Core.Platform.OsKind.Linux, "https://example.com/", "xdg-open", new[] { "https://example.com/" })]
    [InlineData(ShepherdTerm.Core.Platform.OsKind.MacOS, "file:///Users/me/notes%20today.txt", "/usr/bin/open", new[] { "/Users/me/notes today.txt" })]
    [InlineData(ShepherdTerm.Core.Platform.OsKind.MacOS, "file:///Users/me/run.command", "/usr/bin/open", new[] { "-R", "/Users/me/run.command" })]
    [InlineData(ShepherdTerm.Core.Platform.OsKind.Linux, "file:///home/me/install.sh", "xdg-open", new[] { "/home/me" })]
    public void Urls_OpenWithTheSystemOpener_ScriptsAreRevealedNotRun(ShepherdTerm.Core.Platform.OsKind os, string url, string program, string[] args)
    {
        var psi = ShepherdTerm.Avalonia.Terminal.SystemUrlOpener.StartInfo(url, os);
        psi.FileName.Should().Be(program);
        psi.UseShellExecute.Should().BeFalse();
        psi.ArgumentList.Should().Equal(args);
    }

    [Fact]
    public void MacUserNotifications_OffMac_UsesTheScriptPathAndNeverTouchesObjectiveC() =>
        (OperatingSystem.IsMacOS() || MacUserNotifications.Current == MacNotifier.OsaScript).Should().BeTrue();
}
