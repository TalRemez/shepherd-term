using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.ViewModels;

/// <summary>
/// A tab: its split layout and one terminal session per pane. Port of the WPF SurfaceViewModel:
/// daemon-backed sessions when the instance's daemon is connected (the UI-side session only
/// mirrors output; the daemon answers terminal queries), local shells otherwise, local fallback
/// when the daemon dies, and the resume/activity/notification wiring per pane.
/// </summary>
public partial class SurfaceViewModel : ObservableObject, IDisposable
{
    public Surface Surface { get; }
    private readonly string _workspaceId;
    private readonly NotificationService _notifications;
    private readonly Dictionary<string, TerminalSession> _sessions = [];
    private readonly Dictionary<string, List<string>> _paneCommandHistory = [];
    private readonly Dictionary<string, string?> _paneShells = [];
    // Accessed from the UI thread, the daemon listener thread and session-create tasks.
    private readonly HashSet<string> _daemonPanes = [];
    private volatile bool _disposed;

    private bool IsDaemonPane(string paneId) { lock (_daemonPanes) return _daemonPanes.Contains(paneId); }
    private bool AddDaemonPane(string paneId) { lock (_daemonPanes) return _daemonPanes.Add(paneId); }
    private bool RemoveDaemonPane(string paneId) { lock (_daemonPanes) return _daemonPanes.Remove(paneId); }
    private List<string> SnapshotDaemonPanes() { lock (_daemonPanes) return _daemonPanes.ToList(); }
    private void ClearDaemonPanes() { lock (_daemonPanes) _daemonPanes.Clear(); }

    [ObservableProperty] private string _name;
    [ObservableProperty] private SplitNode _rootNode;
    [ObservableProperty] private string? _focusedPaneId;
    [ObservableProperty] private bool _isZoomed;

    /// <summary>Worst agent status of this tab's panes (NeedsInput &gt; Working &gt; Idle &gt; None).</summary>
    [ObservableProperty] private PaneActivity _activity;
    /// <summary>"1 pane needs you · 2 working" for the tab tooltip.</summary>
    [ObservableProperty] private string _activityTooltip = "";

    /// <summary>The focused pane's working directory changed (any thread).</summary>
    public event Action<string>? WorkingDirectoryChanged;
    /// <summary>A pane's agent status changed (UI thread); the split host restyles that pane.</summary>
    public event Action<string, PaneActivityInfo>? PaneActivityChanged;

    /// <summary>Pane ids of this tab, in layout order.</summary>
    public IReadOnlyList<string> PaneIds => RootNode.GetLeaves()
        .Select(l => l.PaneId)
        .Where(id => !string.IsNullOrWhiteSpace(id))
        .Cast<string>()
        .ToList();

    public PaneActivityInfo GetPaneActivity(string paneId) => PaneActivityHub.Tracker.GetInfo(paneId);

    /// <summary>The pane's agent session: hook records combined with process detection (for resume).</summary>
    public AgentSessionInfo? GetAgentSession(string paneId) => PaneResume.AgentSessionFor(paneId);

