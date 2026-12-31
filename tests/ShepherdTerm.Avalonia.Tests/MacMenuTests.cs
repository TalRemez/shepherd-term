using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using FluentAssertions;
using ShepherdTerm.Avalonia.Platform;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>The macOS menu bar model (Platform/MacMenu.cs) and the once-only shortcut gate.</summary>
public class MacMenuTests
{
    private static IEnumerable<MacMenuItem> AllItems =>
        new[] { MacMenuModel.AppMenu }.Concat(MacMenuModel.WindowMenus).SelectMany(m => m.Items).Where(i => !i.IsSeparator);

    [Fact]
    public void EveryCommand_IsInTheMenuBar_Once() =>
        AllItems.Select(i => i.Command!.Value).Should().BeEquivalentTo(Enum.GetValues<MacMenuCommand>());

    [Fact]
    public void KeyEquivalents_AreUnique_AndAlwaysCmd_NeverCtrl()
    {
        var gestures = AllItems.Select(i => i.Gesture).OfType<KeyGesture>().ToList();
        gestures.Should().OnlyContain(g => g.KeyModifiers.HasFlag(KeyModifiers.Meta) && !g.KeyModifiers.HasFlag(KeyModifiers.Control),
            "Ctrl chords belong to the shell on macOS");
        gestures.Select(g => (g.Key, g.KeyModifiers)).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(MacMenuCommand.Quit, Key.Q, false, false)]
    [InlineData(MacMenuCommand.Settings, Key.OemComma, false, false)]
    [InlineData(MacMenuCommand.NewWorkspace, Key.N, false, false)]
    [InlineData(MacMenuCommand.NewTab, Key.T, false, false)]
    [InlineData(MacMenuCommand.SplitRight, Key.D, false, false)]
    [InlineData(MacMenuCommand.SplitDown, Key.D, true, false)]
    [InlineData(MacMenuCommand.ClosePane, Key.W, false, false)]
    [InlineData(MacMenuCommand.Copy, Key.C, false, false)]
    [InlineData(MacMenuCommand.Paste, Key.V, false, false)]
    [InlineData(MacMenuCommand.CommandPalette, Key.P, true, false)]
    [InlineData(MacMenuCommand.FindAllPanes, Key.F, false, true)]
    [InlineData(MacMenuCommand.ZoomPane, Key.Z, true, false)]
    [InlineData(MacMenuCommand.AgentDashboard, Key.G, true, false)]
    public void KeyEquivalents_MatchTheWindowsShortcutTable(MacMenuCommand command, Key key, bool shift, bool alt)
    {
        var item = AllItems.Single(i => i.Command == command);
        item.Gesture.Should().Be(new KeyGesture(key, KeyModifiers.Meta | (shift ? KeyModifiers.Shift : 0) | (alt ? KeyModifiers.Alt : 0)));
    }

    [Fact]
    public void AppMenu_HasAboutSettingsAndQuitWithTheAppsName()
    {
        var headers = MacMenuModel.AppMenu.Items.Select(i => i.Header).ToList();
        headers.Should().Contain(["About Shepherd Term", "Settings…", "Quit Shepherd Term"]);
        headers.Last().Should().Be("Quit Shepherd Term");
    }

    [Fact]
    public void CommandHistory_LeavesCmdOptionH_ToHideOthers() =>
        AllItems.Single(i => i.Command == MacMenuCommand.CommandHistory).Gesture.Should().BeNull();

    [AvaloniaFact]
    public void NativeMenu_HasTheTopLevelMenus_AndClicksRunTheCommand()
    {
        var ran = new List<MacMenuCommand>();
        var bar = MacMenuModel.ToNativeMenu(MacMenuModel.WindowMenus, ran.Add, new MenuShortcutGate());
        bar.Items.OfType<NativeMenuItem>().Select(i => i.Header).Should().Equal("Shell", "Edit", "View", "Window", "Help");

        var newTab = bar.Items.OfType<NativeMenuItem>().First().Menu!.Items.OfType<NativeMenuItem>().Single(i => i.Header == "New Tab");
        newTab.Gesture.Should().Be(new KeyGesture(Key.T, KeyModifiers.Meta));
        Click(newTab);
        ran.Should().Equal(MacMenuCommand.NewTab);
    }

    [AvaloniaFact]
    public void NativeMenu_SkipsAKeyEquivalentTheWindowJustHandled()
    {
        var ran = new List<MacMenuCommand>();
        var gate = new MenuShortcutGate();
        var bar = MacMenuModel.ToNativeMenu(MacMenuModel.WindowMenus, ran.Add, gate);
        var newTab = bar.Items.OfType<NativeMenuItem>().First().Menu!.Items.OfType<NativeMenuItem>().Single(i => i.Header == "New Tab");

        gate.KeyboardHandled(Key.T, KeyModifiers.Meta);
        Click(newTab);
        ran.Should().BeEmpty("the window already opened the tab for this key press");
        Click(newTab);
        ran.Should().Equal(MacMenuCommand.NewTab);
    }

    private static void Click(NativeMenuItem item)
    {
        var bridge = typeof(NativeMenuItem).GetInterfaces().Single(i => i.Name == "INativeMenuItemExporterEventsImplBridge");
        bridge.GetMethod("RaiseClicked")!.Invoke(item, null);
    }

    [Fact]
    public void Gate_MenuFirst_TheWindowSkipsTheSameKeyPress()
    {
        long now = 0;
        var gate = new MenuShortcutGate(() => now);
        gate.MenuShouldRun(Key.D, KeyModifiers.Meta).Should().BeTrue();
        gate.KeyboardShouldSkip(Key.D, KeyModifiers.Meta).Should().BeTrue();
        gate.KeyboardShouldSkip(Key.D, KeyModifiers.Meta).Should().BeFalse("only once");
    }

    [Fact]
    public void Gate_KeyboardFirst_TheMenuSkipsTheSameKeyPress_OnlyWithinTheWindow()
    {
        long now = 0;
        var gate = new MenuShortcutGate(() => now);
        gate.KeyboardHandled(Key.D, KeyModifiers.Meta | KeyModifiers.Shift);
        gate.MenuShouldRun(Key.D, KeyModifiers.Meta).Should().BeTrue("another chord");
        gate.MenuShouldRun(Key.D, KeyModifiers.Meta | KeyModifiers.Shift).Should().BeFalse();

        gate.KeyboardHandled(Key.N, KeyModifiers.Meta);
        now += Stopwatch.Frequency; // a second later: a new key press
        gate.MenuShouldRun(Key.N, KeyModifiers.Meta).Should().BeTrue();
        now += Stopwatch.Frequency;
        gate.KeyboardShouldSkip(Key.N, KeyModifiers.Meta).Should().BeFalse();
    }
}
