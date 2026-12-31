using System.Text;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>File path detection, resolution and the opener command builder (Ctrl+click on paths).</summary>
public class FilePathDetectorTests
{
    private static FilePathMatch Single(string row) => FilePathDetector.FindPaths(row).Should().ContainSingle().Subject;

    [Theory]
    [InlineData(@"open C:\src\app\Foo.cs now", @"C:\src\app\Foo.cs", null, null)]
    [InlineData("open C:/src/app/Foo.cs now", "C:/src/app/Foo.cs", null, null)]
    [InlineData("at /c/Users/me/x.py:3:7", "/c/Users/me/x.py", 3, 7)]
    [InlineData("edit src/foo.cs", "src/foo.cs", null, null)]
    [InlineData(@"edit src\foo.cs", @"src\foo.cs", null, null)]
    [InlineData("foo.py:12", "foo.py", 12, null)]
    [InlineData("foo.ts:12:5: error TS2304", "foo.ts", 12, 5)]
    [InlineData(@"C:\repo\Foo.cs(12,5): error CS1002: ; expected", @"C:\repo\Foo.cs", 12, 5)]
    [InlineData("Foo.cs(7): warning", "Foo.cs", 7, null)]
    [InlineData(@"   at Foo.Bar() in C:\repo\Foo.cs:line 42", @"C:\repo\Foo.cs", 42, null)]
    [InlineData("run ./build.sh", "./build.sh", null, null)]
    [InlineData("see ../docs/readme.md", "../docs/readme.md", null, null)]
    [InlineData("notes in ~/notes.md", "~/notes.md", null, null)]
    [InlineData("ls /usr/local/bin/", "/usr/local/bin/", null, null)]
    public void Detects_PathAndLineColumn(string row, string path, int? line, int? col)
    {
        var m = Single(row);
        m.Path.Should().Be(path);
        m.Line.Should().Be(line);
        m.Column.Should().Be(col);
        m.StartCol.Should().Be(row.IndexOf(path, StringComparison.Ordinal));
    }

    [Fact]
    public void Suffix_IsPartOfTheUnderlinedRange()
    {
        const string row = @"C:\repo\Foo.cs(12,5): error";
        Single(row).EndCol.Should().Be(row.IndexOf(')'));
        const string row2 = "foo.ts:12:5: x";
        Single(row2).EndCol.Should().Be(row2.IndexOf(": x", StringComparison.Ordinal) - 1);
    }

    [Theory]
    [InlineData("see src/foo.cs.", "src/foo.cs")]
    [InlineData("(src/foo.cs)", "src/foo.cs")]
    [InlineData("'foo.py',", "foo.py")]
    [InlineData("\"C:\\a\\b.txt\";", "C:\\a\\b.txt")]
    [InlineData("in foo.cs:", "foo.cs")]
    [InlineData("files: a/b/c.json!", "a/b/c.json")]
    public void TrailingPunctuation_IsNotPartOfThePath(string row, string path)
    {
        var m = Single(row);
        m.Path.Should().Be(path);
        m.Line.Should().BeNull();
        m.EndCol.Should().Be(row.IndexOf(path, StringComparison.Ordinal) + path.Length - 1);
    }

    [Theory]
    [InlineData("https://example.com/a/b.cs")]
    [InlineData("see https://github.com/org/repo/blob/main/src/x.cs#L10 for details")]
    [InlineData("and/or e.g. i.e. 3.14 v1.2.3 12:30:45")]
    [InlineData("")]
    public void NonPaths_AreIgnored(string row) => FilePathDetector.FindPaths(row).Should().BeEmpty();

    [Fact]
    public void WideCharacters_ColumnsAreCells_AndPlaceholderIsRemoved()
    {
        using var s = new TerminalSession("p", 40, 3);
        s.FeedOutput(Encoding.UTF8.GetBytes("日本 docs/日本.md:3"));
        var row = UrlDetector.GetRowText(s.Buffer, 0);

        var m = Single(row);
        m.StartCol.Should().Be(5, "two wide chars (4 cells) and a space come first");
        m.Path.Should().Be("docs/日本.md");
        m.Line.Should().Be(3);
        m.EndCol.Should().Be(5 + 5 + 4 + 3 + 2 - 1, "docs/ (5) + 日本 (4 cells) + .md (3) + :3 (2)");
    }

