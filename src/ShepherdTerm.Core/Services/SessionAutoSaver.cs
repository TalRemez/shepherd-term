using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services;

/// <summary>What an autosave refreshes.</summary>
public enum AutoSaveKind
{
    /// <summary>Layout only (focus, names, selection, splits): buffer snapshots are reused, never retaken.</summary>
    Layout,

    /// <summary>Layout plus a fresh buffer snapshot of every pane that had output since its last one.</summary>
    Full,
}

/// <summary>
/// Keeps session.json current while Shepherd Term runs, so a forced stop (killed process, reboot, crash)
/// never loses the layout: <see cref="RequestLayoutSave"/> after every layout change saves once things
/// have been quiet for the debounce delay (~1 s), and a periodic timer (30 s) saves anyway (buffers,
/// split ratios, working directories, agent records). Writes go through the atomic
/// <see cref="SessionPersistenceService.Save(SessionState, string)"/>.
/// </summary>
/// <remarks>
/// A save runs in three steps on the timer thread: the capture (which marshals to the UI thread
/// itself and builds the cheap layout state), then the buffer snapshots of the captured panes
/// (<see cref="PaneBufferSnapshotCache.Fill"/>, off the UI thread: each takes the session's
/// SyncRoot itself), then the write under the save lock. Saves never overlap, so an older state is
/// never written after a newer one, and <see cref="Dispose"/> waits only for a write in progress.
/// </remarks>
public sealed class SessionAutoSaver : IDisposable
{
    private readonly Func<AutoSaveKind, AutoSaveCapture?> _capture;
    private readonly PaneBufferSnapshotCache _buffers;
    private readonly Action<SessionState> _save;
    private readonly Action<Exception>? _onError;
    private readonly TimeSpan _debounce;
    private readonly Timer _debounceTimer;
    private readonly Timer _periodicTimer;
    private readonly object _saveLock = new();
    private readonly object _runLock = new();
    private volatile bool _disposed;
    private int _saveCount;
    // 1 when a debounced request asked for a full save (buffers too); layout requests don't upgrade it.
    private int _pendingFull;

    /// <param name="capture">Builds the state to save (marshal to the UI thread inside if needed); null = skip.</param>
    /// <param name="save">Writes it (normally <see cref="SessionPersistenceService.Save(SessionState)"/>).</param>
    public SessionAutoSaver(Func<SessionState?> capture, Action<SessionState> save, TimeSpan debounce, TimeSpan interval, Action<Exception>? onError = null)
        : this(_ => capture() is { } state ? new AutoSaveCapture(state) : null, new PaneBufferSnapshotCache(), save, debounce, interval, onError)
    {
    }

    /// <param name="capture">
    /// Builds the layout state for the given kind (marshal to the UI thread inside); null = skip.
    /// It must not snapshot buffers: list the panes with <see cref="AutoSaveCapture.AddPane"/> and
    /// the saver snapshots them through <paramref name="buffers"/> on its own thread.
    /// </param>
    /// <param name="buffers">Per-session snapshot cache (reuses a pane's snapshot until it has new output).</param>
    /// <param name="save">Writes it (normally <see cref="SessionPersistenceService.Save(SessionState)"/>).</param>
    public SessionAutoSaver(Func<AutoSaveKind, AutoSaveCapture?> capture, PaneBufferSnapshotCache buffers, Action<SessionState> save, TimeSpan debounce, TimeSpan interval, Action<Exception>? onError = null)
    {
        _capture = capture;
        _buffers = buffers;
        _save = save;
        _onError = onError;
        _debounce = debounce;
        _debounceTimer = new Timer(_ => SaveNow(Interlocked.Exchange(ref _pendingFull, 0) == 1 ? AutoSaveKind.Full : AutoSaveKind.Layout),
            null, Timeout.Infinite, Timeout.Infinite);
        _periodicTimer = new Timer(_ => SaveNow(AutoSaveKind.Full), null, interval, interval);
    }

    /// <summary>Completed saves (for tests and diagnostics).</summary>
    public int SaveCount => Volatile.Read(ref _saveCount);

    /// <summary>Schedules a full save (buffers too) after the debounce delay; another request restarts the delay.</summary>
    public void RequestSave()
    {
        Interlocked.Exchange(ref _pendingFull, 1);
        Debounce();
    }

    /// <summary>
    /// Schedules a layout-only save after the debounce delay (focus, names, selection, splits):
    /// buffer snapshots are reused, so the ~1 s save after a focus change costs almost nothing.
    /// A pending <see cref="RequestSave"/> stays full.
    /// </summary>
    public void RequestLayoutSave() => Debounce();

    private void Debounce()
    {
        if (_disposed) return;
        try { _debounceTimer.Change(_debounce, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Captures and saves now (on the calling thread), buffers included.</summary>
    public void SaveNow() => SaveNow(AutoSaveKind.Full);

    /// <summary>Captures and saves now (on the calling thread).</summary>
    public void SaveNow(AutoSaveKind kind)
    {
        if (_disposed) return;
        try
        {
            // One save at a time (debounce and periodic timers can fire together): an older capture
            // must never be written after a newer one.
            lock (_runLock)
            {
                if (_disposed) return;
                var capture = _capture(kind);
                if (capture == null || _disposed) return;

                // Off the UI thread: each snapshot takes its session's SyncRoot for the copy only.
                foreach (var pane in capture.Panes)
                    _buffers.Fill(pane.Target, pane.Session, kind);

                // The capture may have waited for the UI thread; a final save on exit wins over us.
                lock (_saveLock)
                {
                    if (_disposed) return;
                    _save(capture.State);
                    Interlocked.Increment(ref _saveCount);
                }
            }
        }
        catch (Exception ex)
        {
            _onError?.Invoke(ex);
        }
    }

    /// <summary>
    /// Stops both timers. Waits for a save that is already writing the file (never for a capture
    /// or a buffer snapshot), so a final save made after this call can't be overwritten by an older state.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        _debounceTimer.Dispose();
        _periodicTimer.Dispose();
        lock (_saveLock) { }
    }
}
