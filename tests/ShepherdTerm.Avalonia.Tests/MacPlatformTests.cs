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

    [Fact]
    public void MacUserNotifications_OffMac_UsesTheScriptPathAndNeverTouchesObjectiveC() =>
        (OperatingSystem.IsMacOS() || MacUserNotifications.Current == MacNotifier.OsaScript).Should().BeTrue();
}
