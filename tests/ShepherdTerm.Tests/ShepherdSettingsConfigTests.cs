using System.Text.Json;
using ShepherdTerm.Core.Config;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// SettingsService.Load/Save/Reset are hard-wired to %LOCALAPPDATA%\ShepherdTerm\settings.json (static readonly,
/// cannot be redirected), so they are NOT called. Load() is exactly
/// "Deserialize(json, JsonOptions) ?? new(), catch => new()", which is mirrored here with the service's
/// own JsonOptions to test how settings files of various shapes are interpreted.
/// </summary>
public class ShepherdSettingsConfigTests
{
    private static JsonSerializerOptions Options =>
        Priv.GetStaticField<JsonSerializerOptions>(typeof(SettingsService), "JsonOptions");

    /// <summary>Mirror of SettingsService.Load() for a given file content.</summary>
    private static ShepherdSettings LoadLike(string json)
    {
        try { return JsonSerializer.Deserialize<ShepherdSettings>(json, Options) ?? new ShepherdSettings(); }
        catch { return new ShepherdSettings(); }
    }

    [Fact]
    public void Defaults_Appearance()
    {
        var s = new ShepherdSettings();
        s.FontFamily.Should().Be("Cascadia Code");
        s.FontSize.Should().Be(14);
        s.ThemeName.Should().Be("Default Dark");
        s.Opacity.Should().Be(1.0);
        s.CursorStyle.Should().Be("bar");
        s.CursorBlink.Should().BeTrue();
        s.LineHeight.Should().Be(1.0);
        s.UseCustomTerminalColors.Should().BeFalse();
    }

    [Fact]
    public void Defaults_TerminalAndBehavior()
    {
        var s = new ShepherdSettings();
        s.ScrollbackLines.Should().Be(10_000);
        s.BracketedPaste.Should().BeTrue();
        s.RestoreSessionOnStartup.Should().BeTrue();
        s.AutoSaveIntervalSeconds.Should().BeGreaterThan(0);
        s.CommandLogRetentionDays.Should().Be(90);
        s.TranscriptRetentionDays.Should().Be(90);
        s.WordSeparators.Should().Contain(" ").And.Contain("\t");
        s.ShellProfiles.Should().BeEmpty();
        s.KeyBindings.Should().BeEmpty();
        s.Agent.Should().NotBeNull();
    }

    [Fact]
    public void Defaults_Agent()
    {
        var a = new ShepherdSettings().Agent;
        a.Enabled.Should().BeFalse();
        a.ActiveProvider.Should().Be("openai");
        a.OpenAi.ApiKeySecretName.Should().Be("agent.openai.apiKey");
        a.Anthropic.ApiKeySecretName.Should().Be("agent.anthropic.apiKey");
        a.CompactThresholdPercent.Should().BeInRange(1, 100);
        a.KeepRecentMessagesOnCompaction.Should().BeLessThan(a.MaxContextMessages);
    }

    [Fact]
    public void Defaults_CollectionsAreNotShared()
    {
        var a = new ShepherdSettings();
        var b = new ShepherdSettings();
        a.KeyBindings["x"] = "y";
        a.RecentDirectories.Add("c:\\");
        b.KeyBindings.Should().BeEmpty();
        b.RecentDirectories.Should().BeEmpty();
    }

    [Fact]
    public void ShellProfile_Defaults()
    {
        var p = new ShellProfile();
        p.Id.Should().NotBeNullOrEmpty();
        p.Name.Should().Be("Default");
        p.IsDefault.Should().BeFalse();
        p.ThemeOverride.Should().BeNull();
    }

    [Fact]
    public void Json_RoundTrip_PreservesEverything()
    {
        var s = new ShepherdSettings
        {
            FontFamily = "JetBrains Mono",
            FontSize = 17,
            Opacity = 0.85,
            ThemeName = "Nord",
            WordSeparators = " \t\"'`",
            KeyBindings = { ["Ctrl+K"] = "clear" },
            ShellProfiles = { new ShellProfile { Name = "pwsh", Environment = { ["A"] = "1" }, IsDefault = true } },
            Agent = { Enabled = true, McpServers = { new AgentMcpServerConfig { Name = "fs" } } },
        };
        var json = JsonSerializer.Serialize(s, Options);
        var back = JsonSerializer.Deserialize<ShepherdSettings>(json, Options)!;
        back.Should().BeEquivalentTo(s);
    }

    [Fact]
    public void PaneHeaderColors_DefaultEmpty_MeansThemeLook()
    {
        var s = new ShepherdSettings();
        s.PaneHeaderBackground.Should().BeEmpty();
        s.PaneHeaderForeground.Should().BeEmpty();
        // An older settings.json without the keys keeps today's header.
        LoadLike("{\"fontSize\": 13}").PaneHeaderBackground.Should().BeEmpty();
    }

    [Fact]
    public void PaneHeaderColors_RoundTripJson()
    {
        var s = new ShepherdSettings { PaneHeaderBackground = "#FF1E3A8A", PaneHeaderForeground = "#FFFDE68A" };
        var json = JsonSerializer.Serialize(s, Options);
        json.Should().Contain("\"paneHeaderBackground\": \"#FF1E3A8A\"").And.Contain("\"paneHeaderForeground\": \"#FFFDE68A\"");

        var back = JsonSerializer.Deserialize<ShepherdSettings>(json, Options)!;
        back.PaneHeaderBackground.Should().Be("#FF1E3A8A");
        back.PaneHeaderForeground.Should().Be("#FFFDE68A");
    }

    [Fact]
    public void Json_UsesCamelCaseAndIsIndented()
    {
        var json = JsonSerializer.Serialize(new ShepherdSettings(), Options);
        json.Should().Contain("\"fontFamily\"").And.Contain("\"scrollbackLines\"").And.Contain("\n");
        json.Should().NotContain("\"FontFamily\"");
    }

