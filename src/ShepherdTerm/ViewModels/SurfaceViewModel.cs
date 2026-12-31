using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.ViewModels;

public partial class SurfaceViewModel : ObservableObject, IDisposable
{
    public Surface Surface { get; }
    private readonly string _workspaceId;
    private readonly NotificationService _notificationService;
    private readonly Dictionary<string, TerminalSession> _sessions = [];
    private readonly Dictionary<string, List<string>> _paneCommandHistory = [];
    private readonly Dictionary<string, string?> _paneShells = [];
    // Accessed from the UI thread, the daemon listen thread and session-create tasks.
    private readonly HashSet<string> _daemonPanes = [];
    private volatile bool _disposed;

    private bool IsDaemonPane(string paneId) { lock (_daemonPanes) return _daemonPanes.Contains(paneId); }
    private bool AddDaemonPane(string paneId) { lock (_daemonPanes) return _daemonPanes.Add(paneId); }
    private bool RemoveDaemonPane(string paneId) { lock (_daemonPanes) return _daemonPanes.Remove(paneId); }
    private List<string> SnapshotDaemonPanes() { lock (_daemonPanes) return _daemonPanes.ToList(); }
    private void ClearDaemonPanes() { lock (_daemonPanes) _daemonPanes.Clear(); }
    private readonly HashSet<string> _daemonOutputLogged = [];
    private static readonly object _daemonWaitLock = new();
    private static bool _daemonWaitDone;

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private SplitNode _rootNode;

    [ObservableProperty]
    private string? _focusedPaneId;

    [ObservableProperty]
    private bool _isZoomed;

    public event Action<string>? WorkingDirectoryChanged;

    /// <summary>Worst agent status of this tab's panes (NeedsInput &gt; Working &gt; Idle &gt; None).</summary>
    [ObservableProperty]
    private PaneActivity _activity;

    /// <summary>"1 pane needs you · 2 working" for the tab tooltip.</summary>
    [ObservableProperty]
    private string _activityTooltip = "";

    /// <summary>A pane's agent status changed (UI thread). The split container recolors that pane.</summary>
    public event Action<string, PaneActivityInfo>? PaneActivityChanged;

    /// <summary>Pane ids of this tab, in layout order.</summary>
    public IReadOnlyList<string> PaneIds => RootNode.GetLeaves()
        .Select(l => l.PaneId)
        .Where(id => !string.IsNullOrWhiteSpace(id))
        .Cast<string>()
        .ToList();

    public PaneActivityInfo GetPaneActivity(string paneId) => ShepherdTerm.Services.PaneActivityHub.Tracker.GetInfo(paneId);

    /// <summary>The agent session last reported by the pane's hooks (null when none).</summary>
    /// <summary>The pane's agent session: hook records combined with process detection (for resume).</summary>
    public AgentSessionInfo? GetAgentSession(string paneId) => ShepherdTerm.Services.PaneResume.AgentSessionFor(paneId);

    /// <summary>Called by the activity hub on the UI thread.</summary>
    public void OnPaneActivityChanged(string paneId, PaneActivityInfo info)
    {
        PaneActivityChanged?.Invoke(paneId, info);
        RefreshActivity();
    }

    /// <summary>Counts of this tab's panes per state (and how many need attention the user hasn't seen).</summary>
    public (int NeedsInput, int Unseen, int Working, int Idle) ActivityCounts()
    {
        int needs = 0, unseen = 0, working = 0, idle = 0;
        foreach (var paneId in PaneIds)
        {
            var info = GetPaneActivity(paneId);
            switch (info.State)
            {
                case PaneActivity.NeedsInput:
                    needs++;
                    if (info.NeedsAttention) unseen++;
                    break;
                case PaneActivity.Working: working++; break;
                case PaneActivity.Idle: idle++; break;
            }
        }
        return (needs, unseen, working, idle);
    }

    public void RefreshActivity()
    {
        var (needs, _, working, idle) = ActivityCounts();
        Activity = needs > 0 ? PaneActivity.NeedsInput
            : working > 0 ? PaneActivity.Working
            : idle > 0 ? PaneActivity.Idle
            : PaneActivity.None;
        ActivityTooltip = PaneActivityTracker.Describe(needs, working, idle);
    }

