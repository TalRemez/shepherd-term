using System.IO;
using System.Windows;
using Cmux.Core.Config;
using Cmux.Core.IPC;
using Cmux.Core.Services;
using Cmux.Services;

namespace Cmux;

public partial class App : Application
{
    private NamedPipeServer? _pipeServer;

    public static NotificationService NotificationService { get; } = new();
    public static NamedPipeServer? PipeServer { get; private set; }
    public static SnippetService SnippetService { get; } = new();
    public static CommandLogService CommandLogService { get; } = new();
    public static AgentConversationStoreService AgentConversationStore { get; } = new();
    public static AgentRuntimeService AgentRuntime { get; } = new();
    /// <summary>This process's instance (<c>--instance</c>/<c>--home</c> or CMUX_INSTANCE/CMUX_HOME; default: pipes "cmux"/"cmux-daemon", %LOCALAPPDATA%\cmux).</summary>
    public static CmuxInstance Instance { get; } = CmuxInstance.Current;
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
        // Intentional dispose: DaemonClient does not raise Disconnected, so no local fallback
        // shells are spawned during shutdown.
        DaemonClient.Dispose();
        AgentRuntime.Dispose();
        base.OnExit(e);
    }

    internal static void DaemonLog(string message) => DaemonClient.LogDaemon(message);
}
