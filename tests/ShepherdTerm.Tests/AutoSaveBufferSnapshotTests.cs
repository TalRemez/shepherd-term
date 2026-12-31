using System.Collections.Concurrent;
using System.Text;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Autosave buffer snapshots: taken off the UI thread, reused while a pane has no new output,
/// never retaken for layout-only saves, and never written over the final save.
/// </summary>
[Collection("RealTimeTimers")]
public class AutoSaveBufferSnapshotTests
{
    /// <summary>A single thread that runs work items in order, standing in for the WPF dispatcher.</summary>
    private sealed class FakeUiThread : IDisposable
    {
        private readonly BlockingCollection<Action> _work = new();

        public FakeUiThread()
        {
            var thread = new Thread(() => { foreach (var work in _work.GetConsumingEnumerable()) work(); }) { IsBackground = true, Name = "fake-ui" };
            thread.Start();
            ThreadId = thread.ManagedThreadId;
        }

        public int ThreadId { get; }

        public T Invoke<T>(Func<T> func)
        {
            T result = default!;
            Exception? error = null;
            using var done = new ManualResetEventSlim();
            _work.Add(() =>
            {
                try { result = func(); }
                catch (Exception ex) { error = ex; }
                finally { done.Set(); }
            });
            done.Wait();
            if (error != null) throw error;
            return result;
        }

        public void Dispose() => _work.CompleteAdding();
    }

    /// <summary>One workspace, one tab, one pane, wired like MainViewModel's autosave.</summary>
    private sealed class Harness : IDisposable
    {
        public readonly FakeUiThread Ui = new();
        public readonly TerminalSession Session = new("pane", 80, 24);
        public readonly Workspace Workspace = new() { Name = "w" };
        public readonly Surface Surface = new() { Name = "t" };
        public readonly ConcurrentQueue<int> SnapshotThreads = new();
        public readonly ConcurrentQueue<SessionState> Saved = new();
        public readonly ConcurrentQueue<AutoSaveKind> Kinds = new();
        public readonly PaneBufferSnapshotCache Cache;
        public Func<TerminalSession, TerminalBufferSnapshot>? TakeOverride;

        public Harness()
        {
            Workspace.Surfaces.Add(Surface);
            Workspace.SelectedSurface = Surface;
            Cache = new PaneBufferSnapshotCache(session =>
            {
                SnapshotThreads.Enqueue(Environment.CurrentManagedThreadId);
                return TakeOverride?.Invoke(session) ?? session.CreateBufferSnapshot(PaneBufferSnapshotCache.MaxScrollbackLines);
            });
        }

        public string PaneId => Surface.RootSplitNode.PaneId!;

        public void Feed(string text) => Session.FeedOutput(Encoding.UTF8.GetBytes(text));

        /// <summary>What MainViewModel.CaptureStateForAutoSave + SurfaceViewModel.PreparePaneStatesForAutoSave do.</summary>
        public AutoSaveCapture? Capture(AutoSaveKind kind) => Ui.Invoke(() =>
        {
            Kinds.Enqueue(kind);
            if (!Surface.PaneSnapshots.TryGetValue(PaneId, out var pane))
                Surface.PaneSnapshots[PaneId] = pane = new PaneStateSnapshot();
            pane.WorkingDirectory = Session.WorkingDirectory;
            pane.BufferSnapshot = Cache.Track(Session) ?? pane.BufferSnapshot;

            var capture = new AutoSaveCapture(SessionPersistenceService.BuildState([Workspace], 0, 0, 0, 800, 600, false, 280, true, false));
            capture.AddPanes([(Surface.Id, PaneId, Session)]);
            return capture;
        });

        public SessionAutoSaver NewSaver(Action<SessionState>? save = null, TimeSpan? debounce = null) =>
            new(Capture, Cache, save ?? Saved.Enqueue, debounce ?? TimeSpan.FromHours(1), TimeSpan.FromHours(1));

        public PaneStateSnapshot LastSavedPane() => Saved.Last().Workspaces[0].Surfaces[0].PaneSnapshots[PaneId];

