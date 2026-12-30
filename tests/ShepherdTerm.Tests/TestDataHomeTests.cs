using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Layouts;
using ShepherdTerm.Core.Services.Resume;
using ShepherdTerm.TestSupport;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Guard: the test run never uses the user's real data folder. <see cref="TestDataHome"/> moves the
/// default home to a temp folder before any test runs; if that ever stops working (the instance was
/// resolved earlier, a path is built by hand), these fail instead of tests quietly writing into
/// <c>%LOCALAPPDATA%\ShepherdTerm</c>.
/// </summary>
public class TestDataHomeTests
{
    [Fact]
    public void TestRun_DataHome_IsATempFolder_NeverTheUsersFolder()
    {
        ShepherdPaths.Home.Should().Be(TestDataHome.Path);
        TestDataHome.IsSameOrUnder(ShepherdPaths.Home, ShepherdInstance.DefaultHome).Should().BeFalse();
        TestDataHome.IsSameOrUnder(ShepherdPaths.Home, ShepherdInstance.LegacyDefaultHome).Should().BeFalse();
        // An explicit home has no cmux folder to migrate from: the user's %LOCALAPPDATA%\cmux is never read.
        ShepherdInstance.Current.LegacyHome.Should().BeNull();
    }

    [Fact]
    public void TestRun_DefaultDataPaths_AllLiveInTheTempHome()
    {
        string[] paths =
        [
            SettingsService.DefaultPath,
            SessionPersistenceService.DefaultStatePath,
            LayoutPresetStore.DefaultDirectory,
            PaneAgentSessionStore.DefaultPath,
            TeamsWebhookUrlResolver.DefaultEnvFilePath,
            TeamsQuestionStore.DefaultPath,
            TeamsAskLog.DefaultPath,
            RestoreLog.DefaultPath,
            AgentTimelineLog.DefaultDirectory,
            ShepherdPaths.Combine("daemon-debug.log"),
        ];

        foreach (var path in paths)
        {
            TestDataHome.IsSameOrUnder(path, TestDataHome.Path).Should().BeTrue(path);
            TestDataHome.IsSameOrUnder(path, ShepherdInstance.DefaultHome).Should().BeFalse(path);
        }
    }
}
