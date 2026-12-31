using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Perf;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.Perf;

/// <summary>Perf harness window (--perf): one bare terminal pane, no app chrome.</summary>
public sealed class PerfWindow : Window, Services.IPaneDirectory
{
    private Services.AppPipe? _pipe;
    private readonly TerminalView _terminal = new();
    private TerminalSession? _session;
    private readonly string _paneId = Guid.NewGuid().ToString("N")[..12];
    private readonly string _workspaceId = Guid.NewGuid().ToString("N")[..12];
    private readonly string _surfaceId = Guid.NewGuid().ToString("N")[..12];

    public TerminalView Terminal => _terminal;

    public PerfWindow(PerfOptions? perf)
    {
        Services.StartupLog.Mark("MainWindow ctor");
        Title = "Shepherd Term (Avalonia preview)";
        if (perf == null)
            _pipe = new Services.AppPipe(App.Instance, this);
        DispatcherTimer.RunOnce(Services.StartupLog.Flush, TimeSpan.FromSeconds(15));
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
            Services.StartupLog.Mark("window opened");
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
            _pipe?.Dispose();
            // Daemon panes keep running (like the WPF app); local shells end with the process.
            if (_session is { DaemonWrite: null })
                _session.Dispose();
        };
    }

    private void StartShell()
    {
        int cols = Math.Max(_terminal.Columns, 20), rows = Math.Max(_terminal.VisibleRows, 5);
        Services.StartupLog.Mark("starting pane session");
        _session = App.Sessions.Start(_paneId, _workspaceId, _surfaceId, cols, rows);
        Services.StartupLog.Mark($"pane session created (daemon={_session.DaemonWrite != null})");
        long outputTs = 0;
        _session.RawOutputReceived += _ =>
        {
            if (Interlocked.CompareExchange(ref outputTs, System.Diagnostics.Stopwatch.GetTimestamp(), 0) == 0)
                Services.StartupLog.Mark("first shell output");
        };
        _terminal.Stats.FirstFrameAfter(() => Interlocked.Read(ref outputTs), () =>
        {
            Services.StartupLog.Mark("first frame with shell output drawn");
            Services.StartupLog.Flush();
        });

        _session.TitleChanged += t => Dispatcher.UIThread.Post(() => Title = $"{t} — Shepherd Term (Avalonia preview)");
        _terminal.AttachSession(_session);
    }

    IReadOnlyList<(string Id, string Name, bool Focused)> Services.IPaneDirectory.Panes() =>
        _session == null ? [] : [(_paneId, "Pane 1", _terminal.IsFocused)];

    TerminalSession? Services.IPaneDirectory.Session(string paneId) => paneId == _paneId ? _session : null;

    bool Services.IPaneDirectory.Focus(string paneId)
    {
        if (paneId != _paneId) return false;
        _terminal.Focus();
        return true;
    }

    bool Services.IPaneDirectory.Write(string paneId, string text)
    {
        if (paneId != _paneId || _session == null) return false;
        _session.Write(text);
        return true;
    }
}