        public void Dispose()
        {
            Session.Dispose();
            Ui.Dispose();
        }
    }

    private static string ScreenText(TerminalBufferSnapshot snapshot) => string.Join("\n", snapshot.ScreenLines);

    [Fact]
    public void FullSave_TakesTheBufferSnapshotOffTheUiThread()
    {
        using var h = new Harness();
        h.Feed("hello from the shell\r\n");
        using var saver = h.NewSaver();

        saver.SaveNow(AutoSaveKind.Full);

        h.SnapshotThreads.Should().ContainSingle();
        h.SnapshotThreads.Single().Should().NotBe(h.Ui.ThreadId, "a 3000-line snapshot takes ~100 ms and must not block the UI");
        ScreenText(h.LastSavedPane().BufferSnapshot!).Should().Contain("hello from the shell");
    }

    [Fact]
    public void FullSave_PaneWithoutNewOutput_ReusesItsSnapshot()
    {
        using var h = new Harness();
        h.Feed("first\r\n");
        using var saver = h.NewSaver();

        saver.SaveNow(AutoSaveKind.Full);
        saver.SaveNow(AutoSaveKind.Full);
        saver.SaveNow(AutoSaveKind.Full);

        h.Cache.SnapshotsTaken.Should().Be(1);
        h.Saved.Should().HaveCount(3);
        ScreenText(h.LastSavedPane().BufferSnapshot!).Should().Contain("first");
    }

    [Fact]
    public void FullSave_AfterNewOutput_TakesAFreshSnapshot()
    {
        using var h = new Harness();
        h.Feed("first\r\n");
        using var saver = h.NewSaver();
        saver.SaveNow(AutoSaveKind.Full);

        h.Feed("second\r\n");
        saver.SaveNow(AutoSaveKind.Full);

        h.Cache.SnapshotsTaken.Should().Be(2);
        ScreenText(h.LastSavedPane().BufferSnapshot!).Should().Contain("second");
    }

    [Fact]
    public void FullSave_AfterResize_TakesAFreshSnapshot()
    {
        using var h = new Harness();
        using var saver = h.NewSaver();
        saver.SaveNow(AutoSaveKind.Full);

        h.Session.Resize(100, 30);
        saver.SaveNow(AutoSaveKind.Full);

        h.Cache.SnapshotsTaken.Should().Be(2);
        h.LastSavedPane().BufferSnapshot!.Cols.Should().Be(100);
    }

    [Fact]
    public void LayoutSave_FocusOrRename_DoesNotRetakeSnapshots()
    {
        using var h = new Harness();
        h.Feed("before focus change\r\n");
        using var saver = h.NewSaver();
        saver.SaveNow(AutoSaveKind.Full);

        h.Feed("output after the full save\r\n");
        h.Surface.FocusedPaneId = h.PaneId;
        h.Surface.Name = "renamed";
        saver.SaveNow(AutoSaveKind.Layout);
        saver.SaveNow(AutoSaveKind.Layout);

        h.Cache.SnapshotsTaken.Should().Be(1, "layout-only saves reuse the last snapshot");
        h.Saved.Last().Workspaces[0].Surfaces[0].Name.Should().Be("renamed");
        ScreenText(h.LastSavedPane().BufferSnapshot!).Should().Contain("before focus change",
            "the pane keeps its last snapshot instead of losing it");
    }

    [Fact]
    public void LayoutSave_NewPaneWithoutAnySnapshot_TakesOne()
    {
        using var h = new Harness();
        h.Feed("new pane\r\n");
        using var saver = h.NewSaver();

        saver.SaveNow(AutoSaveKind.Layout);

        h.Cache.SnapshotsTaken.Should().Be(1);
        h.SnapshotThreads.Single().Should().NotBe(h.Ui.ThreadId);
        ScreenText(h.LastSavedPane().BufferSnapshot!).Should().Contain("new pane");
    }

