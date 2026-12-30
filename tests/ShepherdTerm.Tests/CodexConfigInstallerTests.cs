using ShepherdTerm.Core.Services.Integration;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary><see cref="CodexConfigInstaller"/> (line-based config.toml edit) on temp files only.</summary>
public sealed class CodexConfigInstallerTests : IDisposable
{
    private const string Exe = @"C:\Users\me\AppData\Local\Programs\ShepherdTerm\sterm.exe";
    private const string Line = "notify = [\"C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe\", \"hook\", \"--agent\", \"codex\"]";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sterm-test-codex-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public CodexConfigInstallerTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "config.toml");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private CodexConfigInstaller Installer() => new(_path, () => new DateTime(2026, 12, 29, 12, 0, 0));

    [Fact]
    public void Install_FreshFile_WritesTheNotifyLine()
    {
        Installer().Install(Exe).Success.Should().BeTrue();
        File.ReadAllText(_path).Should().Be(Line + "\n");
        Installer().GetStatus(Exe).State.Should().Be(CodexNotifyState.Installed);
    }

    [Fact]
    public void Install_GoesBeforeTheFirstTable_AndKeepsEverythingElse()
    {
        const string original = "model = \"o3\"\r\napproval_policy = \"never\"\r\n\r\n# my profiles\r\n[profiles.fast]\r\nmodel = \"mini\"\r\nnotify_me = true\r\n";
        File.WriteAllText(_path, original);

        Installer().Install(Exe).Changed.Should().BeTrue();

        File.ReadAllText(_path).Should().Be(
            "model = \"o3\"\r\napproval_policy = \"never\"\r\n" + Line + "\r\n\r\n# my profiles\r\n[profiles.fast]\r\nmodel = \"mini\"\r\nnotify_me = true\r\n");
        File.ReadAllText(_path + ".sterm-bak-20261229-120000").Should().Be(original);
    }

    [Fact]
    public void Install_Twice_IsIdempotent()
    {
        File.WriteAllText(_path, "model = \"o3\"\n");
        Installer().Install(Exe);
        var first = File.ReadAllText(_path);
        var second = Installer().Install(Exe);
        second.Changed.Should().BeFalse();
        File.ReadAllText(_path).Should().Be(first);
    }

    [Fact]
    public void Repair_ReplacesAnotherStermPath()
    {
        File.WriteAllText(_path, "notify = [\"D:/old/sterm.exe\", \"hook\", \"--agent\", \"codex\"]\nmodel = \"o3\"\n");
        var status = Installer().GetStatus(Exe);
        status.State.Should().Be(CodexNotifyState.DifferentPath);
        status.OtherPath.Should().Be("D:/old/sterm.exe");

        Installer().Install(Exe).Changed.Should().BeTrue();

        File.ReadAllText(_path).Should().Be(Line + "\nmodel = \"o3\"\n");
    }

    [Fact]
    public void AnotherNotifyProgram_IsLeftAlone()
    {
        const string original = "notify = [\"python\", \"notify.py\"]\n";
        File.WriteAllText(_path, original);
        Installer().GetStatus(Exe).State.Should().Be(CodexNotifyState.Custom);
        Installer().Install(Exe).Success.Should().BeFalse();
        Installer().Remove().Changed.Should().BeFalse();
        File.ReadAllText(_path).Should().Be(original);
    }

    [Fact]
    public void NotifyInsideATable_IsNotTheTopLevelOne()
    {
        File.WriteAllText(_path, "[profiles.x]\nnotify = [\"python\", \"n.py\"]\n");
        Installer().GetStatus(Exe).State.Should().Be(CodexNotifyState.NotInstalled);
        Installer().Install(Exe);
        File.ReadAllText(_path).Should().StartWith(Line + "\n\n[profiles.x]\n");
    }

    [Theory]
    [InlineData("notify = [\n  \"sterm.exe\",\n  \"hook\",\n]\n")]
    [InlineData("instructions = \"\"\"\n[not a table]\n\"\"\"\n")]
    [InlineData("x = [1, 2\n")]
    public void UnusualShapes_AreRefused_WithoutWriting(string original)
    {
        File.WriteAllText(_path, original);
        Installer().GetStatus(Exe).State.Should().Be(CodexNotifyState.Unreadable);
        Installer().Install(Exe).Success.Should().BeFalse();
        File.ReadAllText(_path).Should().Be(original);
        Directory.GetFiles(_dir).Should().ContainSingle();
    }

    [Fact]
    public void MultiLineArrayBeforeTables_IsSkippedCorrectly()
    {
        File.WriteAllText(_path, "trusted = [\n  [\"a\", \"b\"],\n  [\"c\"]\n]\n[tbl]\nk = 1\n");
        Installer().Install(Exe).Success.Should().BeTrue();
        File.ReadAllText(_path).Should().Be("trusted = [\n  [\"a\", \"b\"],\n  [\"c\"]\n]\n" + Line + "\n\n[tbl]\nk = 1\n");
    }

    [Fact]
    public void Remove_RemovesOnlyTheShepherdTermLine()
    {
        File.WriteAllText(_path, "model = \"o3\"\n" + Line + "  # Shepherd Term\n[tbl]\nk = 1\n");
        Installer().Remove().Changed.Should().BeTrue();
        File.ReadAllText(_path).Should().Be("model = \"o3\"\n[tbl]\nk = 1\n");
    }
}