    /// <summary>The tab is being closed by the user: forget its panes' status and agent sessions.</summary>
    public void ForgetPanes()
    {
        foreach (var paneId in PaneIds)
            ShepherdTerm.Services.PaneActivityHub.OnPaneClosed(paneId);
    }

    /// <summary>Gets the shell process PID from the focused pane session.</summary>
    public int? ShellPid
    {
        get
        {
            if (FocusedPaneId == null) return null;
            var session = GetSession(FocusedPaneId);
            return session?.ProcessId;
        }
    }

    public SurfaceViewModel(Surface surface, string workspaceId, NotificationService notificationService)
    {
        Surface = surface;
        _workspaceId = workspaceId;
        _notificationService = notificationService;
        _name = surface.Name;
        _rootNode = surface.RootSplitNode;
        _focusedPaneId = surface.FocusedPaneId;

        // Wire daemon events for session persistence
        var daemon = App.DaemonClient;
        daemon.RawOutputReceived += OnDaemonRawOutput;
        daemon.CwdChanged += OnDaemonCwdChanged;
        daemon.TitleChanged += OnDaemonTitleChanged;
        daemon.SessionExited += OnDaemonSessionExited;
        daemon.BellReceived += OnDaemonBellReceived;
        daemon.Disconnected += OnDaemonDisconnected;
        daemon.Detached += OnDaemonDetached;

        // Start terminal sessions for all leaf nodes
        foreach (var leaf in _rootNode.GetLeaves())
        {
            if (leaf.PaneId != null)
            {
                Surface.PaneSnapshots.TryGetValue(leaf.PaneId, out var snapshot);
                if (snapshot?.CommandHistory is { Count: > 0 })
                {
                    _paneCommandHistory[leaf.PaneId] = snapshot.CommandHistory
                        .Select(App.CommandLogService.SanitizeCommandForStorage)
                        .Where(c => !string.IsNullOrWhiteSpace(c))
                        .Cast<string>()
                        .ToList();
                }

                ShepherdTerm.Services.PaneActivityHub.OnPaneRestored(leaf.PaneId, snapshot?.AgentSession);
                StartSession(leaf.PaneId, snapshot?.WorkingDirectory, snapshot, snapshot?.Shell);
            }
        }

        if (_focusedPaneId == null)
        {
            var firstLeaf = _rootNode.GetLeaves().FirstOrDefault();
            if (firstLeaf?.PaneId != null)
                FocusedPaneId = firstLeaf.PaneId;
        }
    }

    private void OnDaemonRawOutput(string paneId, byte[] data)
    {
        if (!IsDaemonPane(paneId)) return;
        if (_sessions.TryGetValue(paneId, out var session))
            session.FeedOutput(data);
    }

    private void OnDaemonCwdChanged(string paneId, string dir)
    {
        if (!IsDaemonPane(paneId)) return;
        // Update the session's WorkingDirectory so it's captured in snapshots
        if (_sessions.TryGetValue(paneId, out var session))
            session.WorkingDirectory = dir;
        if (paneId == FocusedPaneId)
            WorkingDirectoryChanged?.Invoke(dir);
    }

    private void OnDaemonTitleChanged(string paneId, string title)
    {
        if (!IsDaemonPane(paneId)) return;
    }

    private void OnDaemonSessionExited(string paneId, int exitCode)
    {
        if (!IsDaemonPane(paneId)) return;
        RemoveDaemonPane(paneId);
    }

    private void OnDaemonBellReceived(string paneId)
    {
        if (!IsDaemonPane(paneId)) return;
    }

    private void OnDaemonDisconnected()
    {
        // DaemonClient only raises Disconnected for unexpected loss (never for its own Dispose on
        // app exit), so this is a real daemon crash/kill.
        if (_disposed)
            return;

        // Daemon died — fall back all daemon sessions to local ConPTY
        var paneIds = SnapshotDaemonPanes();
        if (paneIds.Count == 0) return;

        DaemonLog($"[DaemonDisconnected] Falling back {paneIds.Count} sessions to local ConPTY");

        foreach (var paneId in paneIds)
        {
            if (!_sessions.TryGetValue(paneId, out var session)) continue;

            var cwd = session.WorkingDirectory;
            session.DaemonWrite = null;
            session.DaemonResize = null;

            try
            {
                // The agents died with the daemon: offer to resume them in the new local shells.
                ShepherdTerm.Services.PaneResume.ExpectRestoreAfterDaemonLoss(paneId, cwd);
                var promptBaseline = session.PromptCount;
                session.Start(command: _paneShells.GetValueOrDefault(paneId) ?? GetConfiguredShell(), workingDirectory: cwd, environment: PaneEnvironment(paneId));
                ShepherdTerm.Services.PaneResume.OnFreshShell(paneId, session, cwd, promptBaseline);
                DaemonLog($"[DaemonDisconnected] {paneId} → local session started");
            }
            catch (Exception ex)
            {
                DaemonLog($"[DaemonDisconnected] {paneId} → local start failed: {ex.Message}");
            }
        }

        ClearDaemonPanes();
    }

