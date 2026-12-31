using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using FluentAssertions;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.ViewModels;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

public class PaletteFilterTests
{
    private static PaletteEntry E(string label, string? category = null) => new(label, category, null, () => { });

    private static readonly PaletteEntry[] Items =
    [
        E("New Workspace", "Workspace"),
        E("Split Right", "Pane"),
        E("Split Down", "Pane"),
        E("Toggle Sidebar", "View"),
        E("Equalize Panes", "Pane"),
        E("Open Session Vault", "Logs"),
    ];

    [Fact]
    public void EmptyQuery_KeepsEveryEntryInOrder() =>
        CommandPalette.Filter(Items, "").Select(e => e.Label).Should().Equal(Items.Select(e => e.Label));

    [Fact]
    public void Prefix_RanksAboveSubstring()
    {
        var result = CommandPalette.Filter([E("Equalize Panes"), E("Panes overview")], "pane");
        result.Select(e => e.Label).Should().Equal("Panes overview", "Equalize Panes");
    }

    [Fact]
    public void WordInitials_Match()
    {
        CommandPalette.Filter(Items, "sd").First().Label.Should().Be("Split Down");
        CommandPalette.Filter(Items, "osv").First().Label.Should().Be("Open Session Vault");
    }

    [Fact]
    public void LettersInOrder_MatchFuzzily()
    {
        CommandPalette.Filter(Items, "tgsdbr").Select(e => e.Label).Should().Equal("Toggle Sidebar");
    }

    [Fact]
    public void Category_MatchesLast()
    {
        var result = CommandPalette.Filter(Items, "logs");
        result.Select(e => e.Label).Should().Equal("Open Session Vault");
    }

    [Fact]
    public void NoMatch_IsDropped() => CommandPalette.Filter(Items, "zzz").Should().BeEmpty();

    [Fact]
    public void Registry_FirstLabelWins_AndAFailingSourceIsSkipped()
    {
        var registry = new PaletteRegistry();
        int ran = 0;
        registry.Add(() => [new PaletteEntry("Settings", "App", null, () => ran = 1)]);
        registry.Add(() => throw new InvalidOperationException("boom"));
        registry.Add(() => [new PaletteEntry("Settings", "Other", null, () => ran = 2), E("Agent dashboard")]);

        var items = registry.Build();

        items.Select(i => i.Label).Should().Equal("Settings", "Agent dashboard");
        items[0].Execute();
        ran.Should().Be(1);
    }

    [Fact]
    public void Registry_EvaluatesSourcesEachTime()
    {
        var registry = new PaletteRegistry();
        var label = "First";
        registry.Add(() => [E(label)]);
        registry.Build().Single().Label.Should().Be("First");
        label = "Second";
        registry.Build().Single().Label.Should().Be("Second");
    }
}

public class PaletteControlTests
{
    private static (CommandPalette Palette, List<string> Ran) Shown(params string[] labels)
    {
        var ran = new List<string>();
        var palette = new CommandPalette();
        var window = new Window { Content = palette };
        window.Show();
        palette.Show(labels.Select(l => new PaletteEntry(l, null, null, () => ran.Add(l))).ToList());
        return (palette, ran);
    }

    private static void Press(CommandPalette palette, Key key) =>
        palette.SearchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = palette.SearchBox });

    [AvaloniaFact]
    public void Typing_Filters_DownMoves_EnterRunsAfterClosing()
    {
        var (palette, ran) = Shown("Split Right", "Split Down", "Toggle Sidebar");

        palette.SearchBox.Text = "split";
        Dispatcher.UIThread.RunJobs();
        palette.FilteredItems.Select(e => e.Label).Should().Equal("Split Right", "Split Down");
        Press(palette, Key.Down);
        palette.SelectedEntry!.Label.Should().Be("Split Down");
        Press(palette, Key.Enter);

        palette.IsOpen.Should().BeFalse();
        ran.Should().BeEmpty("the entry runs on the next dispatcher turn, after the palette closed");
        Dispatcher.UIThread.RunJobs();
        ran.Should().Equal("Split Down");
    }

    [AvaloniaFact]
    public void Escape_Closes_WithoutRunning()
    {
        var (palette, ran) = Shown("Split Right");
        bool closed = false;
        palette.Closed += () => closed = true;

        Press(palette, Key.Escape);
        Dispatcher.UIThread.RunJobs();

        palette.IsOpen.Should().BeFalse();
        closed.Should().BeTrue();
        ran.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void Up_StopsAtTheFirstEntry()
    {
        var (palette, _) = Shown("A", "B");
        Press(palette, Key.Up);
        palette.SelectedEntry!.Label.Should().Be("A");
    }
}
