using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using FluentAssertions;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Avalonia.Views;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>Workspace accent color menu (port of the WPF sidebar menu), on a workspace without panes (no shells start).</summary>
public class WorkspaceMenuTests
{
    private static List<MenuItem> Items(MenuItem menu) => ((IEnumerable<object>)menu.ItemsSource!).OfType<MenuItem>().ToList();

    [AvaloniaFact]
    public async Task AccentMenu_PresetsAreNamed_CurrentIsChecked_AndClickSetsTheColor()
    {
        using var ws = new WorkspaceViewModel(new Workspace { Name = "w", AccentColor = "#FF10B981" }, new NotificationService());
        var menu = MainWindow.AccentMenu(ws, () => Task.FromResult<string?>("#FF123456"));
        var items = Items(menu);

        items.Select(i => i.Header).Should().StartWith(["Indigo", "Green", "Amber", "Red", "Cyan", "Purple", "Slate", "Pink"],
            "the color's name is shown, not only a swatch");
        items.Single(i => i.IsChecked).Header.Should().Be("Green");

        items.Single(i => (string?)i.Header == "Amber").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        ws.AccentColor.Should().Be("#FFF59E0B");
        ws.Workspace.AccentColor.Should().Be("#FFF59E0B", "saved with the layout");

        items.Single(i => (string?)i.Header == "Custom…").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Task.Yield();
        ws.AccentColor.Should().Be("#FF123456");
    }

    [AvaloniaFact]
    public void AccentMenu_CancelledPicker_KeepsTheColor()
    {
        using var ws = new WorkspaceViewModel(new Workspace { Name = "w", AccentColor = "#FF10B981" }, new NotificationService());
        var custom = Items(MainWindow.AccentMenu(ws, () => Task.FromResult<string?>(null))).Single(i => (string?)i.Header == "Custom…");
        custom.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        ws.AccentColor.Should().Be("#FF10B981");
    }
}
