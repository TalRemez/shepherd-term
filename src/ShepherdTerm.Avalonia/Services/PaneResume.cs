using System.Collections.Concurrent;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Resume;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.Services;

/// <summary>
/// App glue for "resume after restart" (port of the WPF PaneResume): which panes come from
/// session.json, reattach vs resume mode when their session comes up (<see cref="PaneRestoreService"/>),
/// and the periodic process scan (Toolhelp/WMI on Windows, /proc on Linux, ps on macOS) that
/// records which agent runs in each pane. Resume mode never presses Enter (Core enforces it).
/// </summary>
public static class PaneResume
{
    private static readonly ConcurrentDictionary<string, TerminalSession> Sessions = new(StringComparer.Ordinal);
    private static readonly IProcessTreeProvider ProcessTree = ProcessTreeProviders.Default;
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(10);
    private static Timer? _scanTimer;
    private static int _scanning;

    public static PaneAgentTracker Tracker { get; } = new();

    /// <summary>Agent records from Claude Code hooks (<c>sterm hook</c>), with exact session ids.</summary>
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

    public static AgentSessionInfo? AgentSessionFor(string paneId) =>
        AgentSessions.Get(paneId) ?? Restore.PendingAgent(paneId);

    public static string? PreferredWorkingDirectory(string paneId, string? fallback) =>
        Restore.PreferredWorkingDirectory(paneId, fallback);

    public static void OnReattached(string paneId, bool shellRunning) => Restore.OnReattached(paneId, shellRunning);

    /// <summary>A new shell was started for the pane: resume mode if it was restored from the layout.</summary>
    public static void OnFreshShell(string paneId, TerminalSession session, string? workingDirectory, long promptBaseline = 0)
    {
        if (!Restore.IsExpected(paneId)) return;
        _ = Task.Run(() => Restore.OnFreshShellAsync(new TerminalSessionResumePane(session), workingDirectory, promptBaseline));
    }

    /// <summary>The daemon died under a running pane: offer to resume its agent in the new local shell.</summary>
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

    private static void ScanOnce()
    {
        if (Interlocked.CompareExchange(ref _scanning, 1, 0) != 0) return;
        try
        {
            if (Sessions.IsEmpty || AppServices.IsShuttingDown) return;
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
            AppServices.Log($"[PaneResume] agent scan failed: {ex.GetType().Name}");
        }
        finally
        {
            Volatile.Write(ref _scanning, 0);
        }
    }
}