    [Fact]
    public void FindAt_ReturnsThePathUnderTheColumn()
    {
        const string row = "a.cs and b.py";
        FilePathDetector.FindAt(row, 1)!.Path.Should().Be("a.cs");
        FilePathDetector.FindAt(row, 10)!.Path.Should().Be("b.py");
        FilePathDetector.FindAt(row, 6).Should().BeNull();
    }

    [Theory]
    [InlineData("src/foo.cs", @"C:\work\repo", @"C:\work\repo\src\foo.cs")]
    [InlineData(@"..\lib\a.cs", @"C:\work\repo", @"C:\work\lib\a.cs")]
    [InlineData("src/foo.cs", "/c/work/repo", @"C:\work\repo\src\foo.cs")]
    [InlineData("/c/Users/me/x.py", null, @"C:\Users\me\x.py")]
    [InlineData("/mnt/d/data/x.csv", null, @"D:\data\x.csv")]
    [InlineData("C:/a/b.cs", null, @"C:\a\b.cs")]
    [InlineData("/usr/bin/env", @"D:\w", @"D:\usr\bin\env")]
    [InlineData("~/notes.md", null, @"C:\Users\test\notes.md")]
    [InlineData("./src/", @"C:\r", @"C:\r\src")]
    [Trait("OS", "Windows")]
    public void Resolve_AgainstWorkingDirectory(string path, string? cwd, string expected)
    {
        if (!OperatingSystem.IsWindows()) return; // Windows paths (drive letters, Git Bash/WSL forms)
        FilePathDetector.Resolve(path, cwd, homeDirectory: @"C:\Users\test").Should().Be(expected);
    }

    [Theory]
    [InlineData("src/foo.cs", "/Users/me/repo", "/Users/me/repo/src/foo.cs")]
    [InlineData("../lib/a.cs", "/home/me/repo/", "/home/me/lib/a.cs")]
    [InlineData("/usr/bin/env", "/home/me", "/usr/bin/env")]
    [InlineData("/c/Users/me/x.py", null, "/c/Users/me/x.py")]
    [InlineData("~/notes.md", null, "/home/test/notes.md")]
    [InlineData("./src/", "/r", "/r/src")]
    [InlineData("a/./b/../c.txt", "/w", "/w/a/c.txt")]
    public void Resolve_Unix_KeepsPosixPaths(string path, string? cwd, string expected)
    {
        FilePathDetector.Resolve(path, cwd, homeDirectory: "/home/test", os: ShepherdTerm.Core.Platform.OsKind.Linux).Should().Be(expected);
        FilePathDetector.Resolve(path, cwd, homeDirectory: "/home/test", os: ShepherdTerm.Core.Platform.OsKind.MacOS).Should().Be(expected);
    }

    [Fact]
    public void Resolve_Unix_RelativeWithoutAbsoluteCwd_IsNull()
    {
        FilePathDetector.Resolve("src/foo.cs", null, os: ShepherdTerm.Core.Platform.OsKind.Linux).Should().BeNull();
        FilePathDetector.Resolve("src/foo.cs", "relative", os: ShepherdTerm.Core.Platform.OsKind.Linux).Should().BeNull();
    }

    [Fact]
    public void ResolveTarget_Unix_ReportsExistence()
    {
        var match = new FilePathMatch(0, 9, "src/a.cs", 4, 2);
        FilePathDetector.ResolveTarget(match, "/r", p => p == "/r/src/a.cs", _ => false, os: ShepherdTerm.Core.Platform.OsKind.MacOS)
            .Should().Be(new FileLinkTarget("/r/src/a.cs", 4, 2, Exists: true, IsDirectory: false));
    }

    [Theory]
    [InlineData("src/foo.cs", null)]
    [InlineData("src/foo.cs", "relative/dir")]
    public void Resolve_RelativeWithoutKnownDirectory_IsNull(string path, string? cwd) =>
        FilePathDetector.Resolve(path, cwd).Should().BeNull();

