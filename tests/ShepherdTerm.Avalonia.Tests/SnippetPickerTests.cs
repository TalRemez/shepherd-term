using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using FluentAssertions;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>Snippet picker over a <see cref="SnippetService"/> in a temp folder.</summary>
public sealed class SnippetPickerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sterm-snippet-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private SnippetPicker Shown(out SnippetService service)
    {
        Directory.CreateDirectory(_dir);
        service = new SnippetService(_dir);
        var picker = new SnippetPicker(service);
        new Window { Content = picker }.Show();
        picker.Show();
        return picker;
    }

    [AvaloniaFact]
    public void Search_FiltersTheList()
    {
        var picker = Shown(out var service);
        service.Add(new Snippet { Name = "Zebra unique", Content = "echo zebra-unique", Category = "Custom" });

        picker.SearchBox.Text = "zebra-unique";
        picker.RefreshList();

        picker.Items.Should().ContainSingle(s => s.Name == "Zebra unique");
    }

    [AvaloniaFact]
    public void Editor_AddsASnippet_NamedAfterItsCommandWhenUnnamed()
    {
        var picker = Shown(out var service);
        picker.ShowEditor(null);

        picker.SaveEditor(name: "", category: "", content: "  dotnet test --filter Foo  ").Should().BeTrue();

        service.All.Should().Contain(s => s.Content == "dotnet test --filter Foo" && s.Name == "dotnet test --filter Foo" && s.Category == "Custom");
    }

    [AvaloniaFact]
    public void Editor_RefusesAnEmptyCommand()
    {
        var picker = Shown(out var service);
        var count = service.All.Count;
        picker.ShowEditor(null);

        picker.SaveEditor(name: "x", content: "   ").Should().BeFalse();

        service.All.Should().HaveCount(count);
    }

    [AvaloniaFact]
    public void Enter_HandsTheSelectedSnippetToTheWindow()
    {
        var picker = Shown(out var service);
        service.Add(new Snippet { Name = "Only match", Content = "echo only-match-xyz", Category = "Custom" });
        Snippet? picked = null;
        picker.SnippetSelected += s => picked = s;
        picker.SearchBox.Text = "only-match-xyz";
        picker.RefreshList();

        picker.SearchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = picker.SearchBox });

        picked!.Content.Should().Be("echo only-match-xyz");
    }

    [AvaloniaFact]
    public void Escape_Closes()
    {
        var picker = Shown(out _);
        bool closed = false;
        picker.Closed += () => closed = true;

        picker.SearchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = picker.SearchBox });

        picker.IsOpen.Should().BeFalse();
        closed.Should().BeTrue();
    }
}