    private void OnDaemonDetached(string paneId)
    {
        // Another Shepherd Term window attached this pane and took it over: stop driving it from here.
        if (_disposed || !RemoveDaemonPane(paneId)) return;
        if (!_sessions.TryGetValue(paneId, out var session)) return;

        DaemonLog($"[DaemonDetached] {paneId} taken over by another client");
        session.DaemonWrite = static _ => Task.CompletedTask; // swallow input: no local shell, no daemon
        session.DaemonResize = static (_, _) => Task.CompletedTask;
        const string notice = "[Shepherd Term] This pane was opened in another Shepherd Term window and is detached here.";
        session.FeedOutput(System.Text.Encoding.UTF8.GetBytes(
            "\r\n" + (char)27 + "[33m" + notice + (char)27 + "[0m\r\n"));
    }

    public TerminalSession? GetSession(string paneId)
    {
        return _sessions.GetValueOrDefault(paneId);
    }

    public string GetPaneTitle(string paneId, string? fallbackTitle)
    {
        if (Surface.PaneCustomNames.TryGetValue(paneId, out var custom) && !string.IsNullOrWhiteSpace(custom))
            return custom;

        return fallbackTitle ?? "Terminal";
    }

    public void SetPaneCustomName(string paneId, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            Surface.PaneCustomNames.Remove(paneId);
        else
            Surface.PaneCustomNames[paneId] = name.Trim();

        OnPropertyChanged(nameof(RootNode));
    }

    public IReadOnlyList<string> GetCommandHistory(string paneId)
    {
        return _paneCommandHistory.TryGetValue(paneId, out var history)
            ? history.AsReadOnly()
            : [];
    }

    private static bool ShouldCaptureTranscript(string reason)
    {
        var settings = SettingsService.Current;

        if (string.Equals(reason, "clear-terminal", StringComparison.OrdinalIgnoreCase))
            return settings.CaptureTranscriptsOnClear;

        return settings.CaptureTranscriptsOnClose;
    }

    public string? CapturePaneTranscript(string paneId, string reason)
    {
        if (!ShouldCaptureTranscript(reason))
            return null;

        if (!_sessions.TryGetValue(paneId, out var session))
            return null;

        var text = session.Buffer.ExportPlainText(maxScrollbackLines: 20000);
        if (string.IsNullOrWhiteSpace(text))
            return null;

        return App.CommandLogService.SaveTerminalTranscript(
            _workspaceId,
            Surface.Id,
            paneId,
            session.WorkingDirectory,
            text,
            reason);
    }

    public int CaptureAllPaneTranscripts(string reason)
    {
        if (!ShouldCaptureTranscript(reason))
            return 0;

        int captured = 0;

        var paneIds = RootNode.GetLeaves()
            .Select(l => l.PaneId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var paneId in paneIds)
        {
            if (CapturePaneTranscript(paneId, reason) != null)
                captured++;
        }

        return captured;
    }

    public void CapturePaneSnapshotsForPersistence() => CapturePaneStates(bufferCache: null);

    /// <summary>
    /// Autosave (UI thread): refreshes the cheap per-pane state (cwd, shell, agent, history) but
    /// takes no buffer snapshot; a pane keeps the latest snapshot <paramref name="bufferCache"/>
    /// took. Returns the live panes, whose buffers the autosaver snapshots off the UI thread.
    /// </summary>
    public List<(string SurfaceId, string PaneId, TerminalSession Session)> PreparePaneStatesForAutoSave(PaneBufferSnapshotCache bufferCache)
        => CapturePaneStates(bufferCache);

