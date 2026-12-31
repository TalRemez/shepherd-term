using Avalonia.Headless.XUnit;
using FluentAssertions;
using ShepherdTerm.Avalonia.Views;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Layouts;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>Layout preset dialogs against a temp <see cref="LayoutPresetStore"/> (never the real layouts folder).</summary>
public sealed class LayoutPresetWindowsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sterm-layout-tests-" + Guid.NewGuid().ToString("N"));

    public LayoutPresetWindowsTests() => SettingsService.Reset();

    public void Dispose()
    {
        SettingsService.Reset();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static LayoutPreset TwoPanes(string name) => new()
    {
        Name = name,
        Surfaces =
        [
            new LayoutPresetSurface
            {
                Name = "Terminal 1",
                Root = LayoutPresetNode.Split(Core.Models.SplitDirection.Vertical, 0.5,
                    LayoutPresetNode.Leaf(new LayoutPresetPane { WorkingDirectory = Path.GetTempPath(), StartupCommand = "claude" }),
                    LayoutPresetNode.Leaf(new LayoutPresetPane())),
            },
        ],
    };

    [AvaloniaFact]
    public void SaveDialog_RequiresAName()
    {
        var window = new SaveLayoutPresetWindow(TwoPanes("x"), []);
        window.NameBox.Text = "   ";
        window.TryApply().Should().NotBeNull();
    }

    [AvaloniaFact]
    public void SaveDialog_WritesNamesAndCommands_RunOnOpenOnlyWithACommand()
    {
        var preset = TwoPanes("Before");
        var window = new SaveLayoutPresetWindow(preset, []);
        window.Rows.Should().HaveCount(2);
        window.NameBox.Text = "  Agents  ";
        window.Rows[0].Name.Text = "left";
        window.Rows[0].Command.Text = "  claude --resume  ";
        window.Rows[0].Run.IsChecked = true;
        window.Rows[1].Command.Text = "";
        window.Rows[1].Run.IsChecked = true;

        window.TryApply().Should().BeNull();

        preset.Name.Should().Be("Agents");
        var panes = preset.AllPanes.ToList();
        panes[0].Name.Should().Be("left");
        panes[0].StartupCommand.Should().Be("claude --resume");
        panes[0].RunOnOpen.Should().BeTrue();
        panes[1].StartupCommand.Should().BeNull();
        panes[1].RunOnOpen.Should().BeFalse("run on open without a command means nothing");
    }

    [AvaloniaFact]
    public void PresetsWindow_ListsBuiltInsAndUserPresets()
    {
        var store = new LayoutPresetStore(_dir);
        store.Save(TwoPanes("Mine"));

        var window = new LayoutPresetsWindow(store);
        var names = window.List.Items.OfType<global::Avalonia.Controls.ListBoxItem>().Select(i => ((LayoutPreset)i.Tag!).Name).ToList();

        names.Should().Contain(["Mine", LayoutPresetStore.Grid2x2, LayoutPresetStore.ThreeClaudeAgents]);
    }

    [AvaloniaFact]
    public void PresetsWindow_BuiltInsCannotBeRenamedOrDeleted()
    {
        var window = new LayoutPresetsWindow(new LayoutPresetStore(_dir));
        window.List.SelectedItem = window.List.Items.OfType<global::Avalonia.Controls.ListBoxItem>().First(i => ((LayoutPreset)i.Tag!).IsBuiltIn);

        window.RenameButton.IsEnabled.Should().BeFalse();
        window.DeleteButton.IsEnabled.Should().BeFalse();
        window.DefaultButton.IsEnabled.Should().BeTrue();
    }

    [AvaloniaFact]
    public void PresetsWindow_ToggleDefault_SetsAndClearsTheSetting()
    {
        var store = new LayoutPresetStore(_dir);
        store.Save(TwoPanes("Mine"));
        var window = new LayoutPresetsWindow(store);
        window.Reload("Mine");

        window.ToggleDefault();
        SettingsService.Current.DefaultLayoutPreset.Should().Be("Mine");
        window.DefaultButton.Content.Should().Be("Clear default");

        window.ToggleDefault();
        SettingsService.Current.DefaultLayoutPreset.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void PresetsWindow_RenameMovesTheDefaultAlong()
    {
        var store = new LayoutPresetStore(_dir);
        store.Save(TwoPanes("Mine"));
        SettingsService.Current.DefaultLayoutPreset = "Mine";
        var window = new LayoutPresetsWindow(store);

        window.Rename("Mine", "Ours").Should().BeNull();

        store.Find("Ours").Should().NotBeNull();
        store.Find("Mine").Should().BeNull();
        SettingsService.Current.DefaultLayoutPreset.Should().Be("Ours");
    }
}
