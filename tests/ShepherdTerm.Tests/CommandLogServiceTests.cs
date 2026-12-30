using System.Text.Json;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Every service instance is rooted in a per-test temp directory via the
/// <c>CommandLogService(string logsDirectory)</c> constructor, so nothing here ever touches the
/// real %LOCALAPPDATA%\ShepherdTerm\logs.
/// </summary>
public sealed class CommandLogServiceTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly List<CommandLogService> _services = [];

    private string LogsDir => Path.Combine(_tmp.Path, "logs");

    private CommandLogService NewService(long maxLogFileBytes = CommandLogService.DefaultMaxLogFileBytes)
    {
        var svc = new CommandLogService(LogsDir, maxLogFileBytes);
        _services.Add(svc);
        return svc;
    }

    public void Dispose()
    {
        foreach (var s in _services) s.Dispose();
        _tmp.Dispose();
    }

    private static List<CommandLogEntry> LogOf(CommandLogService s) => Priv.GetField<List<CommandLogEntry>>(s, "_log");

    private string? Sanitize(string? cmd) => NewService().SanitizeCommandForStorage(cmd);

    private static bool LooksSecret(string s) => (bool)Priv.InvokeStatic(typeof(CommandLogService), "LooksLikeSecretInput", s)!;

    private static int? ExitCode(string? s) => (int?)Priv.InvokeStatic(typeof(CommandLogService), "ParseExitCode", s);

    private static JsonSerializerOptions JsonOpts =>
        Priv.GetStaticField<JsonSerializerOptions>(typeof(CommandLogService), "JsonOptions");

    private string TodayFile => Path.Combine(LogsDir, $"{DateTime.Now:yyyy-MM-dd}.jsonl");

    private static string EntryLine(string command, DateTime? startedUtc = null, string? id = null) =>
        JsonSerializer.Serialize(new CommandLogEntry
        {
            Id = id ?? Guid.NewGuid().ToString(),
            PaneId = "p",
            Command = command,
            StartedAt = startedUtc ?? DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
            ExitCode = 0,
        }, JsonOpts);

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
    [InlineData("Get-Process")]
    [InlineData("Get-ChildItem")]
    [InlineData("docker-compose")]
    [InlineData("python3.11")]
    [InlineData("pip3.12")]
    [InlineData("Invoke-WebRequest")]
    [InlineData("ConvertTo-SecureString")]
    [InlineData("x86_64-w64-mingw32-gcc")]
    [InlineData("hunter2")]
    [InlineData("$PSVersionTable")]
    [InlineData("npm.cmd")]
    public void Sanitize_SingleWordCommandsWithDashOrDigit_AreKept(string input)
    {
        // Regression: LooksLikeSecretInput used to treat any 6+ char single token with a letter and a
        // digit/symbol as a password, so common commands like Get-Process were never logged.
        Sanitize(input).Should().Be(input);
    }

    [Theory]
    [InlineData("ghp_abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("github_pat_11ABCDEFG0123456789_abcdefghijklmnop")]
    [InlineData("sk-proj-abcdefghijklmnopqrstuvwxyz012345")]
    [InlineData("xoxb-1234567890-abcdefghij")]
    [InlineData("AKIAIOSFODNN7EXAMPLE")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U")]
    [InlineData("a8F3k2L9d0S8f7G6h5J4k3Q2")]
    [InlineData("Passw0rd")]
    [InlineData("Tr0ub4dor")]
    public void Sanitize_PastedSecretTokens_AreDropped(string input) => Sanitize(input).Should().BeNull();

    [Theory]
    [InlineData("$env:X='y'", "$env:X=[REDACTED]")]
    [InlineData("$env:GITHUB_TOKEN=\"ghp_x\"", "$env:GITHUB_TOKEN=[REDACTED]")]
    [InlineData("FOO=bar", "FOO=[REDACTED]")]
    [InlineData("DB_PASSWORD=hunter2!", "DB_PASSWORD=[REDACTED]")]
    public void Sanitize_BareEnvAssignment_KeepsNameRedactsValue(string input, string expected) =>
        Sanitize(input).Should().Be(expected);

    [Theory]
    [InlineData("cat my-secret notes.txt")]
    [InlineData("vim deploy-token.yaml")]
    [InlineData("ls ./my--password-file other")]
    [InlineData("mkdir -p build/out")]
    [InlineData("ssh -p 2222 host")]
    public void Sanitize_FileNameContainingDashSecret_NotRedacted(string input)
    {
        // Regression: SecretFlagRegex had no left word boundary, so "my-secret notes.txt" was treated as flag "-secret".
        Sanitize(input).Should().Be(input);
    }

    [Theory]
    [InlineData("tool --secret x run", "tool --secret [REDACTED] run")]
    [InlineData("tool --password=x", "tool --password=[REDACTED]")]
    [InlineData("tool --client-secret abc", "tool --client-secret [REDACTED]")]
    [InlineData("--token abc", "--token [REDACTED]")]
    public void Sanitize_RealSecretFlags_StillRedacted(string input, string expected) =>
        Sanitize(input).Should().Be(expected);

    [Theory]
    [InlineData("curl -H \"Authorization: Bearer abcdef0123456789\" https://x", "curl -H \"Authorization: Bearer [REDACTED]\" https://x")]
    [InlineData("echo ghp_abcdefghijklmnopqrstuvwxyz0123456789 | gh auth login --with-token", "echo [REDACTED] | gh auth login --with-token")]
    [InlineData("aws configure set aws_access_key_id AKIAIOSFODNN7EXAMPLE", "aws configure set aws_access_key_id [REDACTED]")]
    public void Sanitize_KnownTokenFormatsInsideCommands_AreRedacted(string input, string expected) =>
        Sanitize(input).Should().Be(expected);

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
            "# Shepherd Term terminal transcript",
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

    // ── Persistence round-trips (temp directory only) ──────────────────

    private static void RunCommand(CommandLogService svc, string pane, string command, int exitCode)
    {
        svc.HandlePromptMarker(pane, "w", "s", 'B', command, @"C:\repo");
        svc.HandlePromptMarker(pane, "w", "s", 'D', exitCode.ToString(), null);
    }

    [Fact]
    public void Constructor_WithDirectory_DoesNotUseRealLocalAppData()
    {
        var svc = NewService();
        svc.GetLogsDirectoryPath().Should().Be(LogsDir);
        svc.GetTerminalTranscriptsDirectoryPath().Should().StartWith(LogsDir);
        Directory.Exists(LogsDir).Should().BeTrue();
    }

    [Fact]
    public void CompletedCommand_IsPersisted_AndReloadedByNewInstance()
    {
        var svc = NewService();
        RunCommand(svc, "p1", "dotnet test", 3);

        File.Exists(TodayFile).Should().BeTrue();
        File.ReadAllLines(TodayFile).Should().ContainSingle();

        var reloaded = NewService();
        var e = reloaded.Log.Should().ContainSingle().Subject;
        e.Command.Should().Be("dotnet test");
        e.ExitCode.Should().Be(3);
        e.CompletedAt.Should().NotBeNull();
        e.WorkingDirectory.Should().Be(@"C:\repo");
    }

    [Fact]
    public void GetAvailableDates_AndGetForDate_ReadPersistedEntries()
    {
        var svc = NewService();
        RunCommand(svc, "p1", "git fetch", 0);
        File.WriteAllText(Path.Combine(LogsDir, "not-a-date.jsonl"), EntryLine("ignored"));

        var today = DateOnly.FromDateTime(DateTime.Now);
        svc.GetAvailableDates().Should().Equal(today);
        svc.GetForDate(today).Should().ContainSingle().Which.Command.Should().Be("git fetch");
        svc.GetForDate(today.AddDays(-400)).Should().BeEmpty();
    }

    [Fact]
    public void GetForDate_FileOpenByAnotherWriter_DoesNotThrow()
    {
        Directory.CreateDirectory(LogsDir);
        File.WriteAllText(TodayFile, EntryLine("npm ci") + Environment.NewLine);
        var svc = NewService();

        // Simulates an in-flight append (File.AppendAllText opens with FileShare.Read).
        using var writer = new FileStream(TodayFile, FileMode.Append, FileAccess.Write, FileShare.Read);
        var act = () => svc.GetForDate(DateOnly.FromDateTime(DateTime.Now));
        act.Should().NotThrow().Which.Should().ContainSingle().Which.Command.Should().Be("npm ci");
    }

    [Fact]
    public void CorruptedLogFile_IsToleratedAndScrubbed()
    {
        Directory.CreateDirectory(LogsDir);
        File.WriteAllText(TodayFile, string.Join(Environment.NewLine,
            EntryLine("git status"),
            "{this is not json",
            "",
            "null",
            "\u0000\u0001 binary garbage",
            EntryLine("export API_TOKEN=abc123"),
            EntryLine("Hunter2!!"),
            "{\"command\":\"truncated"));

        var svc = NewService();

        svc.Log.Select(e => e.Command).Should().BeEquivalentTo(["git status", "export API_TOKEN=[REDACTED]"]);
        var lines = File.ReadAllLines(TodayFile);
        lines.Should().HaveCount(2);
        string.Join("\n", lines).Should().NotContain("abc123").And.NotContain("Hunter2");
        Directory.GetFiles(LogsDir, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void EmptyAndWhitespaceLogFiles_LoadAsEmpty()
    {
        Directory.CreateDirectory(LogsDir);
        File.WriteAllText(TodayFile, "");
        File.WriteAllText(Path.Combine(LogsDir, $"{DateTime.Now.AddDays(-1):yyyy-MM-dd}.jsonl"), "\r\n  \r\n");
        NewService().Log.Should().BeEmpty();
    }

    [Fact]
    public void ConcurrentCompletions_AllLinesPersistedIntact()
    {
        var svc = NewService();
        const int n = 200;

        Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            RunCommand(svc, "pane" + i, $"echo {i}", i % 3));

        var lines = File.ReadAllLines(TodayFile).Where(l => l.Length > 0).ToList();
        lines.Should().HaveCount(n);
        var parsed = lines.Select(l => JsonSerializer.Deserialize<CommandLogEntry>(l, JsonOpts)!).ToList();
        parsed.Select(e => e.Command).Should().BeEquivalentTo(Enumerable.Range(0, n).Select(i => $"echo {i}"));

        NewService().Log.Should().HaveCount(n);
    }

    [Fact]
    public void ConcurrentReadersAndWriters_DoNotThrow()
    {
        var svc = NewService();
        var today = DateOnly.FromDateTime(DateTime.Now);

        var writers = Task.Run(() => Parallel.For(0, 100, i => RunCommand(svc, "p" + i, $"cargo build {i}", 0)));
        var readers = Task.Run(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                svc.GetForDate(today);
                svc.Search("cargo");
                _ = svc.Log;
            }
        });

        var act = () => Task.WaitAll(writers, readers);
        act.Should().NotThrow();
        svc.GetForDate(today).Should().HaveCount(100);
    }

    [Fact]
    public void VeryLargeLog_LoadsOnlyNewestMaxEntries()
    {
        Directory.CreateDirectory(LogsDir);
        // Keep every entry on today's local date.
        var start = DateTime.Today.ToUniversalTime();
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 12_000; i++)
            sb.AppendLine(EntryLine("cmd " + i, start.AddMilliseconds(i)));
        File.WriteAllText(TodayFile, sb.ToString());

        var svc = NewService();

        var log = svc.Log;
        log.Should().HaveCount(5000);
        log[0].Command.Should().Be("cmd 11999");
        log[^1].Command.Should().Be("cmd 7000");
    }

    [Fact]
    public void DailyLogFile_IsCompactedWhenItExceedsTheCap()
    {
        var svc = NewService(maxLogFileBytes: 8 * 1024);

        for (int i = 0; i < 200; i++)
            RunCommand(svc, "p", $"build step {i:D4}", 0);

        var info = new FileInfo(TodayFile);
        info.Length.Should().BeLessThanOrEqualTo(8 * 1024);
        var commands = File.ReadAllLines(TodayFile).Where(l => l.Length > 0)
            .Select(l => JsonSerializer.Deserialize<CommandLogEntry>(l, JsonOpts)!.Command)
            .ToList();
        commands.Should().NotBeEmpty();
        commands[^1].Should().Be("build step 0199");
        commands.Should().NotContain("build step 0000");
        Directory.GetFiles(LogsDir, "*.tmp").Should().BeEmpty();
    }

    [Theory]
    [InlineData("echo 日本語 テスト")]
    [InlineData("echo café naïve 😀🚀")]
    [InlineData("Write-Host \"Привет, мир\"")]
    [InlineData("echo \"quotes\" and \\ backslash\ttab")]
    public void Unicode_RoundTripsThroughDisk(string command)
    {
        var svc = NewService();
        RunCommand(svc, "p", command, 0);
        NewService().Log.Should().ContainSingle().Which.Command.Should().Be(command);
    }

    [Fact]
    public void TerminalTranscript_SaveListLoad_RoundTrip()
    {
        var svc = NewService();
        var path1 = svc.SaveTerminalTranscript("ws-123456789", "sf", "pn", @"C:\w", "hello ✓\nexport API_TOKEN=xyz\nAuthorization: Bearer abcdefgh12345678", "on close");
        var path2 = svc.SaveTerminalTranscript("ws-123456789", "sf", "pn", null, "second", "on close");

        path1.Should().NotBeNull().And.StartWith(LogsDir);
        path2.Should().NotBe(path1, "transcripts saved in the same second must not overwrite each other");

        var list = svc.GetTerminalTranscripts();
        list.Should().HaveCount(2);
        list.Should().Contain(t => t.FilePath == path1 && t.WorkspaceId == "ws-123456789" && t.Reason == "on close" && t.WorkingDirectory == @"C:\w");

        var content = svc.LoadTerminalTranscriptContent(path1!);
        content.Should().StartWith("hello ✓");
        content.Should().Contain("API_TOKEN=[REDACTED]").And.Contain("Bearer [REDACTED]").And.NotContain("xyz");
    }

    [Fact]
    public void SaveTerminalTranscript_BlankText_ReturnsNull()
    {
        NewService().SaveTerminalTranscript("w", "s", "p", null, "   ", "x").Should().BeNull();
    }

    [Fact]
    public void ScrubTranscripts_RewritesSecretsAtomically()
    {
        var dir = Path.Combine(LogsDir, "terminal", DateTime.Now.ToString("yyyy-MM-dd"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "t.log");
        File.WriteAllText(file, "# reason: x\n\nmysql --password=hunter2 -u root\n");

        NewService(); // constructor scrubs

        File.ReadAllText(file).Should().Contain("--password=[REDACTED]").And.NotContain("hunter2");
        Directory.GetFiles(dir).Should().ContainSingle();
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var svc = NewService();
        svc.Dispose();
        var act = () => svc.Dispose();
        act.Should().NotThrow();
    }
}
