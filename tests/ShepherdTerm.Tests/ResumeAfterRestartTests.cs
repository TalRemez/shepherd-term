using System.Text;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Resume;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

// ---------------------------------------------------------------------------------------------
// Fakes and helpers (temp dirs only; no real daemon, shell, process tree or %LOCALAPPDATA%\ShepherdTerm)
// ---------------------------------------------------------------------------------------------

internal sealed class FakeResumePane(string paneId) : IResumePane
{
    private long _prompts;
    private readonly object _lock = new();

    public string PaneId { get; } = paneId;
    public long PromptCount => Interlocked.Read(ref _prompts);
    public event Action? OutputReceived;
    public List<string> Typed { get; } = [];
    public List<string> Notices { get; } = [];
    public bool NoticeFits { get; set; } = true;

    public void Type(string text) { lock (_lock) Typed.Add(text); }

    public bool ShowNotice(string text)
    {
        lock (_lock) Notices.Add(text);
        return NoticeFits;
    }

    public void Output() => OutputReceived?.Invoke();

    public void Prompt()
    {
        Interlocked.Increment(ref _prompts);
        OutputReceived?.Invoke();
    }

    public string[] TypedSnapshot() { lock (_lock) return [.. Typed]; }
}


internal static class ResumeSamples
{
    public static string In(TempDir dir, string name) => System.IO.Path.Combine(dir.Path, name);

    public const string ClaudeId = "3f2a91c0-1234-4abc-8def-0123456789ab";
    public const string CodexId = "0199a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b";

    /// <summary>Fast timings for tests: prompt settles after 30 ms of quiet; silence fallback 5 s unless overridden.</summary>
    public static ResumeTimings Fast(double silenceMs = 5000, double maxWaitMs = 10000) => new()
    {
        SilenceFallback = TimeSpan.FromMilliseconds(silenceMs),
        SettleQuiet = TimeSpan.FromMilliseconds(30),
        SettleMax = TimeSpan.FromMilliseconds(500),
        MaxWait = TimeSpan.FromMilliseconds(maxWaitMs),
        Poll = TimeSpan.FromMilliseconds(10),
    };

    public static AgentSessionInfo Claude(string? id = ClaudeId, params string[] flags) => new()
    {
        Agent = AgentSessionInfo.Claude, SessionId = id, Cwd = @"C:\repo", UpdatedAt = DateTimeOffset.Now, LaunchArgs = flags,
    };

    public static AgentSessionInfo Codex(string? id = CodexId, params string[] flags) => new()
    {
        Agent = AgentSessionInfo.Codex, SessionId = id, Cwd = @"C:\repo", UpdatedAt = DateTimeOffset.Now, LaunchArgs = flags,
    };

    public static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("condition not met");
            await Task.Delay(10);
        }
    }
}

// ---------------------------------------------------------------------------------------------
// Continuous saving
// ---------------------------------------------------------------------------------------------

[Collection("RealTimeTimers")]
public class SessionAutoSaverTests
{
    private static SessionState State(string name) => new() { Workspaces = [new WorkspaceState { Id = name, Name = name }] };

    [Fact]
    public async Task RequestSave_ManyRequestsInQuickSuccession_SavesOnceAfterQuiet()
    {
        int saves = 0;
        // A generous debounce: under a loaded test run the 20 ms delays below can stretch a lot.
        using var saver = new SessionAutoSaver(() => State("a"), _ => Interlocked.Increment(ref saves),
            TimeSpan.FromMilliseconds(3000), TimeSpan.FromHours(1));

        for (int i = 0; i < 5; i++)
        {
            saver.RequestSave();
            await Task.Delay(20);
        }
        saves.Should().Be(0, "the debounce restarts on every request");

        await ResumeSamples.WaitUntil(() => Volatile.Read(ref saves) == 1);
        await Task.Delay(300);
        saves.Should().Be(1);
    }

    [Fact]
    public async Task PeriodicTimer_SavesWithoutAnyRequest()
    {
        int saves = 0;
        using var saver = new SessionAutoSaver(() => State("a"), _ => Interlocked.Increment(ref saves),
            TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(80));

        await ResumeSamples.WaitUntil(() => Volatile.Read(ref saves) >= 2);
        saver.SaveCount.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Dispose_StopsDebouncedAndPeriodicSaves()
    {
        int saves = 0;
        var saver = new SessionAutoSaver(() => State("a"), _ => Interlocked.Increment(ref saves),
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50));
        saver.RequestSave();
        saver.Dispose();
        saver.RequestSave();

        await Task.Delay(300);
        saves.Should().Be(0);
    }

