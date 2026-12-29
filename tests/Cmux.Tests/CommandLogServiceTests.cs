using Cmux.Core.Models;
using Cmux.Core.Services;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

/// <summary>
/// CommandLogService's constructor scrubs/deletes files under the REAL %LOCALAPPDATA%\cmux\logs
/// (static readonly path), so it is never constructed here. Instances are created without running
/// the constructor and only code paths that never persist (no command completion) are exercised.
/// </summary>
public class CommandLogServiceTests
{
    private static CommandLogService NewService() =>
        Priv.Uninitialized<CommandLogService>(
            ("_log", new List<CommandLogEntry>()),
            ("_lock", new object()),
            ("_activeCommands", new Dictionary<string, CommandLogEntry>()),
            // Mark retention sweep as done today so nothing tries to sweep the real directory.
            ("_lastRetentionSweepDate", (DateOnly?)DateOnly.FromDateTime(DateTime.Today)),
            ("_lastTranscriptRetentionSweepDate", (DateOnly?)DateOnly.FromDateTime(DateTime.Today)));

    private static List<CommandLogEntry> LogOf(CommandLogService s) => Priv.GetField<List<CommandLogEntry>>(s, "_log");

    private static string? Sanitize(string? cmd) => NewService().SanitizeCommandForStorage(cmd);

    private static bool LooksSecret(string s) => (bool)Priv.InvokeStatic(typeof(CommandLogService), "LooksLikeSecretInput", s)!;

    private static int? ExitCode(string? s) => (int?)Priv.InvokeStatic(typeof(CommandLogService), "ParseExitCode", s);

    // ── SanitizeCommandForStorage ──────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Sanitize_Blank_ReturnsNull(string? input) => Sanitize(input).Should().BeNull();

    [Fact]
    public void Sanitize_TrimsWhitespace() => Sanitize("  git status  ").Should().Be("git status");

    [Theory]
    [InlineData("export GITHUB_TOKEN=ghp_abc123", "export GITHUB_TOKEN=[REDACTED]")]
    [InlineData("set DB_PASSWORD=\"hunter 2\"", "set DB_PASSWORD=[REDACTED]")]
    [InlineData("$env:OPENAI_API_KEY = 'sk-xyz'", "$env:OPENAI_API_KEY = [REDACTED]")]
    [InlineData("AWS_SECRET_ACCESS_KEY=abc aws s3 ls", "AWS_SECRET_ACCESS_KEY=[REDACTED] aws s3 ls")]
    public void Sanitize_RedactsSecretEnvAssignments(string input, string expected) =>
        Sanitize(input).Should().Be(expected);

    [Theory]
    [InlineData("mysql --password=s3cret -u root", "mysql --password=[REDACTED] -u root")]
    [InlineData("gh auth login --token abc123", "gh auth login --token [REDACTED]")]
    [InlineData("tool --api-key \"a b c\" run", "tool --api-key [REDACTED] run")]
    [InlineData("cli -token xyz", "cli -token [REDACTED]")]
    public void Sanitize_RedactsSecretFlags(string input, string expected) =>
        Sanitize(input).Should().Be(expected);

    [Fact]
    public void Sanitize_RedactsUriCredentials() =>
        Sanitize("git clone https://bob:pa55w0rd@github.com/org/repo.git")
            .Should().Be("git clone https://bob:[REDACTED]@github.com/org/repo.git");

    [Fact]
    public void Sanitize_LeavesUriWithoutPasswordAlone() =>
        Sanitize("git clone https://github.com/org/repo.git").Should().Be("git clone https://github.com/org/repo.git");

    [Fact]
    public void Sanitize_TruncatesTo4096Chars()
    {
        var cmd = "echo " + new string('x', 5000);
        Sanitize(cmd)!.Length.Should().Be(4096);
    }

    [Theory]
    [InlineData("hunter2!")]
    [InlineData("P@ssw0rd123")]
    [InlineData("mytoken")]
    public void Sanitize_LoneSecretLikeToken_IsDropped(string input) => Sanitize(input).Should().BeNull();

    [Theory]
    [InlineData("ls")]
    [InlineData("dotnet")]
    [InlineData("whoami")]
    [InlineData("./build.sh")]
    [InlineData("C:\\tools\\x1.exe")]
    [InlineData("git status")]
    public void Sanitize_OrdinaryCommands_AreKept(string input) => Sanitize(input).Should().Be(input);