    public void OnPaneActivityChanged(string paneId, PaneActivityInfo info)
    {
        PaneActivityChanged?.Invoke(paneId, info);
        RefreshActivity();
    }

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
            PaneActivityHub.OnPaneClosed(paneId);
    }

    /// <summary>The focused pane's shell process id.</summary>
    public int? ShellPid => FocusedPaneId == null ? null : GetSession(FocusedPaneId)?.ShellProcessId;

    public SurfaceViewModel(Surface surface, string workspaceId, NotificationService notifications)
    {
        Surface = surface;
        _workspaceId = workspaceId;
        _notifications = notifications;
        _name = surface.Name;
        _rootNode = surface.RootSplitNode;
        _focusedPaneId = surface.FocusedPaneId;

        var daemon = AppServices.Daemon;
        daemon.RawOutputReceived += OnDaemonRawOutput;
        daemon.CwdChanged += OnDaemonCwdChanged;
        daemon.SessionExited += OnDaemonSessionExited;
        daemon.Disconnected += OnDaemonDisconnected;
        daemon.Detached += OnDaemonDetached;

        foreach (var leaf in _rootNode.GetLeaves())
        {
            if (leaf.PaneId == null) continue;
            Surface.PaneSnapshots.TryGetValue(leaf.PaneId, out var snapshot);
            if (snapshot?.CommandHistory is { Count: > 0 })
            {
                _paneCommandHistory[leaf.PaneId] = snapshot.CommandHistory
                    .Select(AppServices.CommandLog.SanitizeCommandForStorage)
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Cast<string>()
                    .ToList();
            }
            PaneActivityHub.OnPaneRestored(leaf.PaneId, snapshot?.AgentSession);
            StartSession(leaf.PaneId, snapshot?.WorkingDirectory, snapshot, snapshot?.Shell);
        }

        if (_focusedPaneId == null && _rootNode.GetLeaves().FirstOrDefault()?.PaneId is { } first)
            FocusedPaneId = first;
    }

    // ── Daemon events (listener thread) ─────────────────────────

    private void OnDaemonRawOutput(string paneId, byte[] data)
    {
        if (!IsDaemonPane(paneId)) return;
        if (_sessions.TryGetValue(paneId, out var session))
            session.FeedOutput(data);
    }

    private void OnDaemonCwdChanged(string paneId, string dir)
    {
        if (!IsDaemonPane(paneId)) return;
        if (_sessions.TryGetValue(paneId, out var session))
            session.WorkingDirectory = dir;
        if (paneId == FocusedPaneId)
            WorkingDirectoryChanged?.Invoke(dir);
    }

    private void OnDaemonSessionExited(string paneId, int exitCode)
    {
        if (IsDaemonPane(paneId))
            RemoveDaemonPane(paneId);
    }

    private void OnDaemonDisconnected()
    {
        // Raised only for an unexpected loss (not our own Dispose): fall back to local shells.
        if (_disposed) return;
        var paneIds = SnapshotDaemonPanes();
        if (paneIds.Count == 0) return;
        AppServices.Log($"[DaemonDisconnected] Falling back {paneIds.Count} sessions to local shells");
        foreach (var paneId in paneIds)
        {
            if (!_sessions.TryGetValue(paneId, out var session)) continue;
            var cwd = session.WorkingDirectory;
            session.DaemonWrite = null;
            session.DaemonResize = null;
            try
            {
                // The agents died with the daemon: offer to resume them in the new local shells.
                PaneResume.ExpectRestoreAfterDaemonLoss(paneId, cwd);
                var promptBaseline = session.PromptCount;
                session.Start(command: _paneShells.GetValueOrDefault(paneId) ?? ConfiguredShell(), workingDirectory: cwd, environment: PaneEnvironment(paneId));
                PaneResume.OnFreshShell(paneId, session, cwd, promptBaseline);
            }
            catch (Exception ex)
            {
                AppServices.Log($"[DaemonDisconnected] {paneId} → local start failed: {ex.Message}");
            }
        }
        ClearDaemonPanes();
    }

    private void OnDaemonDetached(string paneId)
    {
        // Another Shepherd Term window attached this pane and took it over: stop driving it from here.
        if (_disposed || !RemoveDaemonPane(paneId)) return;
        if (!_sessions.TryGetValue(paneId, out var session)) return;
        session.DaemonWrite = static _ => Task.CompletedTask; // swallow input: no local shell, no daemon
        session.DaemonResize = static (_, _) => Task.CompletedTask;
        const string notice = "[Shepherd Term] This pane was opened in another Shepherd Term window and is detached here.";
        session.FeedOutput(Encoding.UTF8.GetBytes("\r\n" + (char)27 + "[33m" + notice + (char)27 + "[0m\r\n"));
    }

    // ── Panes ───────────────────────────────────────────────────

    public TerminalSession? GetSession(string paneId) => _sessions.GetValueOrDefault(paneId);

    public string GetPaneTitle(string paneId, string? fallbackTitle) =>
        Surface.PaneCustomNames.TryGetValue(paneId, out var custom) && !string.IsNullOrWhiteSpace(custom)
            ? custom
            : fallbackTitle ?? "Terminal";

    public void SetPaneCustomName(string paneId, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            Surface.PaneCustomNames.Remove(paneId);
        else
            Surface.PaneCustomNames[paneId] = name.Trim();
        OnPropertyChanged(nameof(RootNode));
    }

    /// <summary>The shell this pane was explicitly started with (null = default shell from settings).</summary>
    public string? GetPaneShell(string paneId) => _paneShells.GetValueOrDefault(paneId);

    public IReadOnlyList<string> GetCommandHistory(string paneId) =>
        _paneCommandHistory.TryGetValue(paneId, out var history) ? history.AsReadOnly() : [];

    private static bool ShouldCaptureTranscript(string reason) =>
        string.Equals(reason, "clear-terminal", StringComparison.OrdinalIgnoreCase)
            ? SettingsService.Current.CaptureTranscriptsOnClear
            : SettingsService.Current.CaptureTranscriptsOnClose;

    public string? CapturePaneTranscript(string paneId, string reason)
    {
        if (!ShouldCaptureTranscript(reason) || !_sessions.TryGetValue(paneId, out var session))
            return null;
        var text = session.Buffer.ExportPlainText(maxScrollbackLines: 20000);
        return string.IsNullOrWhiteSpace(text)
            ? null
            : AppServices.CommandLog.SaveTerminalTranscript(_workspaceId, Surface.Id, paneId, session.WorkingDirectory, text, reason);
    }

    public int CaptureAllPaneTranscripts(string reason) =>
        !ShouldCaptureTranscript(reason) ? 0 : PaneIds.Distinct().Count(p => CapturePaneTranscript(p, reason) != null);

    public void CapturePaneSnapshotsForPersistence() => CapturePaneStates(bufferCache: null);

    /// <summary>
    /// Autosave (UI thread): refreshes the cheap per-pane state but takes no buffer snapshot; the
    /// autosaver snapshots the returned live panes off the UI thread (AGENTS.md: never on the UI thread).
    /// </summary>
    public List<(string SurfaceId, string PaneId, TerminalSession Session)> PreparePaneStatesForAutoSave(PaneBufferSnapshotCache bufferCache)
        => CapturePaneStates(bufferCache);

    private List<(string SurfaceId, string PaneId, TerminalSession Session)> CapturePaneStates(PaneBufferSnapshotCache? bufferCache)
    {
        var live = new List<(string, string, TerminalSession)>();
        var active = PaneIds.ToHashSet();
        foreach (var paneId in active)
        {
            if (!_sessions.TryGetValue(paneId, out var session))
                continue;
            var state = Surface.PaneSnapshots.TryGetValue(paneId, out var existing) ? existing : new PaneStateSnapshot();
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
        foreach (var stale in Surface.PaneSnapshots.Keys.Where(id => !active.Contains(id)).ToList())
            Surface.PaneSnapshots.Remove(stale);
        return live;
    }

    public void RegisterCommandSubmission(string paneId, string command)
    {
        var sanitized = AppServices.CommandLog.SanitizeCommandForStorage(command);
        if (string.IsNullOrWhiteSpace(sanitized))
            return;
        AppendToCommandHistory(paneId, sanitized);
        var cwd = _sessions.TryGetValue(paneId, out var session) ? session.WorkingDirectory : null;
        AppServices.CommandLog.RecordManualCommandSubmission(paneId, _workspaceId, Surface.Id, sanitized, cwd);
    }

    /// <summary>A typed line addressed to the agent (<c>/agent …</c>): handled by the agent runtime instead of the shell.</summary>
    public bool TryHandlePaneCommand(string paneId, string command)
    {
        if (!_sessions.TryGetValue(paneId, out var session))
            return false;
        return AppServices.AgentRuntime.TryHandlePaneCommand(command, new Core.Services.Agent.AgentPaneContext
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
            _paneCommandHistory[paneId] = history = [];
        var trimmed = command.Trim();
        if (trimmed.Length == 0)
            return;
        if (history.Count == 0 || !string.Equals(history[^1], trimmed, StringComparison.Ordinal))
            history.Add(trimmed);
        while (history.Count > 500)
            history.RemoveAt(0);
    }

    // ── Sessions ────────────────────────────────────────────────

    /// <summary>
    /// Creates the pane's session right away (restored snapshot included, so the window paints at
    /// once) and connects it when the daemon connect has finished: daemon-backed when the daemon is
    /// there, a local shell otherwise. Unlike the WPF app, the UI thread never waits for the daemon
    /// (that wait used to delay the first window by up to 5 s on a cold start).
    /// </summary>
    private TerminalSession StartSession(string paneId, string? workingDirectory = null, PaneStateSnapshot? restoredState = null, string? shell = null)
    {
        var effectiveShell = shell ?? ConfiguredShell();
        _paneShells[paneId] = shell; // explicit override only (null = settings default)

        // Saved snapshot dimensions avoid a spurious resize on reconnect.
        var session = new TerminalSession(paneId, restoredState?.BufferSnapshot?.Cols ?? 120, restoredState?.BufferSnapshot?.Rows ?? 30);
        WireSessionEvents(session, paneId);
        // The app-side snapshot first: before any shell or daemon output can arrive.
        if (restoredState?.BufferSnapshot != null)
            session.RestoreBufferSnapshot(restoredState.BufferSnapshot);
        _sessions[paneId] = session;

        var connect = AppServices.DaemonConnectTask;
        if (connect.IsCompleted)
            Connect();
        else
            connect.ContinueWith(_ => Dispatcher.UIThread.Post(Connect), TaskScheduler.Default);
        return session;

        void Connect()
        {
            if (_disposed || !_sessions.TryGetValue(paneId, out var current) || !ReferenceEquals(current, session))
                return; // closed before the daemon answered
            if (connect.IsCompletedSuccessfully && connect.Result)
            {
                try
                {
                    ConnectDaemonSession(session, paneId, workingDirectory, restoredState, effectiveShell);
                    return;
                }
                catch (Exception ex)
                {
                    AppServices.Log($"[StartSession:{paneId}] Daemon session failed: {ex.Message}");
                }
            }
            StartLocalShell(session, paneId, workingDirectory, restoredState, effectiveShell);
        }
    }

    private void ConnectDaemonSession(TerminalSession session, string paneId, string? workingDirectory, PaneStateSnapshot? restoredState, string? shell)
    {
        var daemon = AppServices.Daemon;
        session.DaemonWrite = data => daemon.WriteAsync(paneId, data);
        session.DaemonResize = (cols, rows) => daemon.ResizeAsync(paneId, cols, rows);
        AddDaemonPane(paneId);

        // The pane has its real size by now (the view resized the session while we waited).
        int cols, rows;
        using (session.LockForRead())
            (cols, rows) = (session.Buffer.Cols, session.Buffer.Rows);
        var cwd = PaneResume.PreferredWorkingDirectory(paneId, workingDirectory ?? restoredState?.WorkingDirectory);
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await daemon.CreateSessionAsync(paneId, cols, rows, cwd, command: shell, environment: PaneEnvironment(paneId));
                if (result == null)
                {
                    FallBackToLocal();
                    return;
                }
                session.RemoteProcessId = result.ProcessId;
                if (!string.IsNullOrEmpty(result.WorkingDirectory))
                    session.WorkingDirectory = result.WorkingDirectory;
                // Restored pane: live shell → reattach as is (nothing typed); new shell → resume mode.
                if (result.IsExisting)
                    PaneResume.OnReattached(paneId, result.IsRunning);
                else
                    PaneResume.OnFreshShell(paneId, session, cwd);

                if (result.IsExisting && result.IsRunning && await daemon.GetSnapshotAsync(paneId) is { } json)
                {
                    try
                    {
                        if (TerminalBufferSnapshot.FromJson(json) is { } snapshot)
                            session.RestoreBufferSnapshot(snapshot);
                    }
                    catch (Exception ex)
                    {
                        AppServices.Log($"[DaemonSession:{paneId}] Snapshot restore error: {ex.Message}");
                    }
                    // No synthetic Enter: the snapshot already holds the live prompt line.
                }
            }
            catch (Exception ex)
            {
                AppServices.Log($"[DaemonSession:{paneId}] Exception — falling back to local: {ex.Message}");
                FallBackToLocal();
            }
        });

        void FallBackToLocal()
        {
            RemoveDaemonPane(paneId);
            session.DaemonWrite = null;
            session.DaemonResize = null;
            session.Start(command: shell, workingDirectory: cwd, environment: PaneEnvironment(paneId));
            PaneResume.OnFreshShell(paneId, session, cwd);
        }
    }

    private void StartLocalShell(TerminalSession session, string paneId, string? workingDirectory, PaneStateSnapshot? restoredState, string? shell)
    {
        var cwd = PaneResume.PreferredWorkingDirectory(paneId, workingDirectory ?? restoredState?.WorkingDirectory);
        session.Start(command: shell, workingDirectory: cwd, environment: PaneEnvironment(paneId));
        PaneResume.OnFreshShell(paneId, session, cwd);
    }

    /// <summary>STERM_PANE_ID / STERM_SURFACE_ID / STERM_WORKSPACE_ID (and CMUX_*) for this pane's shell.</summary>
    private Dictionary<string, string> PaneEnvironment(string paneId) =>
        StermPaneEnvironment.For(_workspaceId, Surface.Id, paneId, AppServices.Instance.ShellEnvironment());

    private static string? ConfiguredShell()
    {
        var shell = SettingsService.Current.DefaultShell;
        return string.IsNullOrWhiteSpace(shell) ? null : shell;
    }

    private void WireSessionEvents(TerminalSession session, string paneId)
    {
        PaneResume.Register(paneId, session);
        session.WorkingDirectoryChanged += dir =>
        {
            if (paneId == FocusedPaneId)
                WorkingDirectoryChanged?.Invoke(dir);
        };
        PaneActivityHub.Wire(session, paneId);
        PaneNotificationRelay.Wire(session, _notifications, _workspaceId, Surface.Id, paneId);
        session.ShellPromptMarker += (marker, payload) =>
        {
            AppServices.CommandLog.HandlePromptMarker(paneId, _workspaceId, Surface.Id, marker, payload, session.WorkingDirectory);
            if (marker == 'B' && AppServices.CommandLog.SanitizeCommandForStorage(payload) is { Length: > 0 } sanitized)
                AppendToCommandHistory(paneId, sanitized);
        };
    }

    // ── Layout ──────────────────────────────────────────────────

    [RelayCommand] public void SplitRight() => SplitFocused(SplitDirection.Vertical);
    [RelayCommand] public void SplitDown() => SplitFocused(SplitDirection.Horizontal);

    public void SplitFocused(SplitDirection direction, string? shell = null)
    {
        if (FocusedPaneId == null) return;
        var node = RootNode.FindNode(FocusedPaneId);
        if (node == null || !node.IsLeaf) return;
        var newChild = node.Split(direction);
        if (newChild.PaneId != null)
        {
            var cwd = GetSession(FocusedPaneId)?.WorkingDirectory;
            StartSession(newChild.PaneId, cwd, null, shell ?? _paneShells.GetValueOrDefault(FocusedPaneId));
            FocusedPaneId = newChild.PaneId;
        }
        OnPropertyChanged(nameof(RootNode));
    }

    /// <summary>Starts sessions for every pane of a layout that has none yet (layout presets, equalize).</summary>
    public void EnsureSessions(Func<string, (string? Cwd, string? Shell)>? paneSetup = null)
    {
        foreach (var paneId in PaneIds)
        {
            if (_sessions.ContainsKey(paneId)) continue;
            var (cwd, shell) = paneSetup?.Invoke(paneId) ?? (null, null);
            StartSession(paneId, cwd, null, shell);
        }
        OnPropertyChanged(nameof(RootNode));
    }

    [RelayCommand] public void ClosePane() => ClosePane(FocusedPaneId);

    public void ClosePane(string? paneId)
    {
        if (paneId == null) return;
        CapturePaneTranscript(paneId, "pane-close");
        PaneActivityHub.OnPaneClosed(paneId);
        var next = RootNode.GetNextLeaf(paneId) ?? RootNode.GetPreviousLeaf(paneId);
        if (_sessions.TryGetValue(paneId, out var session))
        {
            if (RemoveDaemonPane(paneId))
                _ = AppServices.Daemon.CloseSessionAsync(paneId);
            session.Dispose();
            _sessions.Remove(paneId);
        }
        Surface.PaneCustomNames.Remove(paneId);
        Surface.PaneSnapshots.Remove(paneId);
        PaneResume.Unregister(paneId);
        _paneCommandHistory.Remove(paneId);
        _paneShells.Remove(paneId);

        if (RootNode.GetLeaves().Count() <= 1) return; // the last pane stays
        RootNode.Remove(paneId);
        if (paneId == FocusedPaneId)
            FocusedPaneId = next?.PaneId;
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
        if (FocusedPaneId != null && RootNode.GetNextLeaf(FocusedPaneId)?.PaneId is { } next)
            FocusPane(next);
    }

    [RelayCommand]
    public void FocusPreviousPane()
    {
        if (FocusedPaneId != null && RootNode.GetPreviousLeaf(FocusedPaneId)?.PaneId is { } prev)
            FocusPane(prev);
    }

    [RelayCommand] public void ToggleZoom() => IsZoomed = !IsZoomed;

    public void EqualizePanes()
    {
        RootNode.Equalize();
        OnPropertyChanged(nameof(RootNode));
    }

    /// <summary>Replaces the layout (presets): closes panes that are gone, starts the new ones.</summary>
    public void ReplaceLayout(SplitNode root, Func<string, (string? Cwd, string? Shell)>? paneSetup = null)
    {
        var keep = root.GetLeaves().Select(l => l.PaneId).Where(id => id != null).ToHashSet();
        foreach (var paneId in PaneIds.Where(p => !keep.Contains(p)).ToList())
        {
            CapturePaneTranscript(paneId, "pane-close");
            PaneActivityHub.OnPaneClosed(paneId);
            if (_sessions.Remove(paneId, out var session))
            {
                if (RemoveDaemonPane(paneId))
                    _ = AppServices.Daemon.CloseSessionAsync(paneId);
                session.Dispose();
            }
            PaneResume.Unregister(paneId);
        }
        RootNode = root;
        Surface.RootSplitNode = root;
        EnsureSessions(paneSetup);
        FocusedPaneId = root.GetLeaves().FirstOrDefault()?.PaneId;
    }

    partial void OnFocusedPaneIdChanged(string? value) => Surface.FocusedPaneId = value;
    partial void OnNameChanged(string value) => Surface.Name = value;
    partial void OnRootNodeChanged(SplitNode value) => Surface.RootSplitNode = value;

    public void Dispose()
    {
        _disposed = true;
        CapturePaneSnapshotsForPersistence();
        var daemon = AppServices.Daemon;
        daemon.RawOutputReceived -= OnDaemonRawOutput;
        daemon.CwdChanged -= OnDaemonCwdChanged;
        daemon.SessionExited -= OnDaemonSessionExited;
        daemon.Disconnected -= OnDaemonDisconnected;
        daemon.Detached -= OnDaemonDetached;
        // Release pane ownership on the daemon without killing the shells (they persist).
        foreach (var paneId in SnapshotDaemonPanes())
            daemon.DetachSession(paneId);
        foreach (var paneId in _sessions.Keys)
            PaneResume.Unregister(paneId);
        foreach (var session in _sessions.Values)
            session.Dispose();
        _sessions.Clear();
        ClearDaemonPanes();
        _paneShells.Clear();
    }
}
