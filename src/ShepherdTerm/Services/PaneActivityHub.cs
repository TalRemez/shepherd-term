using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.ViewModels;

namespace ShepherdTerm.Services;

/// <summary>
/// App glue for the agent status colors: feeds <see cref="PaneActivityTracker"/> from the panes'
/// sessions, notifications, Teams answers, hooks and focus, recomputes on a UI-thread timer
/// (never per output chunk), and pushes state changes into the view models on the UI thread.
/// Also owns the per-pane agent session records (<c>sterm hook</c>).
/// </summary>
public static class PaneActivityHub
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ProcessScanInterval = TimeSpan.FromSeconds(3);

    private static MainViewModel? _viewModel;
    private static Window? _mainWindow;
    private static DispatcherTimer? _timer;
    private static DateTime _lastProcessScan;
    private static int _scanning;
    private static int _flushQueued;
    private static int _lastNeedsAttention;
    private static readonly Throttle SoundThrottle = new(TimeSpan.FromSeconds(5));

    private static PaneActivityOptions _options = new();
    public static PaneActivityTracker Tracker { get; } = new(options: () => _options);

    /// <summary>Agent session per pane, persisted to pane-agents.json (loaded in <see cref="Attach"/>).</summary>
    public static PaneAgentSessionStore AgentSessions { get; private set; } = new(null);

    public static AgentHookHandler HookHandler { get; private set; } = new(Tracker, AgentSessions);

    /// <summary>Starts the hub for the main view model (before the session is restored).</summary>
    public static void Attach(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        if (_timer != null)
            return;

        AgentSessions = new PaneAgentSessionStore(PaneAgentSessionStore.DefaultPath) { Log = LogError };
        AgentSessions.Load();
        // Resume after restart prefers the exact session id reported by the agent's hooks.
        PaneResume.HookSource = AgentSessions;
        HookHandler = new AgentHookHandler(Tracker, AgentSessions)
        {
            PaneExists = pane => FindSurface(pane) != null,
            Notify = RaiseHookNotification,
            ReportsEnabled = () => SettingsService.Current.AttentionFromHooks,
            NotificationsEnabled = () => SettingsService.Current.AttentionHookCreatesNotification,
        };

        Tracker.StateChanged += OnStateChanged;
        App.NotificationService.NotificationAdded += n =>
        {
            // Updates (`sterm notify --update`, OSC "[update]") are informational: the agent isn't waiting.
            if (!string.IsNullOrEmpty(n.PaneId) && !n.IsUpdate)
            {
                Tracker.OnAttention(n.PaneId);
                QueueFlush();
            }
        };
        TeamsNotificationBridge.Ask.Processor.Answered += e =>
        {
            Tracker.OnAnswerDelivered(e.Question.PaneId);
            QueueFlush();
        };
        TeamsNotificationBridge.Ask.QuestionIssued += q =>
        {
            Tracker.OnAttention(q.PaneId, AttentionSource.TeamsQuestion);
            QueueFlush();
        };

        ApplySettings();
        SettingsService.SettingsChanged += () => Application.Current?.Dispatcher.BeginInvoke(ApplySettings);
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
                ApplySettings();
        };

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TickInterval };
        _timer.Tick += (_, _) => OnTimer();
        _timer.Start();

        if (Application.Current != null)
            Application.Current.Exit += (_, _) => AgentSessions.Flush();
    }

    /// <summary>The main window: focus (acknowledges what the user looks at) and the taskbar flash.</summary>
    public static void AttachWindow(Window window)
    {
        _mainWindow = window;
        window.Activated += (_, _) => Flush();
    }

    private static void ApplySettings()
    {
        try
        {
            var s = SettingsService.Current;
            _options = PaneActivityOptions.FromSettings(s);
            ActivityVisualSettings.Set(ActivityVisualOptions.FromSettings(s, SystemParameters.ClientAreaAnimation));
            _viewModel?.RefreshActivity();
        }
        catch (Exception ex)
        {
            LogError($"apply settings: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ── Session wiring (called by SurfaceViewModel) ─────────────

    /// <summary>Feeds a pane's session into the tracker. Handlers run on the read thread: field updates only.</summary>
    public static void Wire(TerminalSession session, string paneId)
    {
        session.RawOutputReceived += data => Tracker.OnOutput(paneId, data.Length);
        session.BellReceived += () =>
        {
            Tracker.OnBell(paneId);
            QueueFlush();
        };
        session.PromptDrawn += () =>
        {
            Tracker.OnPromptDrawn(paneId);
            AgentQuickKeysHub.Presence.OnPromptDrawn(paneId);
            QueueFlush();
        };
        session.ProgressChanged += (state, _) => Tracker.OnProgress(paneId, state);
    }

    /// <summary>The user typed into the pane (UI thread).</summary>
    public static void OnLocalInput(string paneId)
    {
        Tracker.OnLocalInput(paneId);
        Flush();
    }

    /// <summary>The user closed the pane: forget its state and agent session.</summary>
    public static void OnPaneClosed(string paneId)
    {
        Tracker.RemovePane(paneId);
        AgentSessions.Remove(paneId);
        AgentQuickKeysHub.OnPaneClosed(paneId);
    }

    /// <summary>A pane restored from session.json: keep its agent session record (unless a newer one is known).</summary>
    public static void OnPaneRestored(string paneId, AgentSessionInfo? session) => AgentSessions.Merge(paneId, session);

    // ── Pipe commands (UI thread) ───────────────────────────────

    public static string HandleStateCommand(Dictionary<string, string> args) =>
        Tracker.HandleStateCommand(args, pane => FindSurface(pane) != null);

    public static string HandleHookCommand(Dictionary<string, string> args)
    {
        var reply = HookHandler.Handle(args);
        // The quick-key bar shows while an agent runs (any hook event but SessionEnd).
        if (args.GetValueOrDefault("paneId") is { } pane && FindSurface(pane.Trim()) != null)
            AgentQuickKeysHub.OnHook(args);
        return reply;
    }

    private static void RaiseHookNotification(AgentHookNotification n)
    {
        var surface = FindSurface(n.PaneId);
        var workspace = surface == null ? null : _viewModel?.Workspaces.FirstOrDefault(w => w.Surfaces.Contains(surface));
        App.NotificationService.AddNotification(
            workspace?.Workspace.Id ?? n.WorkspaceId ?? "", surface?.Surface.Id ?? n.SurfaceId ?? "", n.PaneId,
            n.Title, null, n.Body, NotificationSource.Cli);
    }

    // ── Recompute and publish ───────────────────────────────────

    /// <summary>Recompute soon on the UI thread (coalesced; for events raised on read threads).</summary>
    private static void QueueFlush()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || Interlocked.Exchange(ref _flushQueued, 1) == 1)
            return;
        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _flushQueued, 0);
            Flush();
        });
    }

    /// <summary>Recompute now. UI thread only.</summary>
    public static void Flush()
    {
        try
        {
            UpdateFocus();
            Tracker.Tick();
        }
        catch (Exception ex)
        {
            LogError($"tick: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void OnTimer()
    {
        Flush();
        if (DateTime.UtcNow - _lastProcessScan >= ProcessScanInterval)
        {
            _lastProcessScan = DateTime.UtcNow;
            ScanProcesses();
        }
    }

    private static void UpdateFocus()
    {
        var focused = _viewModel?.SelectedWorkspace?.SelectedSurface?.FocusedPaneId;
        var active = _mainWindow == null
            || (_mainWindow.IsActive && _mainWindow.WindowState != System.Windows.WindowState.Minimized);
        Tracker.SetFocus(focused, active);
    }

    /// <summary>Which panes run an agent / any child process (one Toolhelp snapshot, off the UI thread).</summary>
    private static void ScanProcesses()
    {
        if (_viewModel == null || Interlocked.Exchange(ref _scanning, 1) == 1)
            return;
        var panes = new List<(string Pane, int Pid)>();
        foreach (var workspace in _viewModel.Workspaces)
        {
            foreach (var surface in workspace.Surfaces)
            {
                foreach (var paneId in surface.PaneIds)
                {
                    if (surface.GetSession(paneId)?.ShellProcessId is int pid and > 0)
                        panes.Add((paneId, pid));
                }
            }
        }
        _ = Task.Run(() =>
        {
            try
            {
                var observedAt = DateTimeOffset.UtcNow;
                var names = ShellChildProcesses.ChildNames(panes.Select(p => p.Pid).ToList());
                if (names == null)
                    return;
                foreach (var (pane, pid) in panes)
                {
                    var children = names.GetValueOrDefault(pid) ?? [];
                    var agentType = children.Select(AgentDetector.MatchName).FirstOrDefault(t => t != AgentType.None);
                    var agent = agentType != AgentType.None;
                    Tracker.SetProcessHints(pane, agent, children.Count > 0);
                    // Quick-key bar: a direct agent child (claude.exe) shows it, an idle shell hides it.
                    // Script-host installs (node) are found by PaneResume's command-line scan.
                    if (PaneAgentPresence.AgentName(agentType) is { } agentName)
                        AgentQuickKeysHub.Presence.OnAgentProcess(pane, agentName);
                    else if (children.Count == 0)
                        AgentQuickKeysHub.Presence.OnShellIdle(pane, observedAt);
                }
            }
            catch (Exception ex)
            {
                LogError($"process scan: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _scanning, 0);
            }
        });
    }

    private static void OnStateChanged(string paneId, PaneActivityInfo info)
    {
        // Tick runs on the UI thread, but RemovePane may not.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => OnStateChanged(paneId, info));
            return;
        }
        try
        {
            var surface = FindSurface(paneId);
            surface?.OnPaneActivityChanged(paneId, info);
            var workspace = surface == null ? null : _viewModel?.Workspaces.FirstOrDefault(w => w.Surfaces.Contains(surface));
            workspace?.RefreshActivity();
            if (_viewModel != null)
            {
                _viewModel.RefreshActivityCounts();
                MaybeFlashTaskbar(_viewModel.ActivityNeedsAttentionCount);
            }
        }
        catch (Exception ex)
        {
            LogError($"state changed pane={paneId}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static SurfaceViewModel? FindSurface(string paneId)
    {
        if (_viewModel == null || string.IsNullOrEmpty(paneId))
            return null;
        foreach (var workspace in _viewModel.Workspaces)
        {
            foreach (var surface in workspace.Surfaces)
            {
                if (surface.GetSession(paneId) != null)
                    return surface;
            }
        }
        return null;
    }

    // ── Attention actions: sound, taskbar flash, pop-up ─────────

    private static void MaybeFlashTaskbar(int needsAttention)
    {
        var previous = _lastNeedsAttention;
        _lastNeedsAttention = needsAttention;
        if (needsAttention <= previous)
            return;
        var s = SettingsService.Current;
        if (!s.AgentStatusEnabled)
            return;
        // Throttled: several panes (or a bell burst plus the hook's notification) can start needing
        // you within moments; one sound is enough.
        if (s.AttentionPlaySound && SoundThrottle.TryEnter())
            System.Media.SystemSounds.Exclamation.Play();
        if (_mainWindow == null || _mainWindow.IsActive)
            return;
        var hwnd = new WindowInteropHelper(_mainWindow).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        if (s.AgentStatusPopWindow)
            PopWithoutFocus(hwnd);

        if (s.AgentStatusFlashTaskbar)
        {
            // Flash the taskbar button and caption until the user switches to Shepherd Term, not just a few
            // blinks that are easy to miss.
            var info = new FlashWInfo
            {
                cbSize = (uint)Marshal.SizeOf<FlashWInfo>(),
                hwnd = hwnd,
                dwFlags = FlashwAll | FlashwTimerNoFg,
                uCount = 0,
                dwTimeout = 0,
            };
            FlashWindowEx(ref info);
        }
    }

    /// <summary>
    /// Restores Shepherd Term if minimized and raises it above other windows without activating it, so text
    /// the user is typing elsewhere doesn't land in Shepherd Term. Windows doesn't let a background app take
    /// focus anyway; this only makes the window visible.
    /// </summary>
    private static void PopWithoutFocus(IntPtr hwnd)
    {
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SwShowNoActivate);
        // Briefly topmost, then back to normal z-order: ends up above other windows, unfocused.
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        SetWindowPos(hwnd, HwndNoTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    private const uint FlashwAll = 0x3;
    private const uint FlashwTimerNoFg = 0xC;
    private const int SwShowNoActivate = 4;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNoTopmost = new(-2);
    private const uint SwpNoSize = 0x1;
    private const uint SwpNoMove = 0x2;
    private const uint SwpNoActivate = 0x10;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWInfo
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashWInfo pwfi);

    private static void LogError(string message)
    {
        // Status colors are cosmetic: never throw, but never fail silently either.
        System.Diagnostics.Debug.WriteLine($"[PaneActivity] {message}");
        try { App.DaemonLog($"[PaneActivity] ERROR {message}"); }
        catch (Exception) { /* logging must not throw */ }
    }
}
