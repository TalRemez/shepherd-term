using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Perf;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia;

/// <summary>Spike window: one terminal pane backed by the daemon (or a local shell).</summary>
public sealed class MainWindow : Window
{
    private readonly TerminalView _terminal = new();
    private TerminalSession? _session;
    private readonly string _paneId = Guid.NewGuid().ToString("N")[..12];
    private readonly string _workspaceId = Guid.NewGuid().ToString("N")[..12];
    private readonly string _surfaceId = Guid.NewGuid().ToString("N")[..12];

    public TerminalView Terminal => _terminal;

    public MainWindow(PerfOptions? perf)
    {
        Title = "Shepherd Term (Avalonia preview)";
        Width = perf?.WindowWidth ?? 1100;
        Height = perf?.WindowHeight ?? 700;
        Background = new SolidColorBrush(Color.FromRgb(30, 30, 30));
        if (perf != null)
        {
            // Same pane size as the WPF perf harness (1600 x 960 DIPs), even when the screen is
            // smaller: the pane is clipped by the window but every cell is still drawn.
            _terminal.Width = 1600;
            _terminal.Height = 960;
            Content = new Canvas { Children = { _terminal } };
        }
        else
        {
            Content = _terminal;
        }

        Opened += (_, _) =>
        {
            _terminal.Focus();
            if (perf != null)
            {
                Dispatcher.UIThread.Post(() => _ = new PerfRunner(this, perf).RunAsync(), DispatcherPriority.Background);
                return;
            }
            StartShell();
        };
        Closing += (_, _) =>
        {
            // Daemon panes keep running (like the WPF app); local shells end with the process.
            if (_session is { DaemonWrite: null })
                _session.Dispose();
        };
    }

    private void StartShell()
    {
        int cols = Math.Max(_terminal.Columns, 20), rows = Math.Max(_terminal.VisibleRows, 5);
        _session = App.Sessions.Start(_paneId, _workspaceId, _surfaceId, cols, rows);
        _session.TitleChanged += t => Dispatcher.UIThread.Post(() => Title = $"{t} — Shepherd Term (Avalonia preview)");
        _terminal.AttachSession(_session);
    }
}