    [Fact]
    [Trait("OS", "Windows")]
    public void ResolveTarget_ReportsExistence()
    {
        if (!OperatingSystem.IsWindows()) return; // Windows paths (drive letters, Git Bash/WSL forms)
        var match = new FilePathMatch(0, 9, "src/a.cs", 4, 2);
        var file = FilePathDetector.ResolveTarget(match, @"C:\r", p => p == @"C:\r\src\a.cs", _ => false)!;
        file.Should().Be(new FileLinkTarget(@"C:\r\src\a.cs", 4, 2, Exists: true, IsDirectory: false));

        var dir = FilePathDetector.ResolveTarget(new FilePathMatch(0, 3, "src/", null, null), @"C:\r", _ => false, p => p == @"C:\r\src")!;
        dir.IsDirectory.Should().BeTrue();
        dir.Exists.Should().BeTrue();

        FilePathDetector.ResolveTarget(match, @"C:\r", _ => false, _ => false)!.Exists.Should().BeFalse();
    }
}

public class FileOpenerCommandTests
{
    private static readonly FileLinkTarget Target = new(@"C:\repo\src\Foo.cs", 12, 5, true, false);

    private static Func<string, string?> OnPath(params (string Name, string Path)[] entries) =>
        name => entries.FirstOrDefault(e => e.Name == name).Path;

    [Fact]
    [Trait("OS", "Windows")]
    public void VSCode_UsesTheRealExeNextToTheCmdShim_WithGotoArgument()
    {
        if (!OperatingSystem.IsWindows()) return; // the .cmd shim to Code.exe lookup works on Windows paths
        var cmd = FileOpenerCommandBuilder.Build(FileOpenerModes.VSCode, null, Target,
            OnPath(("code", @"C:\VS Code\bin\code.cmd")), p => p == @"C:\VS Code\Code.exe")!;

        cmd.FileName.Should().Be(@"C:\VS Code\Code.exe");
        cmd.Arguments.Should().Equal("-g", @"C:\repo\src\Foo.cs:12:5");
        cmd.UseShellExecute.Should().BeFalse();
    }

    [Fact]
    public void VSCode_WithoutLine_PassesJustThePath()
    {
        var cmd = FileOpenerCommandBuilder.Build(FileOpenerModes.VSCode, null, Target with { Line = null, Column = null },
            OnPath(("code", @"C:\bin\code.exe")), _ => false)!;
        cmd.FileName.Should().Be(@"C:\bin\code.exe");
        cmd.Arguments.Should().Equal("-g", @"C:\repo\src\Foo.cs");
    }

    [Fact]
    public void Auto_WithoutCode_FallsBackToTheDefaultApp()
    {
        var cmd = FileOpenerCommandBuilder.Build(FileOpenerModes.Auto, null, Target, _ => null, _ => false, ShepherdTerm.Core.Platform.OsKind.Windows)!;
        cmd.FileName.Should().Be(Target.FullPath);
        cmd.Arguments.Should().BeEmpty();
        cmd.UseShellExecute.Should().BeTrue();
    }

    [Fact]
    [Trait("OS", "Windows")]
    public void Cursor_FindsCursorExeAboveItsShim()
    {
        if (!OperatingSystem.IsWindows()) return; // the .cmd shim to Code.exe lookup works on Windows paths
        var cmd = FileOpenerCommandBuilder.Build(FileOpenerModes.Cursor, null, Target,
            OnPath(("cursor", @"C:\Cursor\resources\app\bin\cursor.cmd")), p => p == @"C:\Cursor\Cursor.exe")!;
        cmd.FileName.Should().Be(@"C:\Cursor\Cursor.exe");
        cmd.Arguments.Should().Equal("-g", @"C:\repo\src\Foo.cs:12:5");
    }

    [Fact]
    public void System_OpensDocumentsWithShellExecute_ButOnlySelectsExecutables()
    {
        FileOpenerCommandBuilder.Build(FileOpenerModes.System, null, Target, os: ShepherdTerm.Core.Platform.OsKind.Windows)!.UseShellExecute.Should().BeTrue();

        var exe = FileOpenerCommandBuilder.Build(FileOpenerModes.System, null, Target with { FullPath = @"C:\Downloads\setup.exe" }, os: ShepherdTerm.Core.Platform.OsKind.Windows)!;
        exe.FileName.Should().Be("explorer.exe");
        exe.Arguments.Should().Equal("/select,", @"C:\Downloads\setup.exe");
        exe.UseShellExecute.Should().BeFalse("an executable is never run by a click");
    }

