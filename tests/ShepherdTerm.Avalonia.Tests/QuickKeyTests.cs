using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using FluentAssertions;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>
/// The agent quick-key bar (port of the WPF AgentQuickKeyBarTests): shown for a Claude pane only,
/// sends each key press as its own write through the terminal's session (local input), never takes
/// focus, and takes its height from the terminal grid.
/// </summary>
public class QuickKeyTests
{
    private static IReadOnlyList<AgentQuickKeyButton> ClaudeButtons() =>
        AgentQuickKeyParser.BuildButtons(ShepherdSettings.DefaultClaudeQuickKeys());

    /// <summary>A terminal view on a daemon-style session whose writes and resizes are recorded.</summary>
    private sealed class Harness
    {
        public TerminalSession Session { get; } = new("quickkeys-" + Guid.NewGuid().ToString("N"), 80, 24);
        public TerminalView View { get; } = new();
        public List<string> Writes { get; } = [];
        public List<(int Cols, int Rows)> Resizes { get; } = [];
        public int LocalInputs;

        public Harness()
        {
            Session.DaemonWrite = data =>
            {
                Writes.Add(Encoding.UTF8.GetString(data));
                return Task.CompletedTask;
            };
            Session.DaemonResize = (c, r) =>
            {
                Resizes.Add((c, r));
                return Task.CompletedTask;
            };
            View.AttachSession(Session);
            View.UserInputWritten += () => LocalInputs++;
        }
    }

