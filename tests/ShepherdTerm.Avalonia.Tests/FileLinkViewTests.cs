using Avalonia.Headless.XUnit;
using Avalonia.Input;
using FluentAssertions;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.Rendering;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>primary+hover / primary+click on file paths and URLs (TerminalView.FileLinks.cs).</summary>
public class FileLinkViewTests
{
    private static readonly BlockOptions LinksOnly = new(false, false, false, false, true);
    private static KeyModifiers Primary => Shortcuts.Primary;

    private sealed class FakeOpener : IFileLinkOpener
    {
        public List<FileLinkTarget> Opened { get; } = [];
        public string? Open(FileLinkTarget target)
        {
            Opened.Add(target);
            return null;
        }
    }

    private sealed class FakeUrlOpener : IUrlOpener
    {
        public List<string> Opened { get; } = [];
        public string? Open(string url)
        {
            Opened.Add(url);
            return null;
        }
    }

    private static void WithTempRepo(Action<string> body)
    {
        var dir = Directory.CreateTempSubdirectory("sterm-filelink-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "src"));
            File.WriteAllText(Path.Combine(dir, "src", "foo.cs"), "class Foo {}");
            body(dir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [AvaloniaFact]
    public void PrimaryHover_UnderlinesThePath_AndResolvesIt() => WithTempRepo(dir =>
    {
        using var h = new ViewHarness(LinksOnly);
        h.Session.WorkingDirectory = dir;
        h.Feed(ViewHarness.HideCursor + "error src/foo.cs:12:5 here");
        h.Frame();

        h.View.HandleMouseMoveAt(h.CellCenter(0, 9));
        h.View.HoveredFileLink.Should().BeNull("only with the primary modifier held");

        h.View.HandleMouseMoveAt(h.CellCenter(0, 9), Primary);
        var hover = h.View.HoveredFileLink!;
        hover.Target!.FullPath.Should().Be(Path.Combine(dir, "src", "foo.cs"));
        hover.Target.Exists.Should().BeTrue();
        (hover.Target.Line, hover.Target.Column).Should().Be((12, 5));
        h.View.Cursor.Should().NotBeNull();

        var f = h.Frame();
        Enumerable.Range(0, f.DecorationCount).Select(i => f.Decorations[i])
            .Should().ContainSingle(r => r.Kind == RectKind.Underline && r.Col == 6 && r.Span == "src/foo.cs:12:5".Length && r.Argb == FrameBuilder.FileLinkColor);
        Enumerable.Range(0, f.ShapeCount).Select(i => f.Shapes[i].Text).Should().Contain(t => t != null && t.Contains("foo.cs:12:5"), "the caption shows where it resolves");
    });

    [AvaloniaFact]
    public void PrimaryClick_OpensWithFileLineAndColumn_NotForwardedToTheShell() => WithTempRepo(dir =>
    {
        using var h = new ViewHarness(LinksOnly);
        var opener = new FakeOpener();
        h.View.FileLinkOpener = opener;
        h.Session.WorkingDirectory = dir;
        // Compiler output uses the platform's separator (a backslash is a file-name character on Unix).
        h.Feed(ViewHarness.HideCursor + $"Foo.cs(3,7): error in src{Path.DirectorySeparatorChar}foo.cs:12:5");
        h.Frame();

        var pt = h.CellCenter(0, 25);
        h.View.HandleMouseMoveAt(pt, Primary);
        h.View.HandleLeftButtonDown(pt, 1, Primary).Should().BeFalse("the click is consumed, no selection starts");

        opener.Opened.Should().ContainSingle();
        opener.Opened[0].FullPath.Should().Be(Path.Combine(dir, "src", "foo.cs"));
        (opener.Opened[0].Line, opener.Opened[0].Column).Should().Be((12, 5));
        h.Writes.Should().BeEmpty();
    });

    [AvaloniaFact]
    public void PrimaryClick_MissingFile_ShowsToast_DoesNotOpen_DashedUnderline() => WithTempRepo(dir =>
    {
        using var h = new ViewHarness(LinksOnly);
        var opener = new FakeOpener();
        h.View.FileLinkOpener = opener;
        h.Session.WorkingDirectory = dir;
        h.Feed(ViewHarness.HideCursor + "see src/missing.cs");
        h.Frame();

        var pt = h.CellCenter(0, 8);
        h.View.HandleMouseMoveAt(pt, Primary);
        h.View.HoveredFileLink!.Target!.Exists.Should().BeFalse();
        var f = h.Frame();
        Enumerable.Range(0, f.DecorationCount).Select(i => f.Decorations[i]).Should().Contain(r => r.Kind == RectKind.DashedUnderline);
        h.View.HandleLeftButtonDown(pt, 1, Primary);

        opener.Opened.Should().BeEmpty();
        h.View.LastToast.Should().Be("File not found: " + Path.Combine(dir, "src", "missing.cs"));
    });

    [AvaloniaFact]
    public void FileLinksOff_NoPathHover()
    {
        using var h = new ViewHarness(BlockOptions.Off);
        h.Session.WorkingDirectory = Path.GetTempPath();
        h.Feed(ViewHarness.HideCursor + "see src/foo.cs");
        h.Frame();
        h.View.HandleMouseMoveAt(h.CellCenter(0, 6), Primary);
        h.View.HoveredFileLink.Should().BeNull();
    }

    [AvaloniaFact]
    public void PrimaryHoverAndClick_Url_OpensWithTheUrlOpener()
    {
        using var h = new ViewHarness(LinksOnly);
        var urls = new FakeUrlOpener();
        h.View.UrlOpener = urls;
        h.Feed(ViewHarness.HideCursor + "docs: https://example.com/a?b=1, more");
        h.Frame();

        var pt = h.CellCenter(0, 12);
        h.View.HandleMouseMoveAt(pt, Primary);
        h.View.HoveredUrl.Should().Be("https://example.com/a?b=1");
        var f = h.Frame();
        Enumerable.Range(0, f.DecorationCount).Select(i => f.Decorations[i]).Should().Contain(r => r.Kind == RectKind.Underline && r.Col == 6);

        h.View.HandleLeftButtonDown(pt, 1, Primary);
        urls.Opened.Should().Equal("https://example.com/a?b=1");

        // Releasing the modifier (a move without it) ends the hover.
        h.View.HandleMouseMoveAt(pt);
        h.View.HoveredUrl.Should().BeNull();
    }

    [AvaloniaFact]
    public void SystemUrlOpener_NeverUsesAShell_OnMacAndLinux()
    {
        var psi = SystemUrlOpener.StartInfo("https://example.com/x y");
        if (OperatingSystem.IsWindows())
        {
            psi.UseShellExecute.Should().BeTrue("Windows opens the URL with its default browser");
            psi.FileName.Should().Be("https://example.com/x y");
        }
        else
        {
            psi.UseShellExecute.Should().BeFalse();
            psi.ArgumentList.Should().Equal("https://example.com/x y");
        }
        new SystemUrlOpener().Open("javascript:alert(1)").Should().NotBeNull("only http/https/ftp/file links open");
    }
}