    [Fact]
    public void LayoutSave_RestoredPane_KeepsTheRestoredSnapshot()
    {
        using var h = new Harness();
        var restored = new TerminalBufferSnapshot { Cols = 80, Rows = 24, ScreenLines = ["restored text"] };
        h.Surface.PaneSnapshots[h.PaneId] = new PaneStateSnapshot { BufferSnapshot = restored };
        using var saver = h.NewSaver();

        saver.SaveNow(AutoSaveKind.Layout);

        h.Cache.SnapshotsTaken.Should().Be(0);
        ScreenText(h.LastSavedPane().BufferSnapshot!).Should().Contain("restored text");
        h.LastSavedPane().BufferSnapshot.Should().NotBeSameAs(restored, "the saved state holds copies");
    }

    [Fact]
    public async Task LayoutRequests_SaveLayoutOnly_ButAPendingFullRequestStaysFull()
    {
        using var h = new Harness();
        using var saver = h.NewSaver(debounce: TimeSpan.FromMilliseconds(50));

        saver.RequestLayoutSave();
        await ResumeSamples.WaitUntil(() => saver.SaveCount == 1);
        h.Kinds.Last().Should().Be(AutoSaveKind.Layout);

        saver.RequestSave();
        saver.RequestLayoutSave();
        await ResumeSamples.WaitUntil(() => saver.SaveCount == 2);
        h.Kinds.Last().Should().Be(AutoSaveKind.Full);

        saver.RequestLayoutSave();
        await ResumeSamples.WaitUntil(() => saver.SaveCount == 3);
        h.Kinds.Last().Should().Be(AutoSaveKind.Layout);
    }

    [Fact]
    public async Task FinalSave_WinsOverAnAutosaveStillTakingSnapshots()
    {
        using var dir = new TempDir();
        var path = ResumeSamples.In(dir, "session.json");
        using var h = new Harness();
        h.Feed("autosave\r\n");
        using var snapshotStarted = new ManualResetEventSlim();
        using var releaseSnapshot = new ManualResetEventSlim();
        h.TakeOverride = session =>
        {
            snapshotStarted.Set();
            releaseSnapshot.Wait(TimeSpan.FromSeconds(10));
            return session.CreateBufferSnapshot(PaneBufferSnapshotCache.MaxScrollbackLines);
        };

        var saver = h.NewSaver(save: s => SessionPersistenceService.Save(s, path));
        var autosave = Task.Run(() => saver.SaveNow(AutoSaveKind.Full));
        snapshotStarted.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        // Close: StopAutoSave first (must not wait for the snapshot), then the final save.
        var disposed = Task.Run(saver.Dispose);
        (await Task.WhenAny(disposed, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(disposed,
            "Dispose waits for a write in progress only, never for a capture or snapshot");
        h.Workspace.Name = "final";
        SessionPersistenceService.Save(SessionPersistenceService.BuildState([h.Workspace], 0, 0, 0, 800, 600, false, 280, true, false), path);

        releaseSnapshot.Set();
        await autosave;

        saver.SaveCount.Should().Be(0);
        SessionPersistenceService.Load(path)!.Workspaces.Single().Name.Should().Be("final");
    }

    [Fact]
    public void Cache_OutputDuringASnapshot_MarksThePaneDirtyAgain()
    {
        using var session = new TerminalSession("p", 80, 24);
        var fedDuringTake = false;
        var cache = new PaneBufferSnapshotCache(s =>
        {
            var snap = s.CreateBufferSnapshot(PaneBufferSnapshotCache.MaxScrollbackLines);
            if (!fedDuringTake)
            {
                fedDuringTake = true;
                s.FeedOutput(Encoding.UTF8.GetBytes("late output\r\n")); // arrives right after the copy
            }
            return snap;
        });

        cache.GetCurrent(session);
        var second = cache.GetCurrent(session);

        cache.SnapshotsTaken.Should().Be(2, "output after the copy must not be lost by reusing the old snapshot");
        ScreenText(second).Should().Contain("late output");
        cache.GetCurrent(session).Should().BeSameAs(second);
    }
}
