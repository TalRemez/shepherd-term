using ShepherdTerm.Core.Config;
using ShepherdTerm.TestSupport;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>
/// Guard: the UI test run never uses the user's real data folder (a UI test run once appended
/// <c>[TerminalSession:ui-test] First DaemonWrite</c> to the real <c>daemon-debug.log</c>).
/// <see cref="TestDataHome"/> moves the default home to a temp folder before any test runs.
/// </summary>
public class TestDataHomeTests
{
    [Fact]
    public void TestRun_DataHome_IsATempFolder_NeverTheUsersFolder()
    {
        ShepherdPaths.Home.Should().Be(TestDataHome.Path);
        TestDataHome.IsSameOrUnder(ShepherdPaths.Home, ShepherdInstance.DefaultHome).Should().BeFalse();
        TestDataHome.IsSameOrUnder(ShepherdPaths.Home, ShepherdInstance.LegacyDefaultHome).Should().BeFalse();
        ShepherdInstance.Current.LegacyHome.Should().BeNull();
        TestDataHome.IsSameOrUnder(SettingsService.DefaultPath, TestDataHome.Path).Should().BeTrue();
    }
}
