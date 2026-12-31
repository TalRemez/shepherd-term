using System.Runtime.CompilerServices;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// The state an autosave writes, built on the UI thread, plus the panes whose buffer snapshots
/// <see cref="SessionAutoSaver"/> fills in afterwards off the UI thread.
/// </summary>
public sealed class AutoSaveCapture(SessionState state)
{
    private readonly List<PendingPaneBuffer> _panes = [];

    public SessionState State { get; } = state;

    public IReadOnlyList<PendingPaneBuffer> Panes => _panes;

    /// <summary><paramref name="target"/> is the pane's entry in <see cref="State"/> (already a copy).</summary>
    public void AddPane(PaneStateSnapshot target, TerminalSession session) => _panes.Add(new PendingPaneBuffer(target, session));

    /// <summary>
    /// Registers live panes by surface and pane id, looking up their entries in <see cref="State"/>.
    /// Panes missing from the state (closed since) are skipped.
    /// </summary>
    public void AddPanes(IEnumerable<(string SurfaceId, string PaneId, TerminalSession Session)> panes)
    {
        var surfaces = new Dictionary<string, SurfaceState>(StringComparer.Ordinal);
        foreach (var ws in State.Workspaces)
            foreach (var surface in ws.Surfaces)
                surfaces.TryAdd(surface.Id, surface);

        foreach (var (surfaceId, paneId, session) in panes)
        {
            if (surfaces.TryGetValue(surfaceId, out var surface) && surface.PaneSnapshots.TryGetValue(paneId, out var target))
                AddPane(target, session);
        }
    }
}

public readonly record struct PendingPaneBuffer(PaneStateSnapshot Target, TerminalSession Session);

/// <summary>
/// Buffer snapshots for autosave. A 3000-line snapshot of colorful output costs ~100 ms, so a pane
/// is snapshotted again only when it changed since its last snapshot (any output, resize, restore
/// or notice raises <see cref="TerminalSession.Redraw"/>, which marks it dirty), and never for a
/// layout-only save. Snapshots are taken on the caller's thread (the autosave timer), never the UI
/// thread; <see cref="TerminalSession.CreateBufferSnapshot"/> holds SyncRoot only for the copy.
/// </summary>
public sealed class PaneBufferSnapshotCache
{
    public const int MaxScrollbackLines = 3000;

    private sealed class Entry
    {
        public int Dirty = 1;
        public TerminalBufferSnapshot? Last;
        public readonly object Gate = new();
    }

    private readonly ConditionalWeakTable<TerminalSession, Entry> _entries = new();
    private readonly Func<TerminalSession, TerminalBufferSnapshot> _take;
    private int _taken;

    /// <param name="take">Takes a snapshot (tests); default <c>CreateBufferSnapshot(3000)</c>.</param>
    public PaneBufferSnapshotCache(Func<TerminalSession, TerminalBufferSnapshot>? take = null)
    {
        _take = take ?? (session => session.CreateBufferSnapshot(MaxScrollbackLines));
    }

    /// <summary>Snapshots taken so far (tests and diagnostics).</summary>
    public int SnapshotsTaken => Volatile.Read(ref _taken);

    /// <summary>
    /// Starts watching <paramref name="session"/> for changes (idempotent, any thread) and returns
    /// the latest snapshot this cache took of it (null if none yet). The session's own handler only
    /// sets a flag: no per-chunk work.
    /// </summary>
    public TerminalBufferSnapshot? Track(TerminalSession session) => Volatile.Read(ref GetEntry(session).Last);

    /// <summary>
    /// Sets <paramref name="target"/>'s buffer snapshot for an autosave. Layout saves keep the one it
    /// already has (the latest known) and only snapshot a pane that has none; full saves reuse the
    /// last snapshot unless the pane changed since. Call off the UI thread.
    /// </summary>
    public void Fill(PaneStateSnapshot target, TerminalSession session, AutoSaveKind kind)
    {
        if (kind == AutoSaveKind.Layout && target.BufferSnapshot != null)
            return;
        target.BufferSnapshot = GetCurrent(session).Clone();
    }

    /// <summary>The pane's current snapshot: the cached one if nothing changed since, else a new one.</summary>
    public TerminalBufferSnapshot GetCurrent(TerminalSession session)
    {
        var entry = GetEntry(session);
        lock (entry.Gate)
        {
            var last = Volatile.Read(ref entry.Last);
            if (last != null && Volatile.Read(ref entry.Dirty) == 0
                && last.Cols == session.Buffer.Cols && last.Rows == session.Buffer.Rows)
                return last;

            // Clear before taking: a change after this point marks the pane dirty again, so the
            // next full save can't miss it (a change already in the snapshot costs one extra take).
            Volatile.Write(ref entry.Dirty, 0);
            var snapshot = _take(session);
            Interlocked.Increment(ref _taken);
            Volatile.Write(ref entry.Last, snapshot);
            return snapshot;
        }
    }

    private Entry GetEntry(TerminalSession session)
    {
        lock (_entries)
        {
            if (_entries.TryGetValue(session, out var entry))
                return entry;
            entry = new Entry();
            var e = entry;
            session.Redraw += () => Volatile.Write(ref e.Dirty, 1);
            _entries.Add(session, entry);
            return entry;
        }
    }
}