    private static void Layout(Window window)
    {
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Bar_ShowsForClaudePane_HidesOtherwise()
    {
        var pane = "ax-quickkeys-" + Guid.NewGuid().ToString("N");
        var bar = new AgentQuickKeyBar();
        void Refresh() => bar.SetKeys(AgentQuickKeysHub.ButtonsFor(pane), AgentQuickKeysHub.AgentLabel(pane));

        try
        {
            Refresh();
            bar.IsShown.Should().BeFalse("no agent runs in the pane");
            AgentQuickKeysHub.MenuState(pane).Should().BeNull();

            AgentQuickKeysHub.Presence.OnHook(pane, "claude", "SessionStart");
            Refresh();
            bar.IsShown.Should().BeTrue();
            bar.AgentLabelText.Should().Be("Claude");
            bar.Buttons.Select(b => b.Content).Should().Equal("Ctrl+B", "Ctrl+X Ctrl+S", "Esc", "Shift+Tab");
            bar.Buttons.Should().OnlyContain(b => !string.IsNullOrEmpty(ToolTip.GetTip(b) as string), "every button says what it does");
            bar.Buttons.Should().OnlyContain(b => !string.IsNullOrEmpty(AutomationProperties.GetName(b)));
            AgentQuickKeysHub.MenuState(pane).Should().BeTrue();

            AgentQuickKeysHub.Toggle(pane); // "Show Quick Keys" off for this pane
            Refresh();
            bar.IsShown.Should().BeFalse();
            AgentQuickKeysHub.MenuState(pane).Should().BeFalse();
            AgentQuickKeysHub.Toggle(pane);
            Refresh();
            bar.IsShown.Should().BeTrue();

            AgentQuickKeysHub.Presence.OnPromptDrawn(pane); // the agent exited
            Refresh();
            bar.IsShown.Should().BeFalse();

            AgentQuickKeysHub.Presence.OnAgentProcess(pane, "codex"); // no Codex keys by default
            Refresh();
            bar.IsShown.Should().BeFalse();
        }
        finally
        {
            AgentQuickKeysHub.Presence.Remove(pane);
        }
    }

    [AvaloniaFact]
    public void Bar_HidesInATooSmallPane()
    {
        var bar = new AgentQuickKeyBar();
        bar.SetKeys(ClaudeButtons());
        bar.SetHostSize(new Size(600, 400));
        bar.IsShown.Should().BeTrue();
        bar.SetHostSize(new Size(600, AgentQuickKeyBar.MinPaneHeight - 1));
        bar.IsShown.Should().BeFalse();
        bar.SetHostSize(new Size(AgentQuickKeyBar.MinPaneWidth - 1, 400));
        bar.IsShown.Should().BeFalse();
        bar.SetHostSize(new Size(600, 400));
        bar.IsShown.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task Press_WritesEachKeyPressSeparately_AsLocalInput()
    {
        var harness = new Harness();
        var bar = new AgentQuickKeyBar { Target = harness.View, KeyGap = TimeSpan.FromMilliseconds(5) };
        bar.SetKeys(ClaudeButtons());

        await bar.PressAsync(1); // Ctrl+X Ctrl+S
        harness.Writes.Should().Equal("\u0018", "\u0013");
        harness.LocalInputs.Should().Be(2, "each press counts as typing (answers a pane that needs you)");

        harness.Writes.Clear();
        await bar.PressAsync(0);
        await bar.PressAsync(2);
        await bar.PressAsync(3);
        harness.Writes.Should().Equal("\u0002", "\u001b", "\u001b[Z");
    }

    [AvaloniaFact]
    public async Task ButtonClick_GoesThroughTheSamePath_AndNeverTakesFocus()
    {
        var harness = new Harness();
        var bar = new AgentQuickKeyBar { Target = harness.View, KeyGap = TimeSpan.FromMilliseconds(5) };
        bar.SetKeys(ClaudeButtons());

        bar.Buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var until = DateTime.UtcNow.AddSeconds(5);
        while (harness.Writes.Count == 0 && DateTime.UtcNow < until)
            await Task.Delay(5);

        harness.Writes.Should().Equal("\u0002");
        bar.Buttons.Should().OnlyContain(b => !b.Focusable && !b.IsTabStop, "the buttons never take focus from the terminal");
    }

    [AvaloniaFact]
    public void DockedBar_ShrinksTheTerminalGrid_AndResizesTheSession()
    {
        var harness = new Harness();
        var bar = new AgentQuickKeyBar { Target = harness.View };
        DockPanel.SetDock(bar, Dock.Bottom);
        var panel = new DockPanel { LastChildFill = true, Children = { bar, harness.View } };
        var window = new Window { Width = 640, Height = 320, Content = panel };

        Layout(window);
        int rowsWithout = harness.View.VisibleRows;
        double heightWithout = harness.View.Bounds.Height;
        rowsWithout.Should().BeGreaterThan(1);

        bar.SetKeys(ClaudeButtons());
        bar.SetHostSize(new Size(640, 320));
        Layout(window);

        bar.IsShown.Should().BeTrue();
        harness.View.Bounds.Height.Should().BeApproximately(heightWithout - AgentQuickKeyBar.BarHeight, 0.5);
        harness.View.VisibleRows.Should().BeLessThan(rowsWithout, "the bar must not cover terminal text");
        harness.Resizes.Should().NotBeEmpty();
        harness.Resizes[^1].Rows.Should().Be(harness.View.VisibleRows, "the PTY follows the smaller grid");

        bar.SetKeys([]);
        Layout(window);
        harness.View.VisibleRows.Should().Be(rowsWithout);
        window.Close();
    }

    [AvaloniaFact]
    public void Bar_TakesTheTerminalThemeColors_AndIsDimUntilHover()
    {
        var harness = new Harness();
        var bar = new AgentQuickKeyBar { Target = harness.View };
        bar.SetKeys(ClaudeButtons(), "Claude");

        ((ISolidColorBrush)bar.Background!).Color.Should().Be(harness.View.ThemeBackgroundColor);
        ((ISolidColorBrush)bar.Buttons[0].Foreground!).Color.Should().Be(harness.View.ThemeForegroundColor);
        bar.Opacity.Should().BeLessThan(1.0);
    }

    [AvaloniaFact]
    public void PaneMenu_HasShowQuickKeys_OnlyForAgentPanes()
    {
        var view = new TerminalView();
        var items = new List<object>();
        InvokeExtendContextMenu(view, items);
        items.Should().BeEmpty("no agent: no item");

        bool toggled = false;
        view.QuickKeysToggleRequested += () => toggled = true;
        view.QuickKeysMenuChecked = true;
        InvokeExtendContextMenu(view, items);
        var item = items.OfType<MenuItem>().Single();
        item.Header.Should().Be("Show Quick Keys");
        item.IsChecked.Should().BeTrue();
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        toggled.Should().BeTrue();
    }

    private static void InvokeExtendContextMenu(TerminalView view, List<object> items) =>
        typeof(TerminalView).GetMethod("ExtendContextMenuQuickKeys", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(view, [items]);
}