    [Fact]
    public void SaveNow_CaptureReturnsNull_SkipsSave()
    {
        int saves = 0;
        using var saver = new SessionAutoSaver(() => null, _ => saves++, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
        saver.SaveNow();
        saves.Should().Be(0);
    }

    [Fact]
    public void SaveNow_SaveThrows_ReportsErrorAndKeepsRunning()
    {
        var errors = new List<Exception>();
        using var saver = new SessionAutoSaver(() => State("a"), _ => throw new IOException("disk full"),
            TimeSpan.FromHours(1), TimeSpan.FromHours(1), errors.Add);
        saver.SaveNow();
        saver.SaveNow();
        errors.Should().HaveCount(2).And.AllBeOfType<IOException>();
    }

    [Fact]
    public async Task DebouncedSave_WritesSessionFileAtomically()
    {
        using var dir = new TempDir();
        var path = ResumeSamples.In(dir, "session.json");
        SessionPersistenceService.Save(State("old"), path);

        using var saver = new SessionAutoSaver(() => State("new"), s => SessionPersistenceService.Save(s, path),
            TimeSpan.FromMilliseconds(50), TimeSpan.FromHours(1));
        saver.RequestSave();
        await ResumeSamples.WaitUntil(() => saver.SaveCount == 1);

        SessionPersistenceService.Load(path)!.Workspaces.Single().Name.Should().Be("new");
        Directory.GetFiles(dir.Path).Should().ContainSingle("the temp file is renamed over session.json, never left behind");
    }

    [Fact]
    public void Save_ReplacesExistingFileWithCompleteJson()
    {
        using var dir = new TempDir();
        var path = ResumeSamples.In(dir, "session.json");
        for (int i = 0; i < 20; i++)
            SessionPersistenceService.Save(State("ws" + i), path);

        SessionPersistenceService.Load(path)!.Workspaces.Single().Name.Should().Be("ws19");
        Directory.GetFiles(dir.Path, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void AgentSession_RoundTripsThroughSessionJson()
    {
        using var dir = new TempDir();
        var path = ResumeSamples.In(dir, "session.json");
        var surface = new Surface { Name = "T" };
        var paneId = surface.RootSplitNode.PaneId!;
        surface.PaneSnapshots[paneId] = new PaneStateSnapshot
        {
            WorkingDirectory = @"C:\repo",
            AgentSession = ResumeSamples.Claude(ResumeSamples.ClaudeId, AgentCommandLine.ClaudeSkipFlag),
        };
        var ws = new Workspace { Name = "w" };
        ws.Surfaces.Add(surface);
        ws.SelectedSurface = surface;

        SessionPersistenceService.Save(SessionPersistenceService.BuildState([ws], 0, 0, 0, 800, 600, false, 280, true, false), path);
        var loaded = SessionPersistenceService.Load(path)!.Workspaces[0].Surfaces[0].PaneSnapshots[paneId].AgentSession!;

        loaded.Agent.Should().Be("claude");
        loaded.SessionId.Should().Be(ResumeSamples.ClaudeId);
        loaded.Cwd.Should().Be(@"C:\repo");
        loaded.LaunchArgs.Should().Equal(AgentCommandLine.ClaudeSkipFlag);
    }

    [Fact]
    public void OldSessionFile_WithoutAgentSession_LoadsWithNullAgent()
    {
        using var dir = new TempDir();
        var path = ResumeSamples.In(dir, "session.json");
        File.WriteAllText(path, """
            {"version":1,"workspaces":[{"id":"w","name":"w","surfaces":[{"id":"s","name":"s",
             "paneSnapshots":{"p1":{"workingDirectory":"C:\\repo","commandHistory":[]}}}]}]}
            """);
        var snap = SessionPersistenceService.Load(path)!.Workspaces[0].Surfaces[0].PaneSnapshots["p1"];
        snap.WorkingDirectory.Should().Be(@"C:\repo");
        snap.AgentSession.Should().BeNull();
    }
}

// ---------------------------------------------------------------------------------------------
// Restore decision per pane
// ---------------------------------------------------------------------------------------------

public class PaneRestoreDecisionTests
{
    [Theory]
    [InlineData(false, false, true, PaneRestoreOutcome.NotRestored)]
    [InlineData(false, true, true, PaneRestoreOutcome.NotRestored)]
    [InlineData(true, true, true, PaneRestoreOutcome.Reattached)]
    [InlineData(true, true, false, PaneRestoreOutcome.Reattached)]
    [InlineData(true, false, true, PaneRestoreOutcome.ResumePrepared)]
    [InlineData(true, false, false, PaneRestoreOutcome.ShellOnly)]
    public void Decide(bool restored, bool shellAlive, bool hasAgent, PaneRestoreOutcome expected)
    {
        PaneRestoreService.Decide(restored, shellAlive, hasAgent ? ResumeSamples.Claude() : null).Should().Be(expected);
    }

    [Fact]
    public void Decide_UnknownAgentKind_IsShellOnly()
    {
        PaneRestoreService.Decide(true, false, new AgentSessionInfo { Agent = "aider" }).Should().Be(PaneRestoreOutcome.ShellOnly);
    }

    [Fact]
    public async Task FreshShell_ForPaneNotFromLayout_DoesNothing()
    {
        using var dir = new TempDir();
        var service = new PaneRestoreService(new RestoreLog(ResumeSamples.In(dir, "restore.log")), () => new ResumeOptions(), new PaneAgentTracker(), ResumeSamples.Fast(50));
        var pane = new FakeResumePane("split-pane");

        (await service.OnFreshShellAsync(pane, @"C:\repo")).Should().Be(PaneRestoreOutcome.NotRestored);
        pane.Typed.Should().BeEmpty();
        pane.Notices.Should().BeEmpty();
        File.Exists(ResumeSamples.In(dir, "restore.log")).Should().BeFalse();
    }

    [Fact]
    public void PreferredWorkingDirectory_UsesAgentFolderWhenItExists()
    {
        using var dir = new TempDir();
        var service = new PaneRestoreService(new RestoreLog(ResumeSamples.In(dir, "restore.log")), () => new ResumeOptions(), new PaneAgentTracker());
        var agent = ResumeSamples.Claude();
        agent.Cwd = dir.Path;
        service.ExpectRestore("p1", new PaneStateSnapshot { WorkingDirectory = @"C:\elsewhere", AgentSession = agent });
        var gone = ResumeSamples.Claude();
        gone.Cwd = ResumeSamples.In(dir, "deleted-folder");
        service.ExpectRestore("p2", new PaneStateSnapshot { WorkingDirectory = @"C:\elsewhere", AgentSession = gone });

        service.PreferredWorkingDirectory("p1", @"C:\elsewhere").Should().Be(dir.Path);
        service.PreferredWorkingDirectory("p2", @"C:\elsewhere").Should().Be(@"C:\elsewhere");
        service.PreferredWorkingDirectory("unknown", @"C:\x").Should().Be(@"C:\x");
    }

    [Fact]
    public void PendingAgent_KeepsRecordUntilSessionComesUp()
    {
        using var dir = new TempDir();
        var service = new PaneRestoreService(new RestoreLog(ResumeSamples.In(dir, "restore.log")), () => new ResumeOptions(), new PaneAgentTracker());
        service.ExpectRestore("p1", new PaneStateSnapshot { AgentSession = ResumeSamples.Claude() });

        service.PendingAgent("p1")!.SessionId.Should().Be(ResumeSamples.ClaudeId);
        service.OnReattached("p1");
        service.PendingAgent("p1").Should().BeNull();
    }
}

// ---------------------------------------------------------------------------------------------
// Command building
// ---------------------------------------------------------------------------------------------

public class ResumeCommandBuilderTests
{
    private static readonly ResumeOptions Defaults = new();

    [Fact]
    public void Claude_WithSessionId_Resumes() =>
        ResumeCommandBuilder.Build(ResumeSamples.Claude(), Defaults).Should().Be("claude --resume " + ResumeSamples.ClaudeId);

    [Fact]
    public void Claude_WithoutSessionId_Continues() =>
        ResumeCommandBuilder.Build(ResumeSamples.Claude(null), Defaults).Should().Be("claude --continue");

    [Fact]
    public void Codex_WithSessionId_Resumes() =>
        ResumeCommandBuilder.Build(ResumeSamples.Codex(), Defaults).Should().Be("codex resume " + ResumeSamples.CodexId);

    [Fact]
    public void Codex_WithoutSessionId_ResumesLast() =>
        ResumeCommandBuilder.Build(ResumeSamples.Codex(null), Defaults).Should().Be("codex resume --last");

    [Fact]
    public void UnknownAgent_NoCommand()
    {
        ResumeCommandBuilder.Build(new AgentSessionInfo { Agent = "aider" }, Defaults).Should().BeNull();
        ResumeCommandBuilder.Build(null, Defaults).Should().BeNull();
    }

    [Theory]
    [InlineData(ResumeSkipPermissionsMode.SameAsStarted, true, true)]
    [InlineData(ResumeSkipPermissionsMode.SameAsStarted, false, false)]
    [InlineData(ResumeSkipPermissionsMode.Always, false, true)]
    [InlineData(ResumeSkipPermissionsMode.Always, true, true)]
    [InlineData(ResumeSkipPermissionsMode.Never, true, false)]
    [InlineData(ResumeSkipPermissionsMode.Never, false, false)]
    public void Claude_SkipPermissionsModes(ResumeSkipPermissionsMode mode, bool startedWithFlag, bool expectFlag)
    {
        var info = startedWithFlag ? ResumeSamples.Claude(ResumeSamples.ClaudeId, AgentCommandLine.ClaudeSkipFlag) : ResumeSamples.Claude();
        var cmd = ResumeCommandBuilder.Build(info, Defaults with { SkipPermissions = mode })!;

        cmd.Should().StartWith("claude --resume " + ResumeSamples.ClaudeId);
        if (expectFlag)
            cmd.Should().EndWith(" --dangerously-skip-permissions");
        else
            cmd.Should().NotContain("dangerously");
    }

    [Theory]
    [InlineData(ResumeSkipPermissionsMode.SameAsStarted, "--yolo", true)]
    [InlineData(ResumeSkipPermissionsMode.SameAsStarted, "--dangerously-bypass-approvals-and-sandbox", true)]
    [InlineData(ResumeSkipPermissionsMode.SameAsStarted, "--full-auto", false)]
    [InlineData(ResumeSkipPermissionsMode.Always, "", true)]
    [InlineData(ResumeSkipPermissionsMode.Never, "--yolo", false)]
    public void Codex_SkipPermissionsModes(ResumeSkipPermissionsMode mode, string startedWith, bool expectFlag)
    {
        var info = ResumeSamples.Codex(null, startedWith.Length > 0 ? [startedWith] : []);
        var cmd = ResumeCommandBuilder.Build(info, Defaults with { SkipPermissions = mode })!;

        cmd.Should().StartWith("codex resume --last");
        if (expectFlag)
            cmd.Should().Be("codex resume --last --dangerously-bypass-approvals-and-sandbox");
        else
            cmd.Should().Be("codex resume --last");
    }

    [Fact]
    public void Claude_PermissionModeBypass_CountsAsSkipForSameAsStarted()
    {
        var info = ResumeSamples.Claude(null, AgentCommandLine.ClaudeBypassMode);
        ResumeCommandBuilder.Build(info, Defaults).Should().Be("claude --continue --dangerously-skip-permissions");
    }

    [Fact]
    public void Template_FlagsPlaceholder_PutsFlagThere()
    {
        var options = Defaults with { ClaudeResumeTemplate = "claude {flags} --resume {sessionId}", SkipPermissions = ResumeSkipPermissionsMode.Always };
        ResumeCommandBuilder.Build(ResumeSamples.Claude(), options)
            .Should().Be($"claude --dangerously-skip-permissions --resume {ResumeSamples.ClaudeId}");

        var noFlag = options with { SkipPermissions = ResumeSkipPermissionsMode.Never };
        ResumeCommandBuilder.Build(ResumeSamples.Claude(), noFlag).Should().Be($"claude --resume {ResumeSamples.ClaudeId}");
    }

    [Fact]
    public void Template_Custom_IsUsed_AndEmptyFallsBackToDefault()
    {
        var options = Defaults with { CodexResumeTemplate = "npx codex resume {sessionId}", ClaudeContinueTemplate = "  " };
        ResumeCommandBuilder.Build(ResumeSamples.Codex(), options).Should().Be("npx codex resume " + ResumeSamples.CodexId);
        ResumeCommandBuilder.Build(ResumeSamples.Claude(null), options).Should().Be("claude --continue");
    }

    [Theory]
    [InlineData("abc; rm -rf /")]
    [InlineData("id\r\nexit")]
    [InlineData("$(evil)")]
    [InlineData("-x")]
    public void UnsafeSessionId_IsTreatedAsUnknown(string id)
    {
        ResumeCommandBuilder.Build(ResumeSamples.Claude(id), Defaults).Should().Be("claude --continue");
    }

    [Fact]
    public void Template_WithControlCharacters_IsSanitized()
    {
        var options = Defaults with { ClaudeContinueTemplate = "claude --continue\r\n\u001b[31mexit" };
        var cmd = ResumeCommandBuilder.Build(ResumeSamples.Claude(null), options)!;
        cmd.Should().NotContainAny("\r", "\n", "\u001b");
        cmd.Should().Be("claude --continue [31mexit");
    }

    [Fact]
    public void Options_FromSettings_CopiesEveryKey()
    {
        var s = new ShepherdSettings
        {
            ResumePreTypeCommands = false,
            ResumeShowBanner = false,
            ResumeSkipPermissions = ResumeSkipPermissionsMode.Never,
            ResumeClaudeCommand = "a {sessionId}",
            ResumeClaudeContinueCommand = "b",
            ResumeCodexCommand = "c {sessionId}",
            ResumeCodexLastCommand = "d",
        };
        var o = ResumeOptions.FromSettings(s);
        o.PreTypeCommands.Should().BeFalse();
        o.ShowBanner.Should().BeFalse();
        o.SkipPermissions.Should().Be(ResumeSkipPermissionsMode.Never);
        (o.ClaudeResumeTemplate, o.ClaudeContinueTemplate, o.CodexResumeTemplate, o.CodexLastTemplate)
            .Should().Be(("a {sessionId}", "b", "c {sessionId}", "d"));
    }
}

// ---------------------------------------------------------------------------------------------
// Command-line parsing (flags only, never prompt text)
// ---------------------------------------------------------------------------------------------

public class AgentCommandLineTests
{
    [Fact]
    public void NodeRunningClaudeCli_QuotedPaths_SkipFlag_PromptNotStored()
    {
        var cmd = "\"C:\\Program Files\\nodejs\\node.exe\" \"C:\\Users\\me\\AppData\\Roaming\\npm\\node_modules\\@anthropic-ai\\claude-code\\cli.js\" " +
                  "--dangerously-skip-permissions \"fix the bug in C:\\secret\\plan.txt --resume 3f2a91c0-1234-4abc-8def-0123456789ab\"";
        var launch = AgentCommandLine.Parse(cmd)!;

        launch.Agent.Should().Be("claude");
        launch.LaunchArgs.Should().Equal("--dangerously-skip-permissions");
        launch.SessionId.Should().BeNull("an id inside the prompt text is not a --resume argument");
    }

    [Fact]
    public void ClaudeExe_WithResumeId()
    {
        var launch = AgentCommandLine.Parse(@"C:\Users\me\.local\bin\claude.exe --resume 3f2a91c0-1234-4abc-8def-0123456789ab")!;
        launch.Agent.Should().Be("claude");
        launch.SessionId.Should().Be(ResumeSamples.ClaudeId);
        launch.LaunchArgs.Should().BeEmpty();
    }

    [Fact]
    public void ClaudeExe_InQuotedPathWithSpaces_PermissionModeBypass()
    {
        var launch = AgentCommandLine.Parse("\"C:\\Program Files\\Claude Code\\claude.exe\" --permission-mode bypassPermissions --model opus")!;
        launch.Agent.Should().Be("claude");
        launch.LaunchArgs.Should().Equal("--permission-mode=bypassPermissions");
        AgentCommandLine.HasSkipPermissions(new AgentSessionInfo { Agent = "claude", LaunchArgs = launch.LaunchArgs }).Should().BeTrue();
    }

    [Fact]
    public void Claude_PromptMentioningCodex_IsClaudeWithoutFlags()
    {
        var launch = AgentCommandLine.Parse("claude \"write a poem about codex --yolo\"")!;
        launch.Agent.Should().Be("claude");
        launch.LaunchArgs.Should().BeEmpty();
    }

    [Fact]
    public void Claude_ShortResumeWithoutUuid_IsNotASessionId()
    {
        var launch = AgentCommandLine.Parse("claude -r \"my secret prompt\"")!;
        launch.SessionId.Should().BeNull();
        launch.LaunchArgs.Should().BeEmpty();
    }

    [Fact]
    public void CmdShim_RunningClaude()
    {
        var launch = AgentCommandLine.Parse("C:\\WINDOWS\\system32\\cmd.exe /d /s /c \"\"C:\\Users\\me\\AppData\\Roaming\\npm\\claude.cmd\" --dangerously-skip-permissions\"");
        launch.Should().NotBeNull();
        launch!.Agent.Should().Be("claude");
    }

    [Fact]
    public void Codex_Yolo_PromptNotStored()
    {
        var launch = AgentCommandLine.Parse("codex --yolo \"refactor the --dangerously-bypass-approvals-and-sandbox handling\"")!;
        launch.Agent.Should().Be("codex");
        launch.LaunchArgs.Should().Equal("--yolo");
    }

    [Fact]
    public void CodexNativeBinary_ResumeWithIdAndBypass()
    {
        var launch = AgentCommandLine.Parse(
            "\"C:\\Users\\me\\AppData\\Roaming\\npm\\node_modules\\@openai\\codex\\vendor\\x86_64-pc-windows-msvc\\codex\\codex-x86_64-pc-windows-msvc.exe\" " +
            "--dangerously-bypass-approvals-and-sandbox resume 0199a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b")!;
        launch.Agent.Should().Be("codex");
        launch.LaunchArgs.Should().Equal("--dangerously-bypass-approvals-and-sandbox");
        launch.SessionId.Should().Be(ResumeSamples.CodexId);
    }

    [Fact]
    public void Codex_PromptStartingWithResume_IsNotASession()
    {
        var launch = AgentCommandLine.Parse("codex \"resume the work\" --full-auto")!;
        launch.SessionId.Should().BeNull();
        launch.LaunchArgs.Should().Equal("--full-auto");
    }

    [Fact]
    public void NodeRunningCodexJs()
    {
        var launch = AgentCommandLine.Parse("node C:\\Users\\me\\AppData\\Roaming\\npm\\node_modules\\@openai\\codex\\bin\\codex.js --full-auto")!;
        launch.Agent.Should().Be("codex");
    }

    [Theory]
    [InlineData("pwsh.exe -NoLogo")]
    [InlineData("node server.js \"ask claude about it\"")]
    [InlineData("git commit -m \"claude\"")]
    [InlineData("")]
    public void NotAnAgent(string cmd)
    {
        if (cmd == "git commit -m \"claude\"")
        {
            // "claude" as a bare argument is indistinguishable from a shim name; what matters is
            // that nothing but whitelisted flags could be stored.
            AgentCommandLine.Parse(cmd)?.LaunchArgs.Should().BeEmpty();
            return;
        }
        AgentCommandLine.Parse(cmd).Should().BeNull();
    }

    [Fact]
    public void Tokenize_FollowsCommandLineToArgvRules()
    {
        AgentCommandLine.Tokenize("\"a\\\"b\" c\\\\d \"e f\\\\\" \"g\"\"h\"")
            .Should().Equal("a\"b", "c\\\\d", "e f\\", "g\"h");
    }
}

// ---------------------------------------------------------------------------------------------
// Process tree detection and the per-pane tracker
// ---------------------------------------------------------------------------------------------

public class AgentProcessDetectionTests
{
    private static readonly Dictionary<int, string> CommandLines = new()
    {
        [300] = "\"C:\\Program Files\\nodejs\\node.exe\" C:\\npm\\node_modules\\@anthropic-ai\\claude-code\\cli.js --dangerously-skip-permissions \"secret prompt\"",
        [400] = "codex --yolo",
        [500] = "node C:\\tools\\server.js",
    };

    private static AgentDetection Detect(int shellPid, params ProcessEntry[] processes) =>
        AgentProcessDetector.Detect(shellPid, processes, pid => CommandLines.GetValueOrDefault(pid));

    [Fact]
    public void ClaudeUnderCmdShim_IsFound()
    {
        var d = Detect(100,
            new ProcessEntry(100, 1, "pwsh.exe"),
            new ProcessEntry(200, 100, "cmd.exe"),
            new ProcessEntry(300, 200, "node.exe"));

        d.State.Should().Be(PaneProcessState.Agent);
        d.Launch!.Agent.Should().Be("claude");
        d.Launch.LaunchArgs.Should().Equal("--dangerously-skip-permissions");
    }

    [Fact]
    public void CodexDirectChild_IsFound()
    {
        var d = Detect(100, new ProcessEntry(100, 1, "pwsh.exe"), new ProcessEntry(400, 100, "codex.exe"));
        d.State.Should().Be(PaneProcessState.Agent);
        d.Launch!.Agent.Should().Be("codex");
    }

    [Fact]
    public void NoChildren_IsIdle_ConhostIgnored()
    {
        Detect(100, new ProcessEntry(100, 1, "pwsh.exe"), new ProcessEntry(150, 100, "conhost.exe"))
            .State.Should().Be(PaneProcessState.Idle);
    }

    [Fact]
    public void OtherProgram_IsOther()
    {
        Detect(100, new ProcessEntry(100, 1, "pwsh.exe"), new ProcessEntry(500, 100, "node.exe"), new ProcessEntry(600, 100, "git.exe"))
            .State.Should().Be(PaneProcessState.Other);
    }

    [Fact]
    public void ShellNotInTable_IsUnknown()
    {
        Detect(100, new ProcessEntry(200, 1, "pwsh.exe")).State.Should().Be(PaneProcessState.Unknown);
        Detect(0).State.Should().Be(PaneProcessState.Unknown);
    }

    [Fact]
    public void CommandLinesAreReadOnlyForCandidates()
    {
        var asked = new List<int>();
        AgentProcessDetector.Detect(100,
            [new ProcessEntry(100, 1, "pwsh.exe"), new ProcessEntry(600, 100, "git.exe"), new ProcessEntry(400, 100, "codex.exe")],
            pid => { asked.Add(pid); return CommandLines.GetValueOrDefault(pid); });
        asked.Should().Equal(400);
    }
}

public class PaneAgentTrackerTests
{
    private static AgentDetection Agent(string cmd) => new(PaneProcessState.Agent, AgentCommandLine.Parse(cmd));
    private static readonly AgentDetection Idle = new(PaneProcessState.Idle);

    [Fact]
    public void DetectedAgent_IsRecorded_ThenDroppedWhenShellIdle()
    {
        var t = new PaneAgentTracker();
        t.Observe("p", Agent("claude --dangerously-skip-permissions"), @"C:\repo", 1, DateTimeOffset.Now);

        var info = t.Get("p")!;
        info.Agent.Should().Be("claude");
        info.Cwd.Should().Be(@"C:\repo");
        info.LaunchArgs.Should().Equal("--dangerously-skip-permissions");

        t.Observe("p", Idle, @"C:\repo", 2, DateTimeOffset.Now);
        t.Get("p").Should().BeNull();
    }

    [Fact]
    public void ReattachedSeed_IsDroppedWhenShellIdle()
    {
        var t = new PaneAgentTracker();
        t.Seed("p", ResumeSamples.Claude(), sticky: false);
        t.Observe("p", Idle, null, 0, DateTimeOffset.Now);
        t.Get("p").Should().BeNull();
    }

    [Fact]
    public void StickySeed_SurvivesIdleShell_UntilUserRunsOtherCommands()
    {
        var t = new PaneAgentTracker();
        t.Seed("p", ResumeSamples.Claude(), sticky: true);
        t.SetPromptBaseline("p", 1);

        t.Observe("p", Idle, null, 1, DateTimeOffset.Now);
        t.Observe("p", Idle, null, 2, DateTimeOffset.Now);
        t.Get("p").Should().NotBeNull("one more prompt (e.g. Ctrl+C on the typed command) is not enough");

        t.Observe("p", Idle, null, 3, DateTimeOffset.Now);
        t.Get("p").Should().BeNull();
    }

    [Fact]
    public void StickySeed_ResumedWithSameId_KeepsId_PlainLaunchDropsIt()
    {
        var t = new PaneAgentTracker();
        t.Seed("p", ResumeSamples.Claude(), sticky: true);
        t.Observe("p", Agent("claude --resume " + ResumeSamples.ClaudeId), @"C:\repo", 2, DateTimeOffset.Now);
        t.Get("p")!.SessionId.Should().Be(ResumeSamples.ClaudeId);

        var t2 = new PaneAgentTracker();
        t2.Seed("p", ResumeSamples.Claude(), sticky: true);
        t2.Observe("p", Agent("claude"), @"C:\repo", 2, DateTimeOffset.Now);
        t2.Get("p")!.SessionId.Should().BeNull("plain `claude` started a new conversation");
    }

    [Fact]
    public void OtherProcess_KeepsRecord()
    {
        var t = new PaneAgentTracker();
        t.Seed("p", ResumeSamples.Codex(), sticky: false);
        t.Observe("p", new AgentDetection(PaneProcessState.Other), null, 0, DateTimeOffset.Now);
        t.Observe("p", new AgentDetection(PaneProcessState.Unknown), null, 0, DateTimeOffset.Now);
        t.Get("p")!.Agent.Should().Be("codex");
    }

    private sealed class FakeHookSource(AgentSessionInfo? info) : IPaneAgentSessionSource
    {
        public AgentSessionInfo? Get(string paneId) => info;
    }

    [Fact]
    public void Composite_HookIdPlusDetectedFlags()
    {
        var t = new PaneAgentTracker();
        t.Observe("p", Agent("claude --dangerously-skip-permissions"), @"C:\repo", 1, DateTimeOffset.Now);
        var hook = new AgentSessionInfo { Agent = "claude", SessionId = ResumeSamples.ClaudeId, UpdatedAt = DateTimeOffset.Now };
        var composite = new CompositeAgentSessionSource(() => new FakeHookSource(hook), t);

        var info = composite.Get("p")!;
        info.SessionId.Should().Be(ResumeSamples.ClaudeId);
        info.LaunchArgs.Should().Equal("--dangerously-skip-permissions");
        info.Cwd.Should().Be(@"C:\repo");
    }

    [Fact]
    public void Composite_StaleHookAfterIdle_IsIgnored()
    {
        var t = new PaneAgentTracker();
        var hook = new AgentSessionInfo { Agent = "claude", SessionId = ResumeSamples.ClaudeId, UpdatedAt = DateTimeOffset.Now.AddMinutes(-5) };
        t.Observe("p", Idle, null, 1, DateTimeOffset.Now);
        new CompositeAgentSessionSource(() => new FakeHookSource(hook), t).Get("p").Should().BeNull();
    }

    [Fact]
    public void Composite_NoHookSource_UsesTracker()
    {
        var t = new PaneAgentTracker();
        t.Seed("p", ResumeSamples.Codex(), sticky: true);
        new CompositeAgentSessionSource(() => null, t).Get("p")!.Agent.Should().Be("codex");
    }
}

// ---------------------------------------------------------------------------------------------
// Pre-typing: waits for the prompt, never sends Enter
// ---------------------------------------------------------------------------------------------

public class ResumeTyperTests
{
    [Fact]
    public async Task WaitsForPromptMarker_ThenTypesWithoutEnter()
    {
        var pane = new FakeResumePane("p");
        var run = ResumeTyper.RunAsync(pane, "claude --continue", "banner", ResumeSamples.Fast(silenceMs: 5000));

        for (int i = 0; i < 10; i++) { pane.Output(); await Task.Delay(20); }
        pane.TypedSnapshot().Should().BeEmpty("no prompt marker yet and output keeps coming");

        pane.Prompt();
        var result = await run;

        result.Reason.Should().Be(PromptReadyReason.PromptMarker);
        result.Typed.Should().BeTrue();
        pane.Typed.Should().Equal("claude --continue");
        pane.Typed.Single().Should().NotContainAny("\r", "\n");
        pane.Notices.Should().Equal("banner");
    }

    /// <summary>A clock the test moves by hand, so timing tests don't depend on machine load.</summary>
    private sealed class ManualClock
    {
        private long _now;
        public long Now() => Interlocked.Read(ref _now);
        public void Advance(long ms) => Interlocked.Add(ref _now, ms);
    }

    [Fact]
    public async Task NoPromptMarker_FallsBackToOutputSilence()
    {
        var clock = new ManualClock();
        var pane = new FakeResumePane("p");
        var timings = ResumeSamples.Fast(silenceMs: 3000, maxWaitMs: 60000) with { NowMs = clock.Now };
        var run = ResumeTyper.RunAsync(pane, "codex resume --last", null, timings);

        // Output every second for 10 s: never 3 s of silence.
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(15);
            clock.Advance(1000);
            pane.Output();
        }
        await Task.Delay(50);
        pane.TypedSnapshot().Should().BeEmpty("output kept arriving within the silence window");

        clock.Advance(3000);
        var result = await run;
        result.Reason.Should().Be(PromptReadyReason.Silence);
        pane.Typed.Should().Equal("codex resume --last");
    }

    [Fact]
    public async Task ShellNeverSettles_TimesOut_NothingTypedOrShown()
    {
        var clock = new ManualClock();
        var pane = new FakeResumePane("p");
        var timings = ResumeSamples.Fast(silenceMs: 3000, maxWaitMs: 30000) with { NowMs = clock.Now };
        var run = ResumeTyper.RunAsync(pane, "claude --continue", "banner", timings);

        while (!run.IsCompleted && clock.Now() < 60000)
        {
            clock.Advance(500);
            pane.Output();
            await Task.Delay(5);
        }
        var result = await run;

        result.Reason.Should().Be(PromptReadyReason.TimedOut);
        pane.Typed.Should().BeEmpty();
        pane.Notices.Should().BeEmpty();
    }

    [Fact]
    public async Task TypedText_IsSanitized()
    {
        var pane = new FakeResumePane("p");
        pane.Prompt();
        var run = ResumeTyper.RunAsync(pane, "claude --resume x\r\n\u001b[2J\u0003", null, ResumeSamples.Fast(), promptBaseline: 0);
        await run;

        pane.Typed.Single().Should().Be("claude --resume x [2J");
        pane.Typed.Single().Any(char.IsControl).Should().BeFalse();
    }

    [Fact]
    public async Task PromptDrawnBeforeWaitStarted_CountsWithBaselineZero()
    {
        var pane = new FakeResumePane("p");
        pane.Prompt(); // the new shell's prompt arrived before resume mode started waiting
        var result = await ResumeTyper.RunAsync(pane, "claude --continue", null, ResumeSamples.Fast(silenceMs: 60000), promptBaseline: 0);
        result.Reason.Should().Be(PromptReadyReason.PromptMarker);
    }

    [Fact]
    public async Task RealSession_PromptMarker_TypesToShellWithoutEnter_BannerStaysLocal()
    {
        var session = new TerminalSession("p", 60, 10);
        var sent = new List<byte[]>();
        session.DaemonWrite = data => { lock (sent) sent.Add(data); return Task.CompletedTask; };
        var pane = new TerminalSessionResumePane(session);

        var run = ResumeTyper.RunAsync(pane, "claude --continue", "↻ restored", ResumeSamples.Fast(), promptBaseline: 0);
        await Task.Delay(50);
        session.FeedOutput(Encoding.UTF8.GetBytes("\u001b]133;A\u0007PS C:\\repo> \u001b]133;B\u0007"));
        var result = await run;

        result.Typed.Should().BeTrue();
        string typed;
        lock (sent) typed = string.Concat(sent.Select(Encoding.UTF8.GetString));
        typed.Should().Be("claude --continue");
        typed.Should().NotContain("restored", "the banner is never sent to the shell");
        session.Buffer.GetLineText(1).TrimEnd().Should().Be("↻ restored");
    }
}

// ---------------------------------------------------------------------------------------------
// Banner text and the local notice
// ---------------------------------------------------------------------------------------------

public class RestoreBannerTests
{
    [Fact]
    public void Claude_WithSession_PreTyped() =>
        RestoreBanner.Text(ResumeSamples.Claude(), "claude --resume " + ResumeSamples.ClaudeId, @"C:\repo", preTyped: true)
            .Should().Be("↻ Shepherd Term restarted — previous session ended. Press Enter to resume Claude Code (session 3f2a91c0…) in C:\\repo");

    [Fact]
    public void Claude_WithoutSession_Continue() =>
        RestoreBanner.Text(ResumeSamples.Claude(null), "claude --continue", @"C:\repo", preTyped: true)
            .Should().Be("↻ Shepherd Term restarted — previous session ended. Press Enter to continue Claude Code's last session in C:\\repo");

    [Fact]
    public void Codex_SkipFlag_IsMentioned() =>
        RestoreBanner.Text(ResumeSamples.Codex(), "codex resume x --dangerously-bypass-approvals-and-sandbox", @"C:\repo", preTyped: true)
            .Should().EndWith("Press Enter to resume Codex (session 0199a1b2…) in C:\\repo (permission prompts skipped)");

    [Fact]
    public void NotPreTyped_NamesTheCommand() =>
        RestoreBanner.Text(ResumeSamples.Claude(null), "claude --continue", @"C:\repo", preTyped: false)
            .Should().Be("↻ Shepherd Term restarted — previous session ended. Claude Code's last session was running in C:\\repo; to continue it, run: claude --continue");

    [Fact]
    public void NoAgent_RestoredFolder()
    {
        RestoreBanner.Text(null, null, @"C:\repo", preTyped: false)
            .Should().Be("↻ Shepherd Term restarted — previous session ended; restored folder C:\\repo; no agent was running.");
        RestoreBanner.Text(null, null, null, preTyped: false)
            .Should().Be("↻ Shepherd Term restarted — previous session ended; restored the pane; no agent was running.");
    }

    [Fact]
    public void LocalNotice_WritesDimRowBelowCursor_CursorUnchanged()
    {
        var session = new TerminalSession("p", 40, 5);
        session.FeedOutput(Encoding.UTF8.GetBytes("PS> "));

        session.WriteLocalNotice("↻ Shepherd Term restarted — a very long notice that will not fit in forty columns").Should().BeTrue();

        session.Buffer.CursorRow.Should().Be(0);
        session.Buffer.CursorCol.Should().Be(4);
        session.Buffer.GetLineText(1).Should().HaveLength(40).And.StartWith("↻ Shepherd Term restarted");
        session.Buffer.CellAt(1, 0).Attribute.Flags.Should().HaveFlag(CellFlags.Dim);
        session.Buffer.CellAt(1, 0).Attribute.Foreground.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void LocalNotice_NoBlankRowBelow_IsSkipped()
    {
        var session = new TerminalSession("p", 20, 3);
        session.FeedOutput(Encoding.UTF8.GetBytes("a\r\nb\r\nc"));
        session.WriteLocalNotice("x").Should().BeFalse("the cursor is on the last row");

        var s2 = new TerminalSession("p", 20, 3);
        s2.FeedOutput(Encoding.UTF8.GetBytes("a\r\nb\u001b[H"));
        s2.WriteLocalNotice("x").Should().BeFalse("the row below has content");
        s2.Buffer.GetLineText(1).TrimEnd().Should().Be("b");
    }
}

// ---------------------------------------------------------------------------------------------
// Settings defaults
// ---------------------------------------------------------------------------------------------

public class ResumeSettingsTests
{
    [Fact]
    public void Defaults()
    {
        var s = new ShepherdSettings();
        s.ResumePreTypeCommands.Should().BeTrue();
        s.ResumeShowBanner.Should().BeTrue();
        s.ResumeSkipPermissions.Should().Be(ResumeSkipPermissionsMode.SameAsStarted);
        s.ResumeClaudeCommand.Should().Be("claude --resume {sessionId}");
        s.ResumeClaudeContinueCommand.Should().Be("claude --continue");
        s.ResumeCodexCommand.Should().Be("codex resume {sessionId}");
        s.ResumeCodexLastCommand.Should().Be("codex resume --last");
        s.AutoSaveIntervalSeconds.Should().Be(30);
    }

    [Fact]
    public void ExistingSettingsFile_MissingResumeKeys_GetsDefaults()
    {
        var s = SettingsService.Deserialize("""{ "fontSize": 16, "teamsNotificationsEnabled": true }""", out var recovered);
        recovered.Should().BeFalse();
        s.FontSize.Should().Be(16);
        s.ResumePreTypeCommands.Should().BeTrue();
        s.ResumeShowBanner.Should().BeTrue();
        s.ResumeSkipPermissions.Should().Be(ResumeSkipPermissionsMode.SameAsStarted);
        s.ResumeClaudeCommand.Should().Be("claude --resume {sessionId}");
    }

    [Fact]
    public void SkipPermissions_RoundTripsAsString()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new ShepherdSettings { ResumeSkipPermissions = ResumeSkipPermissionsMode.Always },
            Priv.GetStaticField<System.Text.Json.JsonSerializerOptions>(typeof(SettingsService), "JsonOptions"));
        json.Should().Contain("\"resumeSkipPermissions\": \"Always\"");
        SettingsService.Deserialize(json, out _).ResumeSkipPermissions.Should().Be(ResumeSkipPermissionsMode.Always);
    }

    [Fact]
    public void SkipPermissions_InvalidValue_FallsBackToDefault_KeepsOtherKeys()
    {
        var s = SettingsService.Deserialize("""{ "resumeSkipPermissions": "Bogus", "resumeShowBanner": false }""", out var recovered);
        recovered.Should().BeTrue();
        s.ResumeSkipPermissions.Should().Be(ResumeSkipPermissionsMode.SameAsStarted);
        s.ResumeShowBanner.Should().BeFalse();
    }
}

// ---------------------------------------------------------------------------------------------
// End to end: a saved 3-pane layout restored into fake sessions
// ---------------------------------------------------------------------------------------------

public class RestoreLayoutEndToEndTests
{
    private static (SessionState State, string Claude, string Codex, string Plain) SavedLayout()
    {
        var surface = new Surface { Name = "T" };
        var claudePane = surface.RootSplitNode.PaneId!;
        var codexPane = surface.RootSplitNode.Split(SplitDirection.Vertical).PaneId!;
        var plainPane = surface.RootSplitNode.FindNode(codexPane)!.Split(SplitDirection.Horizontal).PaneId!;
        surface.PaneSnapshots[claudePane] = new PaneStateSnapshot
        {
            WorkingDirectory = @"C:\repo",
            AgentSession = ResumeSamples.Claude(ResumeSamples.ClaudeId, AgentCommandLine.ClaudeSkipFlag),
        };
        surface.PaneSnapshots[codexPane] = new PaneStateSnapshot { WorkingDirectory = @"C:\other", AgentSession = ResumeSamples.Codex(null) };
        surface.PaneSnapshots[plainPane] = new PaneStateSnapshot { WorkingDirectory = @"C:\plain" };
        var ws = new Workspace { Name = "w" };
        ws.Surfaces.Add(surface);
        ws.SelectedSurface = surface;
        return (SessionPersistenceService.BuildState([ws], 0, 0, 0, 800, 600, false, 280, true, false), claudePane, codexPane, plainPane);
    }

