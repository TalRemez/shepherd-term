using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using FluentAssertions;
using ShepherdTerm.Avalonia.Views;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Layouts;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>
/// Settings window: loads and saves <see cref="SettingsService.Current"/> (the test data home, a temp
/// folder), validation, colour-blind cues, and the agent integration cards against temp files only.
/// </summary>
public sealed class SettingsWindowTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sterm-settings-tests-" + Guid.NewGuid().ToString("N"));

    public SettingsWindowTests()
    {
        Directory.CreateDirectory(_dir);
        SettingsService.Reset();
    }

    public void Dispose()
    {
        SettingsService.Reset();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private SettingsWindowOptions Options(bool withSterm = true, bool? macKeyboard = null, Func<Task<bool>>? confirmReset = null) => new()
    {
        ClaudeSettingsPath = Path.Combine(_dir, "claude", "settings.json"),
        CodexConfigPath = Path.Combine(_dir, "codex", "config.toml"),
        LocateStermExe = () => withSterm ? Path.Combine(_dir, "bin", "sterm.exe") : null,
        Fonts = () => ["Cascadia Mono", "Consolas"],
        Presets = new LayoutPresetStore(Path.Combine(_dir, "layouts")),
        UpdatesSupported = true,
        MacKeyboard = macKeyboard,
        ConfirmReset = confirmReset,
    };

    [AvaloniaFact]
    public void Load_ShowsCurrentSettings()
    {
        var s = SettingsService.Current;
        s.FontSize = 17;
        s.CursorStyle = "block";
        s.ScrollLinesPerNotch = 5;
        s.AgentStatusPreset = AgentStatusColors.ColorBlindPreset;

        var window = new SettingsWindow("Appearance", Options());

        window.FontSizeSlider.Value.Should().Be(17);
        window.CursorStyleCombo.SelectedItem.Should().Be("block");
        window.ScrollSpeedCombo.SelectedIndex.Should().Be(4);
        window.WorkingColor.Hex.Should().Be(AgentStatusColors.ColorBlind.Working);
        window.NeedsInputColor.Hex.Should().Be(AgentStatusColors.ColorBlind.NeedsInput);
    }

    [AvaloniaFact]
    public void Save_WritesTheForm_AndKeepsKeysTheWindowDoesNotShow()
    {
        SettingsService.Current.ClaudePreviousNotifChannel = "kept-channel";
        SettingsService.Current.Agent.AgentName = "kept";
        var window = new SettingsWindow("Appearance", Options());

        window.FontSizeSlider.Value = 20;
        window.ScrollSpeedCombo.SelectedIndex = 2;
        window.AutoSaveBox.Text = "45";
        window.Save().Should().BeNull();

        var s = SettingsService.Current;
        s.FontSize.Should().Be(20);
        s.ScrollLinesPerNotch.Should().Be(2);
        s.AutoSaveIntervalSeconds.Should().Be(45);
        s.ClaudePreviousNotifChannel.Should().Be("kept-channel", "the window doesn't show it, so its key stays");
        s.Agent.AgentName.Should().Be("kept");
        var onDisk = SettingsService.ReadFile(SettingsService.DefaultPath);
        onDisk.FontSize.Should().Be(20);
        onDisk.ClaudePreviousNotifChannel.Should().Be("kept-channel");
    }

    [AvaloniaFact]
    public void Save_WithAnInvalidQuickKey_SavesNothing()
    {
        var before = SettingsService.Current.FontSize;
        var window = new SettingsWindow("Appearance", Options());
        window.FontSizeSlider.Value = before + 3;
        window.ClaudeQuickKeysBox.Text = "Bad | \u001b[A";

        var error = window.Save();

        error.Should().Contain("Claude Code");
        SettingsService.Current.FontSize.Should().Be(before);
        window.CurrentSection.Should().Be("Agent");
    }

    [AvaloniaFact]
    public void StatusColorPreviews_CarryTheStatusSymbols()
    {
        var window = new SettingsWindow("Notifications", Options());

        window.WorkingColor.GlyphText.Should().Be("⟳");
        window.IdleColor.GlyphText.Should().Be("•");
        window.NeedsInputColor.GlyphText.Should().Be("!");
    }

    [AvaloniaFact]
    public void ChoosingAPreset_FillsItsColors()
    {
        var window = new SettingsWindow("Notifications", Options());

        window.AgentStatusPresetCombo.SelectedIndex = AgentStatusColors.Presets.ToList().FindIndex(p => p.Name == AgentStatusColors.ColorBlindPreset);
        Dispatcher.UIThread.RunJobs();
        window.Save().Should().BeNull();

        SettingsService.Current.AgentStatusPreset.Should().Be(AgentStatusColors.ColorBlindPreset);
        window.IdleColor.Hex.Should().Be(AgentStatusColors.ColorBlind.Idle);
    }

    [AvaloniaFact]
    public void EditingAStatusColor_SwitchesToCustom_AndSavesTheColor()
    {
        var window = new SettingsWindow("Notifications", Options());
        Dispatcher.UIThread.RunJobs();

        window.WorkingColor.Box.Text = "#123456";
        Dispatcher.UIThread.RunJobs();
        window.Save().Should().BeNull();

        SettingsService.Current.AgentStatusPreset.Should().Be(AgentStatusColors.CustomPreset);
        SettingsService.Current.AgentStatusWorkingColor.Should().Be("#FF123456");
    }

    [AvaloniaFact]
    public void LoadingDoesNotTurnThePresetIntoCustom()
    {
        var window = new SettingsWindow("Notifications", Options());
        Dispatcher.UIThread.RunJobs();

        window.Save().Should().BeNull();

        SettingsService.Current.AgentStatusPreset.Should().Be(AgentStatusColors.DefaultPreset);
    }

    [AvaloniaFact]
    public void HighlightRule_InvalidRegexIsRefused_ValidOneIsSaved()
    {
        var window = new SettingsWindow("Highlighting", Options());

        window.HighlightPatternBox.Text = "(unclosed";
        window.AddOrUpdateHighlightRule().Should().BeFalse();
        window.HighlightErrorText.IsVisible.Should().BeTrue();
        window.HighlightErrorText.Text.Should().StartWith("⚠");

        window.HighlightPatternBox.Text = @"TODO\b";
        window.HighlightColorBox.Text = "#0072B2";
        window.HighlightBoldCheck.IsChecked = true;
        window.AddOrUpdateHighlightRule().Should().BeTrue();
        window.Save().Should().BeNull();

        SettingsService.Current.CustomHighlightRules.Should().ContainSingle(r => r.Pattern == @"TODO\b" && r.Color == "#0072B2" && r.Bold);
    }

    [AvaloniaFact]
    public void ClaudeIntegration_InstallsAndRemovesHooks_InTheGivenFileOnly()
    {
        var options = Options();
        var window = new SettingsWindow("Notifications", options);
        window.ClaudeInstallButton.IsEnabled.Should().BeTrue();

        window.ClaudeInstall();

        var json = File.ReadAllText(options.ClaudeSettingsPath!);
        json.Should().Contain("hook --agent claude").And.Contain("\"async\": true");
        window.ClaudeRemoveButton.IsEnabled.Should().BeTrue();

        window.ClaudeRemove();

        File.ReadAllText(options.ClaudeSettingsPath!).Should().NotContain("hook --agent claude");
    }

    [AvaloniaFact]
    public void CodexIntegration_InstallsTheNotifyLine_InTheGivenFileOnly()
    {
        var options = Options();
        var window = new SettingsWindow("Notifications", options);

        window.CodexInstall();

        File.ReadAllText(options.CodexConfigPath!).Should().Contain("notify").And.Contain("hook");
        window.CodexStatusText.Text.Should().NotBeNullOrEmpty();
    }

    [AvaloniaFact]
    public void Integration_WithoutSterm_CannotInstall()
    {
        var window = new SettingsWindow("Notifications", Options(withSterm: false));

        window.ClaudeInstallButton.IsEnabled.Should().BeFalse();
        window.CodexInstallButton.IsEnabled.Should().BeFalse();
        window.ClaudeExeText.Text.Should().Contain("not found");
    }

    private SettingsWindowOptions OffWindowsOptions(string? rid) => new()
    {
        ClaudeSettingsPath = Path.Combine(_dir, "c.json"),
        CodexConfigPath = Path.Combine(_dir, "c.toml"),
        LocateStermExe = () => null,
        Presets = new LayoutPresetStore(Path.Combine(_dir, "layouts")),
        UpdatesSupported = false,
        UpdateRid = () => rid,
    };

    [AvaloniaFact]
    public void Updates_OnMac_OffersTheCheckAsLinksOnly_AndSavesTheKeys()
    {
        SettingsService.Current.CheckForUpdatesAutomatically = false;
        var window = new SettingsWindow("Behavior", OffWindowsOptions("osx-arm64"));

        window.GetLogicalDescendants().OfType<TextBlock>().Should().Contain(t => t.Text != null && t.Text.Contains("never downloads or installs anything itself"));
        window.UpdateAutoCheck.IsChecked = true;
        window.Save().Should().BeNull();
        SettingsService.Current.CheckForUpdatesAutomatically.Should().BeTrue();
    }

    [AvaloniaFact]
    public void Updates_WithoutAPackageForThisComputer_SaysSo_AndLeavesTheUpdateKeys()
    {
        SettingsService.Current.CheckForUpdatesAutomatically = false;
        var window = new SettingsWindow("Behavior", OffWindowsOptions(null));

        window.GetLogicalDescendants().OfType<TextBlock>().Should().Contain(t => t.Text != null && t.Text.Contains(SettingsWindow.UpdatesUnsupportedText));
        window.Save().Should().BeNull();
        SettingsService.Current.CheckForUpdatesAutomatically.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task ResetToDefaults_AfterConfirming_WritesAndAppliesAtOnce()
    {
        SettingsService.Current.FontSize = 22;
        SettingsService.Current.PaneHeaderBackground = "#FF1E3A8A";
        SettingsService.Save();
        var window = new SettingsWindow("Appearance", Options(confirmReset: () => Task.FromResult(true)));
        int changed = 0;
        void Count() => changed++;
        SettingsService.SettingsChanged += Count;
        try
        {
            (await window.ResetToDefaultsAsync()).Should().BeTrue();
        }
        finally
        {
            SettingsService.SettingsChanged -= Count;
        }

        var defaults = new ShepherdSettings();
        window.FontSizeSlider.Value.Should().Be(defaults.FontSize);
        window.PaneHeaderBackgroundBox.Text.Should().BeEmpty();
        SettingsService.Current.FontSize.Should().Be(defaults.FontSize, "as in WPF, Reset writes without waiting for Save");
        SettingsService.ReadFile(SettingsService.DefaultPath).FontSize.Should().Be(defaults.FontSize);
        changed.Should().Be(1, "open terminals re-apply the defaults");
        window.SettingsWritten.Should().BeTrue("the main window re-applies even if Settings is then cancelled");
    }

    [AvaloniaFact]
    public async Task ResetToDefaults_WhenDeclined_ChangesNothing()
    {
        SettingsService.Current.FontSize = 22;
        var window = new SettingsWindow("Appearance", Options(confirmReset: () => Task.FromResult(false)));

        (await window.ResetToDefaultsAsync()).Should().BeFalse();

        window.FontSizeSlider.Value.Should().Be(22);
        SettingsService.Current.FontSize.Should().Be(22);
        window.SettingsWritten.Should().BeFalse();
    }

    [AvaloniaFact]
    public void DefaultLayoutPreset_ListsThePresets_AndSavesTheChoice()
    {
        var options = Options();
        var window = new SettingsWindow("Behavior", options);
        var names = ((IEnumerable<string>)window.DefaultPresetCombo.ItemsSource!).ToList();
        names.Should().Contain(LayoutPresetStore.Grid2x2);

        window.DefaultPresetCombo.SelectedItem = LayoutPresetStore.Grid2x2;
        window.Save().Should().BeNull();

        SettingsService.Current.DefaultLayoutPreset.Should().Be(LayoutPresetStore.Grid2x2);
    }

    [AvaloniaFact]
    public void EverySection_CanBeShown()
    {
        var window = new SettingsWindow("Appearance", Options());
        foreach (var section in SettingsWindow.Sections)
        {
            window.ShowSection(section);
            window.CurrentSection.Should().Be(section);
        }
    }

    [AvaloniaFact]
    public void OptionAsMeta_DefaultsOn_AndTheMacCardSavesIt()
    {
        SettingsService.Current.OptionAsMeta.Should().BeTrue("features default to on");
        var window = new SettingsWindow("Keyboard", Options(macKeyboard: true, confirmReset: () => Task.FromResult(true)));
        window.OptionAsMetaCheck.IsChecked.Should().BeTrue();
        window.OptionAsMetaCheck.FindLogicalAncestorOfType<SettingsWindow>().Should().BeSameAs(window, "the card is in the window");

        window.OptionAsMetaCheck.IsChecked = false;
        window.Save().Should().BeNull();
        SettingsService.Current.OptionAsMeta.Should().BeFalse();

        window.ResetToDefaultsAsync().GetAwaiter().GetResult().Should().BeTrue("the confirmation answers yes at once");
        window.OptionAsMetaCheck.IsChecked.Should().BeTrue();
    }

    [AvaloniaFact]
    public void OptionAsMeta_CardIsHiddenOffMac_AndSavingKeepsTheValue()
    {
        SettingsService.Current.OptionAsMeta = false;
        var window = new SettingsWindow("Keyboard", Options(macKeyboard: false));
        window.OptionAsMetaCheck.FindLogicalAncestorOfType<SettingsWindow>().Should().BeNull();
        window.Save().Should().BeNull();
        SettingsService.Current.OptionAsMeta.Should().BeFalse();
    }
}