    [Fact]
    public void Directory_OpensExplorer()
    {
        var cmd = FileOpenerCommandBuilder.Build(FileOpenerModes.VSCode, null, new FileLinkTarget(@"C:\repo\src", null, null, true, true),
            os: ShepherdTerm.Core.Platform.OsKind.Windows)!;
        cmd.FileName.Should().Be("explorer.exe");
        cmd.Arguments.Should().Equal(@"C:\repo\src");
    }

    [Fact]
    public void Custom_SplitsTheTemplateFirst_ThenSubstitutes()
    {
        var cmd = FileOpenerCommandBuilder.Build(FileOpenerModes.Custom,
            "\"C:\\Program Files\\Notepad++\\notepad++.exe\" -n{line} -c{col} {file}", Target)!;
        cmd.FileName.Should().Be(@"C:\Program Files\Notepad++\notepad++.exe");
        cmd.Arguments.Should().Equal("-n12", "-c5", @"C:\repo\src\Foo.cs");
        cmd.UseShellExecute.Should().BeFalse();
    }

    [Fact]
    public void Custom_WithoutFilePlaceholder_AppendsThePath()
    {
        var cmd = FileOpenerCommandBuilder.Build(FileOpenerModes.Custom, "subl", Target)!;
        cmd.Arguments.Should().Equal(@"C:\repo\src\Foo.cs");
    }

    [Fact]
    public void Custom_PlaceholderInTheExecutable_IsRefused() =>
        FileOpenerCommandBuilder.Build(FileOpenerModes.Custom, "{file} --x", Target).Should().BeNull();

    [Theory]
    [InlineData(@"C:\repo\a & calc.exe & b.cs")]
    [InlineData(@"C:\repo\x"" --new-window ""y.cs")]
    [InlineData(@"C:\repo\$(rm -rf).cs")]
    public void TerminalText_StaysOneArgument_NoInjection(string path)
    {
        var target = Target with { FullPath = path, Line = 3, Column = null };

        var custom = FileOpenerCommandBuilder.Build(FileOpenerModes.Custom, "ed.exe --goto {file}:{line}", target)!;
        custom.Arguments.Should().Equal("--goto", path + ":3");
        var psi = custom.ToStartInfo();
        psi.ArgumentList.Should().Equal("--goto", path + ":3");
        psi.UseShellExecute.Should().BeFalse();

        var code = FileOpenerCommandBuilder.Build(FileOpenerModes.VSCode, null, target, OnPath(("code", @"C:\c\code.exe")), _ => false)!;
        code.Arguments.Should().Equal("-g", path + ":3");
    }

    [Fact]
    public void BatchFileOpener_WithCmdMetacharacters_IsRefused()
    {
        var target = Target with { FullPath = @"C:\repo\a&calc.cs" };
        FileOpenerCommandBuilder.Build(FileOpenerModes.Custom, @"C:\tools\open.cmd {file}", target).Should().BeNull();

        // VS Code reachable only through code.cmd: fall back to the default app instead of cmd.exe parsing.
        var cmd = FileOpenerCommandBuilder.Build(FileOpenerModes.VSCode, null, target, OnPath(("code", @"C:\c\bin\code.cmd")), _ => false,
            ShepherdTerm.Core.Platform.OsKind.Windows)!;
        cmd.UseShellExecute.Should().BeTrue();
        cmd.FileName.Should().Be(target.FullPath);

        // Safe paths may use the shim.
        FileOpenerCommandBuilder.Build(FileOpenerModes.VSCode, null, Target, OnPath(("code", @"C:\c\bin\code.cmd")), _ => false,
                ShepherdTerm.Core.Platform.OsKind.Windows)!
            .FileName.Should().Be(@"C:\c\bin\code.cmd");
    }

    [Fact]
    public void SplitTemplate_HonoursQuotes()
    {
        FileOpenerCommandBuilder.SplitTemplate("  \"C:\\a b\\x.exe\"  -n{line}   \"{file}\" ")
            .Should().Equal(@"C:\a b\x.exe", "-n{line}", "{file}");
    }
}