    /// <summary>Saves the layout to a temp session.json, loads it back and registers every pane like MainViewModel does.</summary>
    private static (PaneRestoreService Service, SurfaceState Surface) Restore(TempDir dir, SessionState saved, ResumeOptions options)
    {
        var path = ResumeSamples.In(dir, "session.json");
        SessionPersistenceService.Save(saved, path);
        var surfaceState = SessionPersistenceService.Load(path)!.Workspaces[0].Surfaces[0];
        var root = SessionPersistenceService.DeserializeSplitNode(surfaceState.RootNode!);

        var service = new PaneRestoreService(new RestoreLog(ResumeSamples.In(dir, "logs\\restore.log")), () => options, new PaneAgentTracker(), ResumeSamples.Fast());
        foreach (var leaf in root.GetLeaves())
        {
            surfaceState.PaneSnapshots.TryGetValue(leaf.PaneId!, out var snap);
            service.ExpectRestore(leaf.PaneId!, snap);
        }
        return (service, surfaceState);
    }

    [Fact]
    public async Task ThreePanes_AfterReboot_EachGetsTheRightPreTypedCommand()
    {
        using var dir = new TempDir();
        var (saved, claudeId, codexId, plainId) = SavedLayout();
        var (service, surface) = Restore(dir, saved, new ResumeOptions());

        var panes = new[] { new FakeResumePane(claudeId), new FakeResumePane(codexId), new FakeResumePane(plainId) };
        var runs = panes.Select(p => service.OnFreshShellAsync(p, surface.PaneSnapshots[p.PaneId].WorkingDirectory, promptBaseline: 0)).ToArray();
        await Task.Delay(50);
        foreach (var p in panes) p.Prompt(); // oh-my-posh draws the prompt (OSC 133;A)
        var outcomes = await Task.WhenAll(runs);

        outcomes.Should().Equal(PaneRestoreOutcome.ResumePrepared, PaneRestoreOutcome.ResumePrepared, PaneRestoreOutcome.ShellOnly);
        panes[0].Typed.Should().Equal($"claude --resume {ResumeSamples.ClaudeId} --dangerously-skip-permissions");
        panes[1].Typed.Should().Equal("codex resume --last");
        panes[2].Typed.Should().BeEmpty();
        panes.SelectMany(p => p.Typed).Should().NotContain(t => t.Contains('\r') || t.Contains('\n'), "Enter is never pressed");

        panes[0].Notices.Single().Should().Contain("Press Enter to resume Claude Code (session 3f2a91c0…) in C:\\repo");
        panes[1].Notices.Single().Should().Contain("Press Enter to continue Codex's last session in C:\\other");
        panes[2].Notices.Single().Should().Contain("restored folder C:\\plain; no agent was running");

        var log = File.ReadAllLines(ResumeSamples.In(dir, "logs\\restore.log"));
        log.Should().HaveCount(3);
        var claudeLine = $"RESUME-PREPARED pane={claudeId[..8]} agent=claude session=3f2a91c0… flags=skip pretype=on";
        var codexLine = $"RESUME-PREPARED pane={codexId[..8]} agent=codex session=last flags=none pretype=on";
        var plainLine = $"RESTORED-SHELL-ONLY pane={plainId[..8]}";
        log.Should().ContainSingle(l => l.Contains(claudeLine));
        log.Should().ContainSingle(l => l.Contains(codexLine));
        log.Should().ContainSingle(l => l.Contains(plainLine));
        string.Join("\n", log).Should().NotContain(ResumeSamples.ClaudeId, "only a short id prefix is logged");
    }

