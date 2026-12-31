using FluentAssertions;
using ShepherdTerm.Core.Config;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>macOS integration logic that runs on every OS (settings, login environment, shell, openers).</summary>
public class MacOSIntegrationTests
{
    [Fact]
    public void OptionAsMeta_IsOnByDefault_AndAnOldSettingsFileKeepsTheDefault()
    {
        new ShepherdSettings().OptionAsMeta.Should().BeTrue();
        SettingsService.Deserialize("{\"fontSize\": 15}", out _).OptionAsMeta.Should().BeTrue();
        SettingsService.Deserialize("{\"optionAsMeta\": false}", out _).OptionAsMeta.Should().BeFalse();
    }
}