    [Fact]
    public void Load_PartialJson_KeepsDefaultsForMissing()
    {
        var s = LoadLike("{\"fontSize\": 20, \"agent\": {\"enabled\": true}}");
        s.FontSize.Should().Be(20);
        s.FontFamily.Should().Be("Cascadia Code");
        s.Agent.Enabled.Should().BeTrue();
        s.Agent.OpenAi.Model.Should().Be("gpt-4o-mini");
    }

    [Fact]
    public void Load_UnknownKeys_Ignored()
    {
        LoadLike("{\"fontSize\": 20, \"removedSetting\": {\"x\": [1,2]}}").FontSize.Should().Be(20);
    }

    [Fact]
    public void Load_SettingsFromBeforeTheTeamsRemoval_StillLoad()
    {
        // The Microsoft Teams integration was removed in 1.2.0 (kept on branch teams-experimental).
        // A settings.json written by 1.1.x still carries its keys: they must be ignored, not reset
        // the other settings, and not be written back.
        const string json = """
            {
              "fontSize": 17,
              "themeName": "Nord",
              "attentionFromNotifications": false,
              "attentionFromTeamsQuestions": true,
              "teamsNotificationsEnabled": true,
              "showExperimentalFeatures": true,
              "teamsOnlyWhenInactive": true,
              "teamsQuestionIdleSeconds": 60,
              "teamsFollowUpSeconds": 8,
              "teamsOnlyAgentNotifications": false,
              "teamsMinIntervalSeconds": 10,
              "teamsIncludeWorkingDirectory": true,
              "teamsAway": true,
              "teamsAwayAutoOff": false,
              "teamsTwoWayReplies": true,
              "teamsAnswersFolder": "C:\\Users\\Public\\OneDrive\\cmux\\answers",
              "teamsQuestionLifetimeHours": 24,
              "teamsMessageCardEnabled": true,
              "teamsRecipient": "someone@example.invalid"
            }
            """;

        var s = SettingsService.Deserialize(json, out var recovered);

        recovered.Should().BeFalse();
        s.FontSize.Should().Be(17);
        s.ThemeName.Should().Be("Nord");
        s.AttentionFromNotifications.Should().BeFalse();
        JsonSerializer.Serialize(s, Options).Should().NotContainEquivalentOf("teams").And.NotContainEquivalentOf("experimental");
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    public void Load_Corrupt_ReturnsDefaults(string json)
    {
        LoadLike(json).Should().BeEquivalentTo(new ShepherdSettings(), o => o.Excluding(x => x.ShellProfiles));
    }

    [Fact]
    public void Load_JsonNull_ReturnsDefaults()
    {
        LoadLike("null").FontSize.Should().Be(14);
    }

    [Fact]
    public void Load_ExplicitNullCollection_BecomesNull()
    {
        // Characterization: "keyBindings": null overrides the default empty dictionary with null.
        LoadLike("{\"keyBindings\": null}").KeyBindings.Should().BeNull();
    }

    [Fact]
    public void Load_NumberWrittenAsString_DoesNotDiscardAllSettings()
    {
        // Fixed: JsonOptions previously lacked NumberHandling.AllowReadingFromString; a single "fontSize": "16" makes Load()
        // throw and silently reset EVERY setting (theme, profiles, keybindings, API config) to defaults.
        var s = LoadLike("{\"themeName\": \"Nord\", \"fontSize\": \"16\"}");
        s.ThemeName.Should().Be("Nord");
    }

    [Fact]
    public void Load_TrailingCommaOrComment_DoesNotDiscardAllSettings()
    {
        // Fixed: hand-edited settings.json previously with a trailing comma or // comment resets ALL settings to defaults
        // (JsonOptions has no AllowTrailingCommas / ReadCommentHandling.Skip).
        var s = LoadLike("{\n  // my theme\n  \"themeName\": \"Nord\",\n}");
        s.ThemeName.Should().Be("Nord");
    }

    [Fact]
    public void Load_PascalCaseKeys_AreIgnored()
    {
        // Characterization: property matching is case-sensitive camelCase.
        LoadLike("{\"FontSize\": 30}").FontSize.Should().Be(14);
    }

    [Fact]
    public void Deserialize_SingleBadProperty_FallsBackToDefaultOnly()
    {
        var s = SettingsService.Deserialize("{\"themeName\": \"Nord\", \"fontSize\": \"huge\", \"cursorBlink\": false}", out var recovered);
        recovered.Should().BeTrue();
        s.ThemeName.Should().Be("Nord");
        s.CursorBlink.Should().BeFalse();
        s.FontSize.Should().Be(14);
    }

    [Fact]
    public void Deserialize_BadNestedProperty_KeepsSiblings()
    {
        var s = SettingsService.Deserialize("{\"fontSize\": 18, \"agent\": {\"enabled\": true, \"bashTimeoutSeconds\": [1]}}", out var recovered);
        recovered.Should().BeTrue();
        s.FontSize.Should().Be(18);
        s.Agent.Enabled.Should().BeTrue();
    }

    [Fact]
    public void Deserialize_ValidJson_NotRecovered()
    {
        var s = SettingsService.Deserialize("{\"fontSize\": 16, // c\n}", out var recovered);
        recovered.Should().BeFalse();
        s.FontSize.Should().Be(16);
    }

    [Fact]
    public void Deserialize_Garbage_ReturnsDefaults()
    {
        var s = SettingsService.Deserialize("{ not json", out var recovered);
        recovered.Should().BeTrue();
        s.FontSize.Should().Be(14);
    }
}
