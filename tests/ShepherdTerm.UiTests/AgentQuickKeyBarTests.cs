using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FluentAssertions;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Services;
using Xunit;
using Xunit.Abstractions;

namespace ShepherdTerm.UiTests;

/// <summary>
/// The agent quick-key bar: shown for a Claude pane only, sends each key press as its own write
/// through the terminal's session (local input), and takes its height from the terminal grid.
/// </summary>
public class AgentQuickKeyBarTests(ITestOutputHelper output)
{
    private static IReadOnlyList<AgentQuickKeyButton> ClaudeButtons() =>
        AgentQuickKeyParser.BuildButtons(ShepherdSettings.DefaultClaudeQuickKeys());

    /// <summary>Runs <paramref name="task"/> to completion while pumping the STA thread's dispatcher (button continuations come back to it).</summary>
    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static void UseDispatcherContext() =>
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

    [Fact]
    public void Bar_ShowsForClaudePane_HidesOtherwise() => Sta.Run(() =>
    {
        const string pane = "ui-quickkeys-claude";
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
            bar.Buttons.Select(b => b.Content).Should().Equal("Ctrl+B", "Ctrl+X Ctrl+S", "Esc", "Shift+Tab");
            bar.Buttons.Should().OnlyContain(b => !string.IsNullOrEmpty(b.ToolTip as string), "every button says what it does");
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
    });

    [Fact]
    public void Bar_HidesInATooSmallPane() => Sta.Run(() =>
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
    });

    [Fact]
    public void Click_WritesEachKeyPressSeparately_AsLocalInput() => Sta.Run(() =>
    {
        UseDispatcherContext();
        using var harness = new TerminalHarness();
        int localInputs = 0;
        harness.Control.UserInputWritten += () => localInputs++;
        var bar = new AgentQuickKeyBar { Target = harness.Control, KeyGap = TimeSpan.FromMilliseconds(5) };
        bar.SetKeys(ClaudeButtons());

        Pump(bar.PressAsync(1)); // Ctrl+X Ctrl+S
        harness.Writes.Should().Equal("\u0018", "\u0013");
        localInputs.Should().Be(2, "each press counts as typing (answers a pane that needs you)");

        harness.Writes.Clear();
        Pump(bar.PressAsync(0));
        Pump(bar.PressAsync(2));
        Pump(bar.PressAsync(3));
        harness.Writes.Should().Equal("\u0002", "\u001b", "\u001b[Z");
    });

    [Fact]
    public void ButtonClick_GoesThroughTheSamePath() => Sta.Run(() =>
    {
        UseDispatcherContext();
        using var harness = new TerminalHarness();
        var bar = new AgentQuickKeyBar { Target = harness.Control, KeyGap = TimeSpan.FromMilliseconds(5) };
        bar.SetKeys(ClaudeButtons());

        bar.Buttons[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        var until = DateTime.UtcNow.AddSeconds(5);
        while (harness.Writes.Count == 0 && DateTime.UtcNow < until)
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        harness.Writes.Should().Equal("\u0002");
        bar.Buttons.Should().OnlyContain(b => !b.Focusable, "the buttons never take focus from the terminal");
    });

    [Fact]
    public void DockedBar_ShrinksTheTerminalGrid_AndResizesTheSession() => Sta.Run(() =>
    {
        using var harness = new TerminalHarness();
        var resizes = new List<(int Cols, int Rows)>();
        harness.Session.DaemonResize = (c, r) => { resizes.Add((c, r)); return Task.CompletedTask; };
        var bar = new AgentQuickKeyBar { Target = harness.Control };
        var panel = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(bar, Dock.Bottom);
        panel.Children.Add(bar);
        panel.Children.Add(harness.Control);

        void Layout()
        {
            panel.Measure(new Size(640, 320));
            panel.Arrange(new Rect(0, 0, 640, 320));
            panel.UpdateLayout();
        }

        Layout();
        int rowsWithout = harness.Control.VisibleRows;
        double heightWithout = harness.Control.ActualHeight;

        bar.SetKeys(ClaudeButtons());
        bar.SetHostSize(new Size(640, 320));
        Layout();
        bar.IsShown.Should().BeTrue();
        harness.Control.ActualHeight.Should().BeApproximately(heightWithout - AgentQuickKeyBar.BarHeight, 0.5);
        harness.Control.VisibleRows.Should().BeLessThan(rowsWithout, "the bar must not cover terminal text");
        resizes.Should().NotBeEmpty();
        resizes[^1].Rows.Should().Be(harness.Control.VisibleRows, "ConPTY follows the smaller grid");

        bar.SetKeys([]);
        Layout();
        harness.Control.VisibleRows.Should().Be(rowsWithout);
    });

    [Fact]
    public void Bar_RendersOffscreen_ThemeColored() => Sta.Run(() =>
    {
        using var harness = new TerminalHarness();
        harness.Feed("\u001b[38;5;208m●\u001b[0m Claude Code is working… (esc to interrupt)\r\n> ");
        var bar = new AgentQuickKeyBar { Target = harness.Control };
        bar.SetKeys(ClaudeButtons(), "Claude");
        var panel = new DockPanel { LastChildFill = true, Background = new SolidColorBrush(TerminalHarness.Bg) };
        DockPanel.SetDock(bar, Dock.Bottom);
        panel.Children.Add(bar);
        panel.Children.Add(harness.Control);
        panel.Measure(new Size(520, 140));
        panel.Arrange(new Rect(0, 0, 520, 140));
        panel.UpdateLayout();
        harness.Control.Render();

        ((SolidColorBrush)bar.Background).Color.Should().Be(TerminalHarness.Bg, "the bar takes the terminal theme's background");
        var rest = Save(panel, "rest");
        bar.Opacity = 1.0; // what hovering does
        var hover = Save(panel, "hover");

        // Button labels are drawn: the bar's strip differs from the plain background.
        CountInk(rest, 520, 140, (int)(140 - AgentQuickKeyBar.BarHeight)).Should().BeGreaterThan(50);
        CountInk(hover, 520, 140, (int)(140 - AgentQuickKeyBar.BarHeight))
            .Should().BeGreaterThan(CountInk(rest, 520, 140, (int)(140 - AgentQuickKeyBar.BarHeight)), "dim until hover");
    });

    private byte[] Save(FrameworkElement element, string name)
    {
        int w = (int)element.ActualWidth, h = (int)element.ActualHeight;
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(element);
        var path = Path.Combine(Path.GetTempPath(), $"sterm-quickkeys-{name}.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using (var file = File.Create(path))
            encoder.Save(file);
        output.WriteLine($"bar screenshot: {path}");
        var pixels = new byte[w * h * 4];
        rtb.CopyPixels(pixels, w * 4, 0);
        return pixels;
    }

    private static int CountInk(byte[] pixels, int width, int height, int fromRow)
    {
        int count = 0;
        var bg = TerminalHarness.Bg;
        for (int y = fromRow; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                if (Math.Abs(pixels[i + 2] - bg.R) + Math.Abs(pixels[i + 1] - bg.G) + Math.Abs(pixels[i] - bg.B) > 60)
                    count++;
            }
        }
        return count;
    }
}
