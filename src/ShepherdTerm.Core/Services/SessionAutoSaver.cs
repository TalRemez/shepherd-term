using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// Keeps session.json current while Shepherd Term runs, so a forced stop (killed process, reboot, crash)
/// never loses the layout: <see cref="RequestSave"/> after every layout change saves once things
/// have been quiet for the debounce delay (~1 s), and a periodic timer (30 s) saves anyway (split
/// ratios, working directories, agent records). Writes go through the atomic
/// <see cref="SessionPersistenceService.Save(SessionState, string)"/>.
/// </summary>
public sealed class SessionAutoSaver : IDisposable
{
    private readonly Func<SessionState?> _capture;
    private readonly Action<SessionState> _save;
    private readonly Action<Exception>? _onError;
    private readonly TimeSpan _debounce;
    private readonly Timer _debounceTimer;
    private readonly Timer _periodicTimer;
    private readonly object _saveLock = new();
    private volatile bool _disposed;
    private int _saveCount;

    /// <param name="capture">Builds the state to save (marshal to the UI thread inside if needed); null = skip.</param>
    /// <param name="save">Writes it (normally <see cref="SessionPersistenceService.Save(SessionState)"/>).</param>
    public SessionAutoSaver(Func<SessionState?> capture, Action<SessionState> save, TimeSpan debounce, TimeSpan interval, Action<Exception>? onError = null)
    {
        _capture = capture;
        _save = save;
        _onError = onError;
        _debounce = debounce;
        _debounceTimer = new Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
        _periodicTimer = new Timer(_ => SaveNow(), null, interval, interval);
    }

    /// <summary>Completed saves (for tests and diagnostics).</summary>
    public int SaveCount => Volatile.Read(ref _saveCount);

    /// <summary>Schedules a save after the debounce delay; another request restarts the delay.</summary>
    public void RequestSave()
    {
        if (_disposed) return;
        try { _debounceTimer.Change(_debounce, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Captures and saves now (on the calling thread).</summary>
    public void SaveNow()
    {
        if (_disposed) return;
        try
        {
            var state = _capture();
            if (state == null) return;
            // The capture may have waited for the UI thread; a final save on exit wins over us.
            lock (_saveLock)
            {
                if (_disposed) return;
                _save(state);
                Interlocked.Increment(ref _saveCount);
            }
        }
        catch (Exception ex)
        {
            _onError?.Invoke(ex);
        }
    }

    /// <summary>
    /// Stops both timers. Waits for a save that is already writing the file (never for a capture),
    /// so a final save made after this call can't be overwritten by an older state.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        _debounceTimer.Dispose();
        _periodicTimer.Dispose();
        lock (_saveLock) { }
    }
}