    private List<(string SurfaceId, string PaneId, TerminalSession Session)> CapturePaneStates(PaneBufferSnapshotCache? bufferCache)
    {
        var live = new List<(string SurfaceId, string PaneId, TerminalSession Session)>();
        var activePaneIds = RootNode.GetLeaves()
            .Select(l => l.PaneId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Cast<string>()
            .ToHashSet();

        foreach (var paneId in activePaneIds)
        {
            if (!_sessions.TryGetValue(paneId, out var session))
                continue;

            var state = Surface.PaneSnapshots.TryGetValue(paneId, out var existing)
                ? existing
                : new PaneStateSnapshot();

            state.CapturedAt = DateTime.UtcNow;
            state.WorkingDirectory = session.WorkingDirectory;
            state.Shell = _paneShells.GetValueOrDefault(paneId);
            state.BufferSnapshot = bufferCache == null
                ? session.CreateBufferSnapshot(maxScrollbackLines: PaneBufferSnapshotCache.MaxScrollbackLines)
                : bufferCache.Track(session) ?? state.BufferSnapshot;
            state.AgentSession = GetAgentSession(paneId);
            live.Add((Surface.Id, paneId, session));

            if (_paneCommandHistory.TryGetValue(paneId, out var history))
                state.CommandHistory = history.TakeLast(500).ToList();

            Surface.PaneSnapshots[paneId] = state;
        }

        var stalePaneIds = Surface.PaneSnapshots.Keys.Where(id => !activePaneIds.Contains(id)).ToList();
        foreach (var paneId in stalePaneIds)
            Surface.PaneSnapshots.Remove(paneId);
        return live;
    }

    public void RegisterCommandSubmission(string paneId, string command)
    {
        var sanitized = App.CommandLogService.SanitizeCommandForStorage(command);
        if (string.IsNullOrWhiteSpace(sanitized))
            return;

        AppendToCommandHistory(paneId, sanitized);

        var cwd = _sessions.TryGetValue(paneId, out var session)
            ? session.WorkingDirectory
            : null;

        App.CommandLogService.RecordManualCommandSubmission(
            paneId,
            _workspaceId,
            Surface.Id,
            sanitized,
            cwd);
    }

    public bool TryHandlePaneCommand(string paneId, string command)
    {
        if (!_sessions.TryGetValue(paneId, out var session))
            return false;

        return App.AgentRuntime.TryHandlePaneCommand(
            command,
            new ShepherdTerm.Core.Services.Agent.AgentPaneContext
            {
                WorkspaceId = _workspaceId,
                SurfaceId = Surface.Id,
                PaneId = paneId,
                WorkingDirectory = session.WorkingDirectory,
                WriteToPane = text =>
                {
                    if (!string.IsNullOrEmpty(text))
                        session.Write(text);
                },
            });
    }

    private void AppendToCommandHistory(string paneId, string command)
    {
        if (!_paneCommandHistory.TryGetValue(paneId, out var history))
        {
            history = [];
            _paneCommandHistory[paneId] = history;
        }

        var trimmed = command.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        if (history.Count == 0 || !string.Equals(history[^1], trimmed, StringComparison.Ordinal))
            history.Add(trimmed);

        while (history.Count > 500)
            history.RemoveAt(0);
    }

    private TerminalSession StartSession(string paneId, string? workingDirectory = null, PaneStateSnapshot? restoredState = null, string? shell = null)
    {
        var effectiveShell = shell ?? GetConfiguredShell();
        // Store the explicit override (null = use default shell from settings)
        _paneShells[paneId] = shell;

        // Wait for daemon connect task (includes starting daemon if needed).
        // First pane blocks up to 5s; subsequent panes get the cached result instantly.
        lock (_daemonWaitLock)
        {
            if (!_daemonWaitDone)
            {
                DaemonLog($"[StartSession:{paneId}] Waiting for daemon connect task...");
                try { App.DaemonConnectTask.Wait(5000); }
                catch { /* timeout or connect failure — proceed with local */ }
                _daemonWaitDone = true;
            }
        }

        var daemonReady = App.DaemonConnectTask.IsCompletedSuccessfully
                          && App.DaemonConnectTask.Result;

        DaemonLog($"[StartSession:{paneId}] daemonReady={daemonReady}, IsConnected={App.DaemonClient.IsConnected}, TaskStatus={App.DaemonConnectTask.Status}");

        // Try daemon-backed session first
        if (daemonReady)
        {
            try
            {
                return StartDaemonSession(paneId, workingDirectory, restoredState, effectiveShell);
            }
            catch (Exception ex)
            {
                DaemonLog($"[StartSession:{paneId}] Daemon session failed: {ex.Message}");
            }
        }

        DaemonLog($"[StartSession:{paneId}] Using LOCAL session");
        return StartLocalSession(paneId, workingDirectory, restoredState, effectiveShell);
    }

    private static void DaemonLog(string message) => App.DaemonLog(message);

    private TerminalSession StartDaemonSession(string paneId, string? workingDirectory, PaneStateSnapshot? restoredState, string? shell)
    {
        // Use saved snapshot dimensions if available (avoids spurious resize on reconnect)
        var initCols = restoredState?.BufferSnapshot?.Cols ?? 120;
        var initRows = restoredState?.BufferSnapshot?.Rows ?? 30;
        var session = new TerminalSession(paneId, initCols, initRows);
        WireSessionEvents(session, paneId);

        // Restore the app-side snapshot before any daemon output or the async daemon snapshot
        // can arrive, so this stale copy never overwrites newer live state.
        if (restoredState?.BufferSnapshot != null)
            session.RestoreBufferSnapshot(restoredState.BufferSnapshot);

        // Set daemon delegates so Write/Resize route through daemon
        var daemon = App.DaemonClient;
        session.DaemonWrite = data => daemon.WriteAsync(paneId, data);
        session.DaemonResize = (cols, rows) => daemon.ResizeAsync(paneId, cols, rows);

        _sessions[paneId] = session;
        AddDaemonPane(paneId);

        var effectiveCwd = ShepherdTerm.Services.PaneResume.PreferredWorkingDirectory(paneId, workingDirectory ?? restoredState?.WorkingDirectory);

        // Create/attach session on daemon asynchronously
        _ = Task.Run(async () =>
        {
            try
            {
                DaemonLog($"[DaemonSession:{paneId}] Calling CreateSessionAsync ({initCols}x{initRows})...");
                // The shell too (preset pane shell or Settings → default shell); without it the
                // daemon always started its auto-detected shell. Ignored when reattaching.
                var result = await daemon.CreateSessionAsync(
                    paneId, initCols, initRows, effectiveCwd, command: shell, environment: PaneEnvironment(paneId));

                if (result == null)
                {
                    DaemonLog($"[DaemonSession:{paneId}] CreateSessionAsync returned NULL — falling back to local");
                    RemoveDaemonPane(paneId);
                    session.DaemonWrite = null;
                    session.DaemonResize = null;
                    session.Start(command: shell, workingDirectory: effectiveCwd, environment: PaneEnvironment(paneId));
                    ShepherdTerm.Services.PaneResume.OnFreshShell(paneId, session, effectiveCwd);
                    return;
                }

                DaemonLog($"[DaemonSession:{paneId}] CreateSessionAsync OK: IsExisting={result.IsExisting}, IsRunning={result.IsRunning}, Cwd={result.WorkingDirectory}");

                // Lets Teams answers tell whether the agent the shell was running has exited.
                session.RemoteProcessId = result.ProcessId;

                // Set working directory from daemon response
                if (!string.IsNullOrEmpty(result.WorkingDirectory))
                    session.WorkingDirectory = result.WorkingDirectory;

                // Restored pane: live shell → reattach as is; new shell (reboot, killed daemon) → resume mode.
                if (result.IsExisting)
                    ShepherdTerm.Services.PaneResume.OnReattached(paneId, result.IsRunning);
                else
                    ShepherdTerm.Services.PaneResume.OnFreshShell(paneId, session, effectiveCwd);

                // If reconnecting to an existing daemon session, get the live buffer snapshot
                if (result.IsExisting && result.IsRunning)
                {
                    DaemonLog($"[DaemonSession:{paneId}] Reconnecting — fetching daemon snapshot...");
                    var snapshotJson = await daemon.GetSnapshotAsync(paneId);
                    if (snapshotJson != null)
                    {
                        try
                        {
                            var snapshot = TerminalBufferSnapshot.FromJson(snapshotJson);
                            if (snapshot != null)
                            {
                                session.RestoreBufferSnapshot(snapshot);
                                DaemonLog($"[DaemonSession:{paneId}] Snapshot restored ({snapshotJson.Length} chars)");
                            }
                        }
                        catch (Exception ex)
                        {
                            DaemonLog($"[DaemonSession:{paneId}] Snapshot restore error: {ex.Message}");
                        }
                    }
                    else
                    {
                        DaemonLog($"[DaemonSession:{paneId}] GetSnapshotAsync returned null");
                    }

                    // No synthetic Enter here: the daemon parses all shell output, so its
                    // snapshot already contains the live prompt line. Sending CR would execute
                    // whatever was left typed on that line before the app was closed.
                }
            }
            catch (Exception ex)
            {
                DaemonLog($"[DaemonSession:{paneId}] Exception — falling back to local: {ex.Message}");
                RemoveDaemonPane(paneId);
                session.DaemonWrite = null;
                session.DaemonResize = null;
                session.Start(command: shell, workingDirectory: effectiveCwd, environment: PaneEnvironment(paneId));
                ShepherdTerm.Services.PaneResume.OnFreshShell(paneId, session, effectiveCwd);
            }
        });

        return session;
    }

    /// <summary>STERM_PANE_ID / STERM_SURFACE_ID / STERM_WORKSPACE_ID for this pane's shell.</summary>
    private Dictionary<string, string> PaneEnvironment(string paneId) =>
        StermPaneEnvironment.For(_workspaceId, Surface.Id, paneId, App.Instance.ShellEnvironment());

    private static string? GetConfiguredShell()
    {
        var shell = SettingsService.Current.DefaultShell;
        return string.IsNullOrWhiteSpace(shell) ? null : shell;
    }

    private TerminalSession StartLocalSession(string paneId, string? workingDirectory, PaneStateSnapshot? restoredState, string? shell)
    {
        var session = new TerminalSession(paneId);
        WireSessionEvents(session, paneId);

        _sessions[paneId] = session;

        // Restore before starting the shell so the snapshot cannot overwrite its first output.
        if (restoredState?.BufferSnapshot != null)
            session.RestoreBufferSnapshot(restoredState.BufferSnapshot);

        var cwd = ShepherdTerm.Services.PaneResume.PreferredWorkingDirectory(paneId, workingDirectory ?? restoredState?.WorkingDirectory);
        session.Start(command: shell, workingDirectory: cwd, environment: PaneEnvironment(paneId));
        ShepherdTerm.Services.PaneResume.OnFreshShell(paneId, session, cwd);

        return session;
    }

    private void WireSessionEvents(TerminalSession session, string paneId)
    {
        ShepherdTerm.Services.PaneResume.Register(paneId, session);

        session.WorkingDirectoryChanged += dir =>
        {
            if (paneId == FocusedPaneId)
                WorkingDirectoryChanged?.Invoke(dir);
        };

        ShepherdTerm.Services.PaneActivityHub.Wire(session, paneId);

        ShepherdTerm.Services.PaneNotificationRelay.Wire(
            session, _notificationService, _workspaceId, Surface.Id, paneId,
            System.Windows.Application.Current?.Dispatcher);

        session.ShellPromptMarker += (marker, payload) =>
        {
            App.CommandLogService.HandlePromptMarker(
                paneId,
                _workspaceId,
                Surface.Id,
                marker,
                payload,
                session.WorkingDirectory);

            if (marker == 'B')
            {
                var sanitized = App.CommandLogService.SanitizeCommandForStorage(payload);
                if (!string.IsNullOrWhiteSpace(sanitized))
                    AppendToCommandHistory(paneId, sanitized);
            }
        };
    }

    [RelayCommand]
    public void SplitRight()
    {
        SplitFocused(SplitDirection.Vertical);
    }

    [RelayCommand]
    public void SplitDown()
    {
        SplitFocused(SplitDirection.Horizontal);
    }

    public void SplitFocused(SplitDirection direction, string? shell = null)
    {
        if (FocusedPaneId == null) return;

        var node = RootNode.FindNode(FocusedPaneId);
        if (node == null || !node.IsLeaf) return;

        var newChild = node.Split(direction);
        if (newChild.PaneId != null)
        {
            var currentSession = GetSession(FocusedPaneId);
            var cwd = currentSession?.WorkingDirectory;
            var effectiveShell = shell ?? _paneShells.GetValueOrDefault(FocusedPaneId);
            StartSession(newChild.PaneId, cwd, null, effectiveShell);
            FocusedPaneId = newChild.PaneId;
        }

        // Trigger UI update
        OnPropertyChanged(nameof(RootNode));
    }

    public void OpenPaneWithShell(string shellPath)
    {
        SplitFocused(SplitDirection.Vertical, shellPath);
    }

    [RelayCommand]
    public void ClosePane()
    {
        ClosePane(FocusedPaneId);
    }

    public void ClosePane(string? paneId)
    {
        if (paneId == null) return;

        CapturePaneTranscript(paneId, "pane-close");
        ShepherdTerm.Services.TeamsNotificationBridge.OnPaneClosed(paneId);
        ShepherdTerm.Services.PaneActivityHub.OnPaneClosed(paneId);

        // Get adjacent pane before removal
        var nextLeaf = RootNode.GetNextLeaf(paneId) ?? RootNode.GetPreviousLeaf(paneId);
        string? nextPaneId = nextLeaf?.PaneId;

        // Stop and remove the session
        if (_sessions.TryGetValue(paneId, out var session))
        {
            if (RemoveDaemonPane(paneId))
                _ = App.DaemonClient.CloseSessionAsync(paneId);
            session.Dispose();
            _sessions.Remove(paneId);
        }

        Surface.PaneCustomNames.Remove(paneId);
        Surface.PaneSnapshots.Remove(paneId);
        ShepherdTerm.Services.PaneResume.Unregister(paneId);
        _paneCommandHistory.Remove(paneId);
        _paneShells.Remove(paneId);

        // If this is the only pane, don't remove it
        var leaves = RootNode.GetLeaves().ToList();
        if (leaves.Count <= 1) return;

        RootNode.Remove(paneId);

        if (paneId == FocusedPaneId)
            FocusedPaneId = nextPaneId;

        OnPropertyChanged(nameof(RootNode));
        RefreshActivity();
    }

    public void FocusPane(string paneId)
    {
        FocusedPaneId = paneId;
        Surface.FocusedPaneId = paneId;
    }

    [RelayCommand]
    public void FocusNextPane()
    {
        if (FocusedPaneId == null) return;
        var next = RootNode.GetNextLeaf(FocusedPaneId);
        if (next?.PaneId != null)
            FocusPane(next.PaneId);
    }

    [RelayCommand]
    public void FocusPreviousPane()
    {
        if (FocusedPaneId == null) return;
        var prev = RootNode.GetPreviousLeaf(FocusedPaneId);
        if (prev?.PaneId != null)
            FocusPane(prev.PaneId);
    }


    [RelayCommand]
    public void ToggleZoom() => IsZoomed = !IsZoomed;

    public void EqualizePanes()
    {
        RootNode.Equalize();
        OnPropertyChanged(nameof(RootNode));
    }

    partial void OnFocusedPaneIdChanged(string? value)
    {
        Surface.FocusedPaneId = value;
    }

    partial void OnNameChanged(string value)
    {
        Surface.Name = value;
    }

    public void Dispose()
    {
        _disposed = true;
        CapturePaneSnapshotsForPersistence();

        // Unwire daemon events
        var daemon = App.DaemonClient;
        daemon.RawOutputReceived -= OnDaemonRawOutput;
        daemon.CwdChanged -= OnDaemonCwdChanged;
        daemon.TitleChanged -= OnDaemonTitleChanged;
        daemon.SessionExited -= OnDaemonSessionExited;
        daemon.BellReceived -= OnDaemonBellReceived;
        daemon.Disconnected -= OnDaemonDisconnected;
        daemon.Detached -= OnDaemonDetached;

        // Release pane ownership on the daemon without killing the shells (they persist).
        foreach (var paneId in SnapshotDaemonPanes())
            daemon.DetachSession(paneId);

        foreach (var paneId in _sessions.Keys)
            ShepherdTerm.Services.PaneResume.Unregister(paneId);
        foreach (var session in _sessions.Values)
            session.Dispose();
        _sessions.Clear();
        ClearDaemonPanes();
        _paneShells.Clear();
    }
}
