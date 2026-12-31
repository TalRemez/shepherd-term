using System.Text.Json.Nodes;
using CliProgram = ShepherdTerm.Cli.Program;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Integration;
using ShepherdTerm.Core.Services.Updates;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Shepherd Term was called cmux: the first-run copy of the cmux data folder, the CMUX_* variables,
/// cmux-era agent hooks, the old webhook variable / env file and the old update repository. Temp
/// folders and files only; never %LOCALAPPDATA%\cmux, %LOCALAPPDATA%\ShepherdTerm or ~/.claude.
/// </summary>
public sealed class LegacyCmuxCompatTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sterm-test-legacy-" + Guid.NewGuid().ToString("N"));
    private readonly string _legacy;
    private readonly string _home;

    public LegacyCmuxCompatTests()
    {
        Directory.CreateDirectory(_root);
        _legacy = Path.Combine(_root, "cmux");
        _home = Path.Combine(_root, "ShepherdTerm");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static Func<string, string?> Env(params (string Name, string Value)[] vars)
    {
        var map = vars.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);
        return name => map.GetValueOrDefault(name);
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_legacy, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void SeedLegacyFolder()
    {
        Write("settings.json", """{ "fontSize": 15, "updateRepository": "TalRemez/cmux_windows" }""");
        Write("session.json", """{ "workspaces": [] }""");
        Write("pane-agents.json", "{}");
        Write("teams-ask-state.json", "{}");
        Write(@"layouts\3 agents.json", """{ "name": "3 agents" }""");
        Write(@"agent\conversations.json", "[]");
        Write("cmux.env", "CMUX_TEAMS_WEBHOOK_URL=https://example.invalid/hook\n");
        Write("daemon-debug.log", "noise");
        Write(@"logs\restore.log", "noise");
        Write(@"logs\terminal\2026-12-29\x.txt", "transcript");
    }

    // ── Data folder migration ───────────────────────────────────

    [Fact]
    [Trait("OS", "Windows")]
    public void Migrate_NewFolderMissing_CopiesStateAndKeepsTheOldFolderUnchanged()
    {
        if (!OperatingSystem.IsWindows()) return; // the cmux migration exists only on Windows
        SeedLegacyFolder();
        var before = Directory.GetFiles(_legacy, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, File.ReadAllText);

        var result = LegacyDataMigration.Migrate(_legacy, _home);

        result.Outcome.Should().Be(LegacyMigrationOutcome.Migrated);
        result.Errors.Should().BeEmpty();
        File.ReadAllText(Path.Combine(_home, "settings.json")).Should().Contain("\"fontSize\": 15");
        File.Exists(Path.Combine(_home, "session.json")).Should().BeTrue();
        File.Exists(Path.Combine(_home, "pane-agents.json")).Should().BeTrue();
        File.Exists(Path.Combine(_home, "teams-ask-state.json")).Should().BeTrue();
        File.Exists(Path.Combine(_home, "layouts", "3 agents.json")).Should().BeTrue();
        File.Exists(Path.Combine(_home, "agent", "conversations.json")).Should().BeTrue();
        File.Exists(Path.Combine(_home, LegacyDataMigration.MarkerFileName)).Should().BeTrue();

        // Copy, never move: the old folder is exactly as it was.
        Directory.GetFiles(_legacy, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText)
            .Should().Equal(before);
    }

    [Fact]
    public void Migrate_SkipsLogs_AndCopiesCmuxEnvAsStermEnv()
    {
        SeedLegacyFolder();

        LegacyDataMigration.Migrate(_legacy, _home).Outcome.Should().Be(LegacyMigrationOutcome.Migrated);

        Directory.Exists(Path.Combine(_home, "logs")).Should().BeFalse();
        File.Exists(Path.Combine(_home, "daemon-debug.log")).Should().BeFalse();
        File.Exists(Path.Combine(_home, "cmux.env")).Should().BeFalse();
        File.ReadAllText(Path.Combine(_home, "sterm.env")).Should().Contain("CMUX_TEAMS_WEBHOOK_URL=");
    }

    [Fact]
    public void Migrate_NewFolderExists_DoesNothing()
    {
        SeedLegacyFolder();
        Directory.CreateDirectory(_home);
        File.WriteAllText(Path.Combine(_home, "settings.json"), "{}");

        LegacyDataMigration.Migrate(_legacy, _home).Outcome.Should().Be(LegacyMigrationOutcome.NothingToDo);

        File.ReadAllText(Path.Combine(_home, "settings.json")).Should().Be("{}");
        File.Exists(Path.Combine(_home, "session.json")).Should().BeFalse();
    }

    private void WriteHome(string relative, string content)
    {
        var path = Path.Combine(_home, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    [Trait("OS", "Windows")]
    public void Migrate_NewFolderHoldsOnlyLogs_MigratesAndKeepsTheLogs()
    {
        if (!OperatingSystem.IsWindows()) return; // the cmux migration exists only on Windows
        // The real upgrade that was skipped: a test run (or an early start) had written a debug log,
        // logs and an agent folder into the new home before the first real start.
        SeedLegacyFolder();
        WriteHome("daemon-debug.log", "[TerminalSession:ui-test] First DaemonWrite");
        WriteHome(@"logs\restore.log", "new log");
        Directory.CreateDirectory(Path.Combine(_home, "agent"));
        var legacyBefore = Directory.GetFiles(_legacy, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, File.ReadAllText);

        var result = LegacyDataMigration.Migrate(_legacy, _home);

        result.Outcome.Should().Be(LegacyMigrationOutcome.Migrated);
        File.ReadAllText(Path.Combine(_home, "settings.json")).Should().Contain("\"fontSize\": 15");
        File.Exists(Path.Combine(_home, "session.json")).Should().BeTrue();
        File.Exists(Path.Combine(_home, "pane-agents.json")).Should().BeTrue();
        File.Exists(Path.Combine(_home, "layouts", "3 agents.json")).Should().BeTrue();
        File.Exists(Path.Combine(_home, "agent", "conversations.json")).Should().BeTrue();
        File.ReadAllText(Path.Combine(_home, "sterm.env")).Should().Contain("CMUX_TEAMS_WEBHOOK_URL=");
        File.Exists(Path.Combine(_home, LegacyDataMigration.MarkerFileName)).Should().BeTrue();

        // The new folder's own logs are untouched; the old logs are not copied over them.
        File.ReadAllText(Path.Combine(_home, "daemon-debug.log")).Should().Contain("ui-test");
        File.ReadAllText(Path.Combine(_home, "logs", "restore.log")).Should().Be("new log");
        Directory.GetFiles(Path.Combine(_home, "logs"), "*", SearchOption.AllDirectories).Should().HaveCount(1);

        // No staging folder left behind; the old folder is exactly as it was.
        Directory.GetDirectories(_root).Select(Path.GetFileName).Should().BeEquivalentTo(["cmux", "ShepherdTerm"]);
        Directory.GetFiles(_legacy, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText)
            .Should().Equal(legacyBefore);

        LegacyDataMigration.Migrate(_legacy, _home).Outcome.Should().Be(LegacyMigrationOutcome.NothingToDo);
    }

    [Fact]
    [Trait("OS", "Windows")]
    public void Migrate_NewFolderWithLogsAndOtherFiles_NeverReplacesAnExistingFile()
    {
        if (!OperatingSystem.IsWindows()) return; // the cmux migration exists only on Windows
        SeedLegacyFolder();
        WriteHome("daemon-debug.log", "noise");
        WriteHome(@"agent\conversations.json", "[\"new\"]");

        LegacyDataMigration.Migrate(_legacy, _home).Outcome.Should().Be(LegacyMigrationOutcome.Migrated);

        File.ReadAllText(Path.Combine(_home, "agent", "conversations.json")).Should().Be("[\"new\"]");
        File.Exists(Path.Combine(_home, "settings.json")).Should().BeTrue();
        File.ReadAllText(Path.Combine(_home, LegacyDataMigration.MarkerFileName)).Should().Contain(Path.Combine("agent", "conversations.json"));
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("session.json")]
    [InlineData("pane-agents.json")]
    [InlineData(@"layouts\mine.json")]
    [Trait("OS", "Windows")]
    public void Migrate_NewFolderHasUserState_IsNotTouched(string stateItem)
    {
        if (!OperatingSystem.IsWindows()) return; // the cmux migration exists only on Windows
        SeedLegacyFolder();
        WriteHome("daemon-debug.log", "noise");
        WriteHome(stateItem, "mine");
        var before = Directory.GetFiles(_home, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);

        LegacyDataMigration.Migrate(_legacy, _home).Outcome.Should().Be(LegacyMigrationOutcome.NothingToDo);

        Directory.GetFiles(_home, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText)
            .Should().Equal(before);
        Directory.GetDirectories(_root).Select(Path.GetFileName).Should().BeEquivalentTo(["cmux", "ShepherdTerm"]);
    }

    [Fact]
    public void Migrate_NewFolderHasTheMarker_IsNotTouched()
    {
        // Migrated before, then the user deleted settings/session: never migrate a second time.
        SeedLegacyFolder();
        WriteHome(LegacyDataMigration.MarkerFileName, "done");
        WriteHome("daemon-debug.log", "noise");
        var before = Directory.GetFiles(_home, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);

        LegacyDataMigration.Migrate(_legacy, _home).Outcome.Should().Be(LegacyMigrationOutcome.NothingToDo);

        Directory.GetFiles(_home, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText)
            .Should().Equal(before);
    }

    [Fact]
    public void NeedsMigration_MissingOrLogsOnlyFolder_IsTrue_UserStateOrMarker_IsFalse()
    {
        LegacyDataMigration.NeedsMigration(_home).Should().BeTrue();
        WriteHome("daemon-debug.log", "noise");
        Directory.CreateDirectory(Path.Combine(_home, "logs"));
        LegacyDataMigration.NeedsMigration(_home).Should().BeTrue();
        Directory.CreateDirectory(Path.Combine(_home, "layouts"));
        LegacyDataMigration.NeedsMigration(_home).Should().BeFalse();
    }

    [Fact]
    public void Migrate_NoOldFolder_DoesNothingAndCreatesNothing()
    {
        LegacyDataMigration.Migrate(_legacy, _home).Outcome.Should().Be(LegacyMigrationOutcome.NothingToDo);
        Directory.Exists(_home).Should().BeFalse();
    }

    [Fact]
    public void Migrate_RunTwice_SecondRunDoesNothing_AndLeavesNoStagingFolder()
    {
        SeedLegacyFolder();
        LegacyDataMigration.Migrate(_legacy, _home).Outcome.Should().Be(LegacyMigrationOutcome.Migrated);
        File.WriteAllText(Path.Combine(_home, "settings.json"), "{ \"changed\": true }");

        LegacyDataMigration.Migrate(_legacy, _home).Outcome.Should().Be(LegacyMigrationOutcome.NothingToDo);

        File.ReadAllText(Path.Combine(_home, "settings.json")).Should().Contain("changed");
        Directory.GetDirectories(_root).Select(Path.GetFileName).Should().BeEquivalentTo(["cmux", "ShepherdTerm"]);
    }

    [Fact]
    public void Migrate_FileOpenByARunningCmux_IsStillCopied()
    {
        SeedLegacyFolder();
        using var open = new FileStream(Path.Combine(_legacy, "session.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        var result = LegacyDataMigration.Migrate(_legacy, _home);

        result.Outcome.Should().Be(LegacyMigrationOutcome.Migrated);
        File.ReadAllText(Path.Combine(_home, "session.json")).Should().Contain("workspaces");
    }

    [Fact]
    [Trait("OS", "Windows")]
    public void LegacyHome_DefaultAndNamedInstances_PointAtTheCmuxFolders_ExplicitHomeHasNone()
    {
        if (!OperatingSystem.IsWindows()) return; // the cmux migration exists only on Windows
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        ShepherdInstance.Resolve([], Env()).LegacyHome.Should().Be(Path.Combine(local, "cmux"));
        ShepherdInstance.Resolve([], Env(("STERM_INSTANCE", "demo"))).LegacyHome.Should().Be(Path.Combine(local, "cmux-demo"));
        ShepherdInstance.Resolve(["--home", _home], Env()).LegacyHome.Should().BeNull();
    }

    // ── Environment variables ───────────────────────────────────

    [Fact]
    public void Resolve_OnlyCmuxVariables_AreReadAsAFallback()
    {
        var instance = ShepherdInstance.Resolve([], Env(("CMUX_INSTANCE", "demo"), ("CMUX_HOME", _home)));
        instance.Name.Should().Be("demo");
        instance.Home.Should().Be(_home);
    }

    [Fact]
    public void Resolve_StermVariables_WinOverCmuxOnes()
    {
        var instance = ShepherdInstance.Resolve([], Env(("STERM_INSTANCE", "new"), ("CMUX_INSTANCE", "old")));
        instance.Name.Should().Be("new");
    }

    [Fact]
    public void ShellEnvironment_SeparateInstance_SetsTheNewAndTheLegacyNames()
    {
        var env = ShepherdInstance.Resolve(["--instance", "demo", "--home", _home], Env()).ShellEnvironment();
        env.Should().Contain("STERM_INSTANCE", "demo").And.Contain("CMUX_INSTANCE", "demo");
        env.Should().Contain("STERM_PIPE_TAG", "demo").And.Contain("CMUX_PIPE_TAG", "demo");
        env.Should().Contain("STERM_HOME", _home).And.Contain("CMUX_HOME", _home);
    }

    [Fact]
    public void PaneEnvironment_SetsStermAndLegacyCmuxIds()
    {
        var env = StermPaneEnvironment.For("ws", "s", "p");
        env["STERM_PANE_ID"].Should().Be("p");
        env["CMUX_PANE_ID"].Should().Be("p");
        env["STERM_SURFACE_ID"].Should().Be("s");
        env["CMUX_SURFACE_ID"].Should().Be("s");
        env["STERM_WORKSPACE_ID"].Should().Be("ws");
        env["CMUX_WORKSPACE_ID"].Should().Be("ws");
    }

    [Fact]
    public void Cli_ShellStartedByCmux_StillAttributesNotifyAndStateToItsPane()
    {
        var env = Env(("CMUX_PANE_ID", "p1"), ("CMUX_SURFACE_ID", "s1"), ("CMUX_WORKSPACE_ID", "w1"));

        var notify = CliProgram.BuildNotifyArgs(["--title", "t"], ask: false, env);
        notify["paneId"].Should().Be("p1");
        notify["surfaceId"].Should().Be("s1");
        notify["workspaceId"].Should().Be("w1");

        var state = CliProgram.BuildStateArgs(["working"], env, out var error);
        error.Should().BeNull();
        state!["paneId"].Should().Be("p1");
    }

    [Fact]
    public void Cli_StermPaneId_WinsOverTheLegacyOne()
    {
        var notify = CliProgram.BuildNotifyArgs(["--title", "t"], ask: false, Env(("STERM_PANE_ID", "new"), ("CMUX_PANE_ID", "old")));
        notify["paneId"].Should().Be("new");
    }

    [Fact]
    public void Cli_DefaultPipeTag_FallsBackToCmuxPipeTag()
    {
        CliProgram.DefaultPipeTag(Env(("CMUX_PIPE_TAG", "a"))).Should().Be("a");
        CliProgram.DefaultPipeTag(Env(("CMUX_INSTANCE", "b"))).Should().Be("b");
        CliProgram.DefaultPipeTag(Env(("STERM_PIPE_TAG", "n"), ("CMUX_PIPE_TAG", "o"))).Should().Be("n");
    }

    [Fact]
    public void Hook_ShellStartedByCmux_IsAttributedToItsPane()
    {
        var args = AgentHook.BuildPipeArgs("""{ "hook_event_name": "Stop", "session_id": "abc" }""", "claude", null, Env(("CMUX_PANE_ID", "p9")));
        args.Should().NotBeNull();
        args!["paneId"].Should().Be("p9");
    }

    [Fact]
    public void Pipes_TheLegacyCmuxPipeNameIsKnown_AndDiffersFromTheNewOne()
    {
        ShepherdInstance.LegacyAppPipeName.Should().Be("cmux");
        ShepherdInstance.Resolve([], Env()).AppPipeName.Should().Be("sterm");
        NamedPipeServer.ForPipeName("cmux").PipeName.Should().Be("cmux");
    }

    // ── Claude Code / Codex hooks written by cmux ───────────────

    private const string StermExe = @"C:\Users\me\AppData\Local\Programs\ShepherdTerm\sterm.exe";
    private const string StermCommand = "\"C:/Users/me/AppData/Local/Programs/ShepherdTerm/sterm.exe\" hook --agent claude";
    private const string CmuxCommand = "\\\"C:/Users/me/AppData/Local/Programs/cmux/cmux.exe\\\" hook --agent claude";

    private string LegacyClaudeSettings()
    {
        var path = Path.Combine(_root, "settings.json");
        var events = string.Join(",\n", ClaudeSettingsInstaller.Events.Select(e =>
            $$"""    "{{e}}": [ { "hooks": [ { "type": "command", "command": "{{CmuxCommand}}", "async": true, "timeout": 10 } ] } ]"""));
        File.WriteAllText(path, $$"""
            {
              "model": "opus",
              "hooks": {
            {{events}},
                "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "my-linter" } ] } ]
              }
            }
            """);
        return path;
    }

    private static IEnumerable<string> Commands(JsonObject root, string eventName) =>
        ((JsonArray)root["hooks"]![eventName]!)
            .SelectMany(g => (JsonArray)g!["hooks"]!)
            .Select(h => (string)h!["command"]!);

    [Fact]
    public void Claude_LegacyCmuxHooks_NeedRepair()
    {
        var installer = new ClaudeSettingsInstaller(LegacyClaudeSettings(), () => new DateTime(2026, 12, 30));
        installer.GetStatus(StermExe).State.Should().Be(ClaudeHookState.DifferentPath);
        installer.GetStatus(null).State.Should().Be(ClaudeHookState.DifferentPath);
        ClaudeSettingsInstaller.IsLegacyHookCommand("cmux hook --agent claude").Should().BeTrue();
        ClaudeSettingsInstaller.IsLegacyHookCommand(StermCommand).Should().BeFalse();
    }

    [Fact]
    public void Claude_Install_ReplacesLegacyCmuxHooks_InsteadOfAddingSecondOnes()
    {
        var path = LegacyClaudeSettings();
        var installer = new ClaudeSettingsInstaller(path, () => new DateTime(2026, 12, 30));

        var result = installer.Install(StermExe);

        result.Success.Should().BeTrue();
        result.Changed.Should().BeTrue();
        result.BackupPath.Should().NotBeNull();
        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        foreach (var eventName in ClaudeSettingsInstaller.Events)
            Commands(root, eventName).Should().Equal(StermCommand);
        Commands(root, "PreToolUse").Should().Equal("my-linter");
        ((string)root["model"]!).Should().Be("opus");
        File.ReadAllText(path).Should().NotContain("cmux");
        installer.GetStatus(StermExe).State.Should().Be(ClaudeHookState.Installed);

        // Idempotent afterwards.
        installer.Install(StermExe).Changed.Should().BeFalse();
    }

    [Fact]
    public void Claude_Remove_RemovesLegacyCmuxHooksToo()
    {
        var path = LegacyClaudeSettings();
        new ClaudeSettingsInstaller(path, () => new DateTime(2026, 12, 30)).Remove().Changed.Should().BeTrue();

        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        File.ReadAllText(path).Should().NotContain("cmux");
        Commands(root, "PreToolUse").Should().Equal("my-linter");
    }

    [Fact]
    public void Codex_Install_ReplacesTheLegacyCmuxNotifyLine()
    {
        var path = Path.Combine(_root, "config.toml");
        File.WriteAllText(path, "model = \"o3\"\nnotify = [\"C:/Users/me/AppData/Local/Programs/cmux/cmux.exe\", \"hook\", \"--agent\", \"codex\"]\n");
        var installer = new CodexConfigInstaller(path, () => new DateTime(2026, 12, 30));
        installer.GetStatus(StermExe).State.Should().Be(CodexNotifyState.DifferentPath);

        installer.Install(StermExe).Success.Should().BeTrue();

        File.ReadAllText(path).Should().Be("model = \"o3\"\n" + CodexConfigInstaller.NotifyLine(StermExe) + "\n");
        installer.GetStatus(StermExe).State.Should().Be(CodexNotifyState.Installed);
    }

    // ── Teams webhook, updates ──────────────────────────────────

    [Fact]
    public void Webhook_LegacyKeyInEnvFile_LegacyEnvFile_AndLegacyVariable_AreRead()
    {
        var envFile = Path.Combine(_root, "sterm.env");
        File.WriteAllText(envFile, "CMUX_TEAMS_WEBHOOK_URL=https://example.invalid/a\n");
        new TeamsWebhookUrlResolver(envFile, null, null, null).Resolve().Url.Should().Be("https://example.invalid/a");

        File.Delete(envFile);
        File.WriteAllText(Path.Combine(_root, "cmux.env"), "CMUX_TEAMS_WEBHOOK_URL=https://example.invalid/b\n");
        new TeamsWebhookUrlResolver(envFile, null, null, null).Resolve().Url.Should().Be("https://example.invalid/b");

        File.Delete(Path.Combine(_root, "cmux.env"));
        new TeamsWebhookUrlResolver(envFile, Env(("CMUX_TEAMS_WEBHOOK_URL", "https://example.invalid/c")), null, null)
            .Resolve().Url.Should().Be("https://example.invalid/c");
    }

    [Fact]
    public void Webhook_NewKeyWinsOverTheLegacyOne()
    {
        var envFile = Path.Combine(_root, "sterm.env");
        File.WriteAllText(envFile, "CMUX_TEAMS_WEBHOOK_URL=https://example.invalid/old\nSTERM_TEAMS_WEBHOOK_URL=https://example.invalid/new\n");
        new TeamsWebhookUrlResolver(envFile, null, null, null).Resolve().Url.Should().Be("https://example.invalid/new");
    }

    [Fact]
    public void Updates_SavedLegacyRepository_ChecksTheRenamedOne()
    {
        var settings = new ShepherdSettings { UpdateRepository = "TalRemez/cmux_windows" };
        UpdateService.EffectiveRepository(settings).Should().Be("TalRemez/shepherd-term");

        SettingsService.MigrateLegacyValues(settings);
        settings.UpdateRepository.Should().Be(UpdateService.DefaultRepository);

        var fork = new ShepherdSettings { UpdateRepository = "someone/fork" };
        SettingsService.MigrateLegacyValues(fork);
        fork.UpdateRepository.Should().Be("someone/fork");
    }
}
