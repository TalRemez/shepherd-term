using Avalonia.Headless.XUnit;
using Avalonia.Input;
using FluentAssertions;
using ShepherdTerm.Avalonia.Views;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

public class HistoryWindowTests
{
    [Fact]
    public void Distinct_IsNewestFirst_WithoutBlanksOrRepeats() =>
        HistoryWindow.Distinct(["ls", "  git status ", "", "ls", "dotnet build"])
            .Should().Equal("dotnet build", "ls", "git status");

    [AvaloniaFact]
    public void Search_Filters()
    {
        var window = new HistoryWindow(["git status", "dotnet build", "git log"], _ => { }, _ => { });
        window.SearchBox.Text = "git";
        window.Refresh();
        window.Entries.Should().Equal("git log", "git status");
    }

    [AvaloniaFact]
    public void Enter_Runs_ShiftEnter_Inserts_TheSelectedCommand()
    {
        string? inserted = null, ran = null;
        var window = new HistoryWindow(["first", "second"], c => inserted = c, c => ran = c);
        window.Show();

        window.SearchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.Shift, Source = window.SearchBox });
        inserted.Should().Be("second");
        ran.Should().BeNull();

        var again = new HistoryWindow(["first", "second"], c => inserted = c, c => ran = c);
        again.Show();
        again.SearchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down, Source = again.SearchBox });
        again.SearchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = again.SearchBox });
        ran.Should().Be("first");
    }
}
