using System.IO;
using System.Windows;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Agent;
using ShepherdTerm.Services;

namespace ShepherdTerm;

public partial class App : Application
{
    // First, before any other static (the services below read and create files in the data
    // folder): copy the cmux-era data folder on the first run after the rename.
    private static readonly LegacyMigrationResult LegacyMigration = ShepherdPaths.EnsureMigrated();

    private NamedPipeServer? _pipeServer;
    private NamedPipeServer? _legacyPipeServer;

    public static NotificationService NotificationService { get; } = new();
    public static NamedPipeServer? PipeServer { get; private set; }
    public static SnippetService SnippetService { get; } = new();
    public static CommandLogService CommandLogService { get; } = new();
    public static AgentConversationStoreService AgentConversationStore { get; } = new();
    public static AgentRuntimeService AgentRuntime { get; } =
        new(AgentConversationStore, () => PipeServer?.OnCommand is { } handler ? new AgentPipeCommandHandler(handler) : null);
    /// <summary>This process's instance (<c>--instance</c>/<c>--home</c> or STERM_INSTANCE/STERM_HOME; default: pipes "sterm"/"sterm-daemon", %LOCALAPPDATA%\ShepherdTerm).</summary>
    public static ShepherdInstance Instance { get; } = ShepherdInstance.Current;
    public static DaemonClient DaemonClient { get; } = new(Instance.DaemonPipeName);
    public static Task<bool> DaemonConnectTask { get; private set; } = Task.FromResult(false);

    /// <summary>Set at the start of OnExit, before the daemon client is torn down.</summary>
    public static bool IsShuttingDown { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Add global exception handlers to diagnose crashes
        DispatcherUnhandledException += (s, args) =>
        {
            System.Diagnostics.Debug.WriteLine($"[CRASH] DispatcherUnhandledException: {args.Exception}");
            System.Windows.MessageBox.Show($"Unexpected error: {args.Exception.Message}\n\n{args.Exception.StackTrace}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            System.Diagnostics.Debug.WriteLine($"[CRASH] UnhandledException: {ex}");
            System.Windows.MessageBox.Show($"Fatal error: {ex?.Message}\n\n{ex?.StackTrace}", "Fatal Error", MessageBoxButton.OK, MessageBoxImage.Error);
        };

        // Start the named pipe server for CLI communication
        _pipeServer = new NamedPipeServer(Instance.Name);
        PipeServer = _pipeServer;
        _pipeServer.Start();

        // Formerly cmux: Claude Code / Codex hooks installed by cmux run the old cmux.exe, which talks
        // to the "cmux" pipe. Serve it too (same handler) until the user re-runs `sterm integrate`,
        // unless an old cmux app is still running and owns it.
        if (Instance.IsDefaultInstance && !NamedPipeClient.PipeNameExists(ShepherdInstance.LegacyAppPipeName))
        {
            _legacyPipeServer = NamedPipeServer.ForPipeName(ShepherdInstance.LegacyAppPipeName);
            _legacyPipeServer.OnCommand = (command, args) =>
                _pipeServer.OnCommand?.Invoke(command, args)
                ?? Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new { error = "No handler registered" }));
            _legacyPipeServer.Start();
        }

        if (LegacyMigration.Outcome != LegacyMigrationOutcome.NothingToDo)
            DaemonLog($"[App] Data folder migration from cmux: {LegacyMigration.Outcome} {LegacyMigration.Message} ({LegacyMigration.Errors.Count} error(s))");

        // Daemon connect: try existing daemon first, then start one if needed.
        // Sessions wait for this task before deciding local vs daemon mode.
        // Connects to a running daemon (or starts one) and applies the version policy: an outdated
        // daemon with no live sessions is shut down and replaced by the current exe; an outdated
        // daemon with live sessions is kept (DaemonClient.IsDaemonOutdated / StatusMessage).
        DaemonConnectTask = Task.Run(() =>
        {
            DaemonLog("[App] Connecting to daemon...");
            var connected = DaemonClient.ConnectOrStartDaemon(300);
            DaemonLog(connected
                ? $"[App] Daemon connected (outdated={DaemonClient.IsDaemonOutdated}, legacy={DaemonClient.IsLegacyDaemon})"
                : "[App] Daemon unavailable; sessions will run locally");
            if (connected) DaemonClient.RaiseConnected();
            return connected;
        });

        // Wire up Windows toast notifications
        NotificationService.NotificationAdded += notification =>
        {
            // Application.MainWindow is UI-affine: hop over if a notification arrives off-thread.
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(() => ShowToastIfInactive(notification));
                return;
            }
            ShowToastIfInactive(notification);
        };
    }

    private static void ShowToastIfInactive(Core.Models.TerminalNotification notification)
    {
        // Only show toast when the app window is not focused
        var mainWindow = Current.MainWindow;
        if (mainWindow != null && !mainWindow.IsActive)
        {
            var workspaceName = "Terminal"; // Will be enriched by MainViewModel
            Services.ToastNotificationHelper.ShowToast(notification, workspaceName);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsShuttingDown = true;
        _pipeServer?.Dispose();
        _legacyPipeServer?.Dispose();
        // Intentional dispose: DaemonClient does not raise Disconnected, so no local fallback
        // shells are spawned during shutdown.
        DaemonClient.Dispose();
        AgentRuntime.Dispose();
        base.OnExit(e);
    }

    internal static void DaemonLog(string message) => DaemonClient.LogDaemon(message);
}