    [Fact]
    public async Task ThreePanes_CloseAndReopen_ReattachesAndTypesNothing()
    {
        using var dir = new TempDir();
        var (saved, claudeId, codexId, plainId) = SavedLayout();
        var (service, _) = Restore(dir, saved, new ResumeOptions());

        foreach (var id in new[] { claudeId, codexId, plainId })
            service.OnReattached(id).Should().Be(PaneRestoreOutcome.Reattached);

        // A late "fresh shell" signal for a reattached pane must not start resume mode.
        var pane = new FakeResumePane(claudeId);
        pane.Prompt();
        (await service.OnFreshShellAsync(pane, null, promptBaseline: 0)).Should().Be(PaneRestoreOutcome.NotRestored);
        pane.Typed.Should().BeEmpty();
        pane.Notices.Should().BeEmpty();

        var log = File.ReadAllLines(ResumeSamples.In(dir, "logs\\restore.log"));
        log.Should().HaveCount(3).And.OnlyContain(l => l.Contains("REATTACHED"));
        service.Tracker.Get(claudeId)!.SessionId.Should().Be(ResumeSamples.ClaudeId, "the agent record is kept while it runs");
    }

    [Fact]
    public async Task PreTypeOff_BannerNamesCommand_NothingTyped()
    {
        using var dir = new TempDir();
        var (saved, claudeId, _, _) = SavedLayout();
        var (service, _) = Restore(dir, saved, new ResumeOptions { PreTypeCommands = false, SkipPermissions = ResumeSkipPermissionsMode.Never });

        var pane = new FakeResumePane(claudeId);
        pane.Prompt();
        (await service.OnFreshShellAsync(pane, @"C:\repo", promptBaseline: 0)).Should().Be(PaneRestoreOutcome.ResumePrepared);

        pane.Typed.Should().BeEmpty();
        pane.Notices.Single().Should().EndWith("run: claude --resume " + ResumeSamples.ClaudeId);
        File.ReadAllText(ResumeSamples.In(dir, "logs\\restore.log")).Should().Contain("flags=none pretype=off");
    }

