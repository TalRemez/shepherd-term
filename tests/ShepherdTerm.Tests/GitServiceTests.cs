using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>GitService tests using fake .git layouts under %TEMP%.</summary>
public class GitServiceTests
{
    [Fact]
    public void GetBranch_NullOrEmpty_ReturnsNull()
    {
        GitService.GetBranch(null).Should().BeNull();
        GitService.GetBranch("").Should().BeNull();
        GitService.GetRemoteUrl(null).Should().BeNull();
    }

    [Fact]
    public void GetBranch_ReadsHeadRef()
    {
        using var tmp = new TempDir();
        tmp.File(".git/HEAD", "ref: refs/heads/feature/x-1\n");
        GitService.GetBranch(tmp.Path).Should().Be("feature/x-1");
    }

    [Fact]
    public void GetBranch_FromNestedSubdirectory_WalksUp()
    {
        using var tmp = new TempDir();
        tmp.File(".git/HEAD", "ref: refs/heads/main\n");
        var nested = Path.Combine(tmp.Path, "a", "b", "c");
        Directory.CreateDirectory(nested);
        GitService.GetBranch(nested).Should().Be("main");
    }

    [Fact]
    public void GetBranch_DetachedHead_ReturnsShortSha()
    {
        using var tmp = new TempDir();
        tmp.File(".git/HEAD", "0123456789abcdef0123456789abcdef01234567\n");
        GitService.GetBranch(tmp.Path).Should().Be("0123456");
    }

    [Fact]
    public void GetBranch_WorktreeGitFile_RelativeGitdir()
    {
        using var tmp = new TempDir();
        tmp.File("real/worktrees/wt/HEAD", "ref: refs/heads/wt-branch\n");
        tmp.File("checkout/.git", "gitdir: ../real/worktrees/wt\n");
        GitService.GetBranch(Path.Combine(tmp.Path, "checkout")).Should().Be("wt-branch");
    }

    [Fact]
    public void GetBranch_WorktreeGitFile_AbsoluteGitdir()
    {
        using var tmp = new TempDir();
        var gitdir = Path.Combine(tmp.Path, "real", "wt");
        tmp.File("real/wt/HEAD", "ref: refs/heads/abs\n");
        tmp.File("checkout/.git", "gitdir: " + gitdir + "\n");
        GitService.GetBranch(Path.Combine(tmp.Path, "checkout")).Should().Be("abs");
    }

    [Fact]
    public void GetBranch_InnermostRepoWins()
    {
        using var tmp = new TempDir();
        tmp.File(".git/HEAD", "ref: refs/heads/outer\n");
        tmp.File("sub/.git/HEAD", "ref: refs/heads/inner\n");
        GitService.GetBranch(Path.Combine(tmp.Path, "sub")).Should().Be("inner");
    }
}
