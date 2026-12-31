using System.Collections.Concurrent;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Resume;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Services;

/// <summary>
/// App glue for "resume after restart": which panes come from session.json, what to do when their
/// session comes up (reattach vs resume mode, <see cref="PaneRestoreService"/>), and the periodic
/// process scan that records which agent runs in each pane (<see cref="PaneAgentTracker"/>).
/// </summary>
internal static class PaneResume
{
    private static readonly ConcurrentDictionary<string, TerminalSession> Sessions = new(StringComparer.Ordinal);
    private static readonly IProcessTreeProvider ProcessTree = new WindowsProcessTreeProvider();
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(10);
    private static Timer? _scanTimer;
    private static int _scanning;

    public static PaneAgentTracker Tracker { get; } = new();

    /// <summary>
    /// Agent records from Claude Code hooks (<c>sterm hook</c>), when that integration is present.
    /// They carry exact session ids; process detection fills in the agent kind and launch flags.
    /// </summary>
    public static IPaneAgentSessionSource? HookSource { get; set; }

    public static IPaneAgentSessionSource AgentSessions { get; } = new CompositeAgentSessionSource(() => HookSource, Tracker);

    public static PaneRestoreService Restore { get; } = new(
        new RestoreLog(),
        () => ResumeOptions.FromSettings(SettingsService.Current),
        Tracker);

    /// <summary>Registers every pane of a surface restored from session.json (before its sessions start).</summary>
    public static void ExpectRestore(Surface surface)
    {
        foreach (var leaf in surface.RootSplitNode.GetLeaves())
        {
            if (leaf.PaneId == null) continue;
            surface.PaneSnapshots.TryGetValue(leaf.PaneId, out var snapshot);
            Restore.ExpectRestore(leaf.PaneId, snapshot);
        }
    }

    /// <summary>The agent record to persist for a pane (also while its restore is still pending).</summary>
    public static AgentSessionInfo? AgentSessionFor(string paneId) =>
        AgentSessions.Get(paneId) ?? Restore.PendingAgent(paneId);

    public static string? PreferredWorkingDirectory(string paneId, string? fallback) =>
        Restore.PreferredWorkingDirectory(paneId, fallback);

    public static void OnReattached(string paneId, bool shellRunning) =>
        Restore.OnReattached(paneId, shellRunning);

    /// <summary>A new shell was started for the pane: resume mode if it was restored from the layout.</summary>
    /// <param name="promptBaseline">Prompts the session had drawn before the new shell started (0 for a new session).</param>
    public static void OnFreshShell(string paneId, TerminalSession session, string? workingDirectory, long promptBaseline = 0)
    {
        if (!Restore.IsExpected(paneId)) return;
        _ = Task.Run(() => Restore.OnFreshShellAsync(new TerminalSessionResumePane(session), workingDirectory, promptBaseline));
    }

    /// <summary>
    /// The daemon died under a running pane, which now gets a local shell: same as a restart, so
    /// offer to resume the agent that was running there.
    /// </summary>
    public static void ExpectRestoreAfterDaemonLoss(string paneId, string? workingDirectory) =>
        Restore.ExpectRestore(paneId, new PaneStateSnapshot
        {
            WorkingDirectory = workingDirectory,
            AgentSession = AgentSessionFor(paneId),
        });

    public static void Register(string paneId, TerminalSession session)
    {
        Sessions[paneId] = session;
        if (_scanTimer == null)
        {
            var timer = new Timer(_ => ScanOnce(), null, ScanInterval, ScanInterval);
            if (Interlocked.CompareExchange(ref _scanTimer, timer, null) != null)
                timer.Dispose();
        }
    }

    public static void Unregister(string paneId)
    {
        Sessions.TryRemove(paneId, out _);
        Tracker.Remove(paneId);
    }

    /// <summary>Feeds the quick-key bar's agent presence (agent kind from the command line, also for node installs).</summary>
    private static void ReportPresence(string paneId, AgentDetection detection, DateTimeOffset observedAt)
    {
        var presence = AgentQuickKeysHub.Presence;
        switch (detection.State)
        {
            case PaneProcessState.Agent when detection.Launch != null:
                presence.OnAgentProcess(paneId, detection.Launch.Agent);
                break;
            case PaneProcessState.Idle:
                presence.OnShellIdle(paneId, observedAt);
                break;
            case PaneProcessState.Other:
                presence.OnNoAgentProcess(paneId, observedAt);
                break;
        }
    }

    /// <summary>One detection pass over all panes: a Toolhelp snapshot, WMI only for agent candidates.</summary>
    private static void ScanOnce()
    {
        if (Interlocked.CompareExchange(ref _scanning, 1, 0) != 0) return;
        try
        {
            if (Sessions.IsEmpty || App.IsShuttingDown) return;
            var observedAt = DateTimeOffset.UtcNow;
            var processes = ProcessTree.GetProcesses();
            var now = DateTimeOffset.Now;
            foreach (var (paneId, session) in Sessions)
            {
                if (session.ShellProcessId is not int pid || pid <= 0) continue;
                var detection = AgentProcessDetector.Detect(pid, processes, ProcessTree.GetCommandLine);
                Tracker.Observe(paneId, detection, session.WorkingDirectory, session.PromptCount, now);
                ReportPresence(paneId, detection, observedAt);
            }
        }
        catch (Exception ex)
        {
            App.DaemonLog($"[PaneResume] agent scan failed: {ex.GetType().Name}");
        }
        finally
        {
            Volatile.Write(ref _scanning, 0);
        }
    }
}
