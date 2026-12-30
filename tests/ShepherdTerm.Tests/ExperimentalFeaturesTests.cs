using System.Text.Json;
using ShepherdTerm.Core.Config;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

public class ExperimentalFeaturesTests
{
    [Fact]
    public void Defaults_HideExperimental_AndTeamsIsOff()
    {
        var s = new ShepherdSettings();
        s.ShowExperimentalFeatures.Should().BeFalse();
        s.TeamsNotificationsEnabled.Should().BeFalse();
        s.ExperimentalVisible.Should().BeFalse();
    }

    [Fact]
    public void ExistingTeamsUser_KeepsSeeingTeams_WithoutTheSwitch()
    {
        var s = new ShepherdSettings { TeamsNotificationsEnabled = true };
        s.ExperimentalVisible.Should().BeTrue();
    }

    [Fact]
    public void Switch_ShowsExperimental()
    {
        new ShepherdSettings { ShowExperimentalFeatures = true }.ExperimentalVisible.Should().BeTrue();
    }

    [Fact]
    public void OldSettingsFile_WithoutKey_DefaultsToHidden()
    {
        var s = JsonSerializer.Deserialize<ShepherdSettings>("{\"fontSize\": 15}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        s.ShowExperimentalFeatures.Should().BeFalse();
    }

    [Fact]
    public void ExperimentalVisible_IsNotPersisted()
    {
        var json = JsonSerializer.Serialize(new ShepherdSettings { ShowExperimentalFeatures = true });
        json.Should().NotContain("ExperimentalVisible");
    }
}