    [Theory]
    [Trait("Status", "KnownBug")]
    [InlineData("Get-Process")]
    [InlineData("Get-ChildItem")]
    [InlineData("docker-compose")]
    [InlineData("python3.11")]
    [InlineData("pip3.12")]
    public void Sanitize_SingleWordCommandsWithDashOrDigit_AreKept(string input)
    {
        // BUG: LooksLikeSecretInput treats any 6+ char single token with a letter and a digit/symbol as a
        // password, so common commands like Get-Process / docker-compose are silently never logged.
        Sanitize(input).Should().Be(input);
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void Sanitize_FileNameContainingDashSecret_NotRedacted()
    {
        // BUG: SecretFlagRegex has no left word boundary, so "my-secret notes.txt" is treated as flag "-secret".
        Sanitize("cat my-secret notes.txt").Should().Be("cat my-secret notes.txt");
    }

    [Fact]
    public void LooksLikeSecretInput_CommandsWithSpacesNeverSecret()
    {
        LooksSecret("echo P@ssw0rd123").Should().BeFalse();
        LooksSecret("password").Should().BeTrue();
        LooksSecret("abc").Should().BeFalse();
    }

    // ── ParseExitCode ──────────────────────────────────────────────────

    [Theory]
    [InlineData("0", 0)]
    [InlineData(" 127 ", 127)]
    [InlineData("-1", -1)]
    [InlineData("D;2", 2)]
    [InlineData("foo;bar;130", 130)]
    public void ParseExitCode_Valid(string payload, int expected) => ExitCode(payload).Should().Be(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1;abc")]
    public void ParseExitCode_Invalid_ReturnsNull(string? payload) => ExitCode(payload).Should().BeNull();

    // ── Filename helpers ───────────────────────────────────────────────

    [Theory]
    [InlineData(null, "snapshot")]
    [InlineData("  ", "snapshot")]
    [InlineData("On Close!!", "on-close")]
    [InlineData("--clear--", "clear")]
    [InlineData("a  /\\ b", "a-b")]
    [InlineData("???", "snapshot")]
    public void SanitizeFileNameSegment(string? input, string expected) =>
        Priv.InvokeStatic(typeof(CommandLogService), "SanitizeFileNameSegment", input).Should().Be(expected);

    [Theory]
    [InlineData(null, "na")]
    [InlineData("", "na")]
    [InlineData("abc", "abc")]
    [InlineData("0123456789abcdef", "01234567")]
    public void ShortId(string? input, string expected) =>
        Priv.InvokeStatic(typeof(CommandLogService), "ShortId", input).Should().Be(expected);

    // ── Transcript metadata parsing (temp files only) ──────────────────

    [Fact]
    public void ParseTranscriptMetadata_ReadsHeader()
    {
        using var tmp = new TempDir();
        var path = tmp.File("t.log", string.Join("\n",
            "# cmux terminal transcript",
            "# captured-at: 2026-03-04T05:06:07.0000000",
            "# workspace-id: ws1",
            "# surface-id: sf1",
            "# pane-id: p1",
            "# reason: close",
            "# working-directory: C:\\work:dir",
            "",
            "hello"));

        var entry = (TerminalTranscriptEntry)Priv.InvokeStatic(typeof(CommandLogService), "ParseTranscriptMetadata", path)!;
        entry.WorkspaceId.Should().Be("ws1");
        entry.SurfaceId.Should().Be("sf1");
        entry.PaneId.Should().Be("p1");
        entry.Reason.Should().Be("close");
        entry.WorkingDirectory.Should().Be("C:\\work:dir");
        entry.CapturedAt.Should().Be(new DateTime(2026, 3, 4, 5, 6, 7));
        entry.FileName.Should().Be("t.log");
        entry.SizeBytes.Should().BeGreaterThan(0);
    }

    [Fact]
    public void ParseTranscriptMetadata_NoHeader_UsesDefaults()
    {
        using var tmp = new TempDir();
        var path = tmp.File("t.log", "just output\n# not a header");
        var entry = (TerminalTranscriptEntry)Priv.InvokeStatic(typeof(CommandLogService), "ParseTranscriptMetadata", path)!;
        entry.Reason.Should().Be("snapshot");
        entry.WorkspaceId.Should().BeEmpty();
        entry.WorkingDirectory.Should().BeNull();
    }

    [Fact]
    public void ParseTranscriptMetadata_DashWorkingDirectory_IsNull()
    {
        using var tmp = new TempDir();
        var path = tmp.File("t.log", "# working-directory: -\n# captured-at: garbage\n");
        var entry = (TerminalTranscriptEntry)Priv.InvokeStatic(typeof(CommandLogService), "ParseTranscriptMetadata", path)!;
        entry.WorkingDirectory.Should().BeNull();
        entry.CapturedAt.Should().Be(new FileInfo(path).LastWriteTime);
    }

    [Fact]
    public void ParseTranscriptMetadata_MissingFile_ReturnsNull()
    {
        Priv.InvokeStatic(typeof(CommandLogService), "ParseTranscriptMetadata", Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log"))
            .Should().BeNull();
    }

    [Fact]
    public void LoadTerminalTranscriptContent_StripsHeaderAndRedacts()
    {
        using var tmp = new TempDir();
        var path = tmp.File("t.log", "# a: b\n# c: d\n\n\nline1\nexport API_TOKEN=xyz\n");
        var content = NewService().LoadTerminalTranscriptContent(path);
        content.Should().StartWith("line1");
        content.Should().Contain("API_TOKEN=[REDACTED]");
        content.Should().NotContain("# a: b");
    }

    [Fact]
    public void LoadTerminalTranscriptContent_MissingOrBlankPath_ReturnsEmpty()
    {
        var svc = NewService();
        svc.LoadTerminalTranscriptContent("").Should().BeEmpty();
        svc.LoadTerminalTranscriptContent(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log")).Should().BeEmpty();
    }

    // ── In-memory log behaviour (no persistence paths) ─────────────────

    [Fact]
    public void RecordManualCommand_AddsActiveEntryAtTop()
    {
        var svc = NewService();
        int changed = 0;
        svc.LogChanged += () => changed++;

        svc.RecordManualCommandSubmission("p1", "w1", "s1", "  git status ", @"C:\repo");

        svc.Log.Should().ContainSingle();
        var e = svc.Log[0];
        e.Command.Should().Be("git status");
        e.PaneId.Should().Be("p1");
        e.WorkspaceId.Should().Be("w1");
        e.SurfaceId.Should().Be("s1");
        e.WorkingDirectory.Should().Be(@"C:\repo");
        e.CompletedAt.Should().BeNull();
        changed.Should().Be(1);
    }

    [Fact]
    public void RecordManualCommand_DuplicateWhileActive_IsIgnored()
    {
        var svc = NewService();
        svc.RecordManualCommandSubmission("p1", "w", "s", "make", null);
        svc.RecordManualCommandSubmission("p1", "w", "s", "make", null);
        svc.Log.Should().ContainSingle();
    }

    [Fact]
    public void RecordManualCommand_SecretOnly_NotRecorded()
    {
        var svc = NewService();
        int changed = 0;
        svc.LogChanged += () => changed++;
        svc.RecordManualCommandSubmission("p1", "w", "s", "Hunter2!!", null);
        svc.Log.Should().BeEmpty();
        changed.Should().Be(0);
    }

    [Fact]
    public void HandlePromptMarker_B_StartsCommandPerPane()
    {
        var svc = NewService();
        svc.HandlePromptMarker("p1", "w", "s", 'B', "npm test", "C:\\a");
        svc.HandlePromptMarker("p2", "w", "s", 'B', "cargo build", "C:\\b");
        svc.HandlePromptMarker("p1", "w", "s", 'C', null, null);

        svc.Log.Select(e => e.Command).Should().Equal("cargo build", "npm test");
        svc.GetForPane("p1").Should().ContainSingle().Which.Command.Should().Be("npm test");
    }

    [Fact]
    public void HandlePromptMarker_B_SameCommand_FillsMissingCwdOnly()
    {
        var svc = NewService();
        svc.HandlePromptMarker("p1", "w", "s", 'B', "npm test", null);
        svc.HandlePromptMarker("p1", "w", "s", 'B', "npm test", "C:\\late");
        svc.Log.Should().ContainSingle().Which.WorkingDirectory.Should().Be("C:\\late");
    }

    [Fact]
    public void HandlePromptMarker_B_RedactsPayload()
    {
        var svc = NewService();
        svc.HandlePromptMarker("p1", "w", "s", 'B', "curl https://u:pw@host/x", null);
        svc.Log[0].Command.Should().Be("curl https://u:[REDACTED]@host/x");
    }

    [Fact]
    public void HandlePromptMarker_UnknownMarker_IsIgnored()
    {
        var svc = NewService();
        svc.HandlePromptMarker("p1", "w", "s", 'Z', "x", null);
        svc.Log.Should().BeEmpty();
    }

    [Fact]
    public void Search_MatchesCommandOrCwd_CaseInsensitive()
    {
        var svc = NewService();
        svc.HandlePromptMarker("p1", "w", "s", 'B', "git push", @"C:\Projects\Alpha");
        svc.HandlePromptMarker("p2", "w", "s", 'B', "npm ci", @"C:\Projects\Beta");

        svc.Search("GIT").Should().ContainSingle().Which.Command.Should().Be("git push");
        svc.Search("beta").Should().ContainSingle().Which.Command.Should().Be("npm ci");
        svc.Search("projects").Should().HaveCount(2);
        svc.Search("zzz").Should().BeEmpty();
    }

    [Fact]
    public void Search_EmptyQuery_ReturnsAll()
    {
        var svc = NewService();
        svc.HandlePromptMarker("p1", "w", "s", 'B', "git push", null);
        svc.Search("").Should().HaveCount(1);
    }

    [Fact]
    public void ClearInMemory_EmptiesLogAndActive()
    {
        var svc = NewService();
        svc.HandlePromptMarker("p1", "w", "s", 'B', "git push", null);
        svc.ClearInMemory();
        svc.Log.Should().BeEmpty();
        Priv.GetField<Dictionary<string, CommandLogEntry>>(svc, "_activeCommands").Should().BeEmpty();
    }

    [Fact]
    public void Log_ReturnsSnapshotCopy()
    {
        var svc = NewService();
        svc.HandlePromptMarker("p1", "w", "s", 'B', "git push", null);
        var snapshot = svc.Log;
        svc.ClearInMemory();
        snapshot.Should().HaveCount(1);
    }

    [Fact]
    public void TrimLog_CapsAt5000Entries_DroppingOldest()
    {
        var svc = NewService();
        var log = LogOf(svc);
        for (int i = 0; i < 5010; i++)
            log.Add(new CommandLogEntry { Command = "c" + i });
        Priv.Invoke(svc, "TrimLog");
        log.Should().HaveCount(5000);
        log[^1].Command.Should().Be("c4999");
    }

    // ── CommandLogEntry model ──────────────────────────────────────────

    [Fact]
    public void Entry_DurationDisplay_Formats()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string D(TimeSpan d) => new CommandLogEntry { StartedAt = start, CompletedAt = start + d }.DurationDisplay;

        new CommandLogEntry().DurationDisplay.Should().Be("running...");
        D(TimeSpan.FromMilliseconds(250)).Should().Be("250ms");
        D(TimeSpan.FromSeconds(2.5)).Should().Be(2.5.ToString("F1") + "s");
        D(TimeSpan.FromSeconds(125)).Should().Be("2m 5s");
        D(TimeSpan.FromMinutes(135)).Should().Be("2h 15m");
    }

    [Fact]
    public void Entry_StatusIcon_ByExitCode()
    {
        new CommandLogEntry().StatusIcon.Should().Be("\uE916");
        new CommandLogEntry { ExitCode = 0 }.StatusIcon.Should().Be("\uE73E");
        new CommandLogEntry { ExitCode = 2 }.StatusIcon.Should().Be("\uE711");
    }

    [Fact]
    public void Entry_JsonLine_RoundTrip_WithServiceOptions()
    {
        var opts = Priv.GetStaticField<System.Text.Json.JsonSerializerOptions>(typeof(CommandLogService), "JsonOptions");
        var e = new CommandLogEntry { PaneId = "p", Command = "ls", ExitCode = 3, CompletedAt = DateTime.UtcNow };
        var line = System.Text.Json.JsonSerializer.Serialize(e, opts);
        line.Should().NotContain("\n");
        line.Should().Contain("\"command\":\"ls\"");
        var back = System.Text.Json.JsonSerializer.Deserialize<CommandLogEntry>(line, opts)!;
        back.Id.Should().Be(e.Id);
        back.ExitCode.Should().Be(3);
        back.StartedAt.Should().Be(e.StartedAt);
    }
}