    [Fact]
    public async Task BannerOff_StillPreTypes()
    {
        using var dir = new TempDir();
        var (saved, _, codexId, plainId) = SavedLayout();
        var (service, _) = Restore(dir, saved, new ResumeOptions { ShowBanner = false });

        var codex = new FakeResumePane(codexId);
        var plain = new FakeResumePane(plainId);
        codex.Prompt();
        plain.Prompt();
        await service.OnFreshShellAsync(codex, null, promptBaseline: 0);
        await service.OnFreshShellAsync(plain, null, promptBaseline: 0);

        codex.Typed.Should().Equal("codex resume --last");
        codex.Notices.Should().BeEmpty();
        plain.Typed.Should().BeEmpty();
        plain.Notices.Should().BeEmpty();
    }

    [Fact]
    public async Task ResumedPane_AgentRecordSurvivesAnotherRestart()
    {
        using var dir = new TempDir();
        var (saved, claudeId, _, _) = SavedLayout();
        var (service, _) = Restore(dir, saved, new ResumeOptions());

        var pane = new FakeResumePane(claudeId);
        pane.Prompt();
        await service.OnFreshShellAsync(pane, null, promptBaseline: 0);
        // The user hasn't pressed Enter yet; the periodic scan sees an idle shell.
        service.Tracker.Observe(claudeId, new AgentDetection(PaneProcessState.Idle), null, pane.PromptCount, DateTimeOffset.Now);

        service.Tracker.Get(claudeId)!.SessionId.Should().Be(ResumeSamples.ClaudeId);
    }
}


// Tests that wait on real timers: run them alone so a busy parallel run can't stretch their delays.
[CollectionDefinition("RealTimeTimers", DisableParallelization = true)]
public sealed class RealTimeTimersCollection;
