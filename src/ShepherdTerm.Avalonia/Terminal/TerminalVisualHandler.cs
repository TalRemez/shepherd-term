using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using ShepherdTerm.Rendering;

namespace ShepherdTerm.Avalonia.Terminal;

/// <summary>
/// Render-thread side of a terminal pane: a composition custom visual that keeps the last frame
/// the UI thread sent and draws it with <see cref="AtlasRenderer"/> on Avalonia's Skia canvas
/// (GPU-backed: ANGLE/D3D11 on Windows, Metal on macOS, OpenGL on Linux). The UI thread never
/// waits for drawing; replaced frames go back to the pane's pool for reuse.
/// </summary>
internal sealed class TerminalVisualHandler(ConcurrentQueue<TerminalFrame> pool, RenderStats stats, Action<long, long> drawn) : CompositionCustomVisualHandler
{
    private readonly AtlasRenderer _renderer = new();
    private TerminalFrame? _frame;
    private long _drawnSequence = -1;

    public override void OnMessage(object message)
    {
        if (message is TerminalFrame frame)
        {
            if (_frame != null && !ReferenceEquals(_frame, frame))
                pool.Enqueue(_frame);
            _frame = frame;
            Invalidate();
        }
        else if (message is DisposeMessage)
        {
            _renderer.Dispose();
        }
    }

    public override void OnRender(ImmediateDrawingContext drawingContext)
    {
        var frame = _frame;
        if (frame == null)
            return;
        if (drawingContext.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature leaseFeature)
            return;

        long t0 = Stopwatch.GetTimestamp();
        using (var lease = leaseFeature.Lease())
        {
            _renderer.Render(lease.SkCanvas, lease.GrContext, frame, lease.SkSurface);
            CapResourceCache(lease.GrContext);
        }
        long t1 = Stopwatch.GetTimestamp();

        if (frame.Sequence != _drawnSequence)
        {
            _drawnSequence = frame.Sequence;
            stats.OnFrameDrawn(frame, Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds, t1, _renderer.LastDrawCalls);
            drawn(frame.Sequence, t1);
        }
    }

    // Skia keeps idle scratch textures up to Avalonia's GPU cache budget (~28 MB; it sat at 25 MB with
    // one pane). Once startup is over, an 8 MB budget drops them (resources in use, such as atlas pages
    // and render targets, are kept regardless): about -10 MB private bytes. Capping from the start
    // (SkiaOptions.MaxGpuResourceSizeBytes) measured worse: in 2 of 3 runs ~70 MB more native memory
    // stayed held after startup until a full GC. STERM_AVALONIA_GPU_CACHE_MB overrides the budget.
    private static readonly long CacheBudget =
        long.TryParse(Environment.GetEnvironmentVariable("STERM_AVALONIA_GPU_CACHE_MB"), out var mb) && mb >= 0 ? mb << 20 : 8L << 20;
    private static readonly long CapAfter = Stopwatch.GetTimestamp() + 20 * Stopwatch.Frequency;
    private static nint _cappedContext;

    private static void CapResourceCache(SkiaSharp.GRContext? gr)
    {
        // Render thread only (every pane's handler draws there); once per GPU context.
        if (gr == null || gr.Handle == _cappedContext || Stopwatch.GetTimestamp() < CapAfter)
            return;
        _cappedContext = gr.Handle;
        gr.SetResourceCacheLimit(CacheBudget);
    }

    public override Rect GetRenderBounds() => new(0, 0, EffectiveSize.X, EffectiveSize.Y);

    internal sealed class DisposeMessage;
}

/// <summary>
/// Frame timings for the perf harness and diagnostics: UI-thread build cost, render-thread encode
/// cost, and change → drawn latency (output arrival or input to the render thread finishing the
/// frame that shows it). Lock-free ring buffers; readers copy.
/// </summary>
public sealed class RenderStats
{
    private const int Capacity = 4096;
    private readonly double[] _build = new double[Capacity];
    private readonly double[] _draw = new double[Capacity];
    private readonly double[] _latency = new double[Capacity];
    private long _buildCount, _drawCount, _latencyCount;

    public long FramesDrawn => Interlocked.Read(ref _drawCount);
    public long FramesBuilt => Interlocked.Read(ref _buildCount);
    public long LastDrawnSequence;
    public long LastDrawnTimestamp;
    public int LastDrawCalls;

    public void OnFrameBuilt(double ms)
    {
        long i = Interlocked.Increment(ref _buildCount) - 1;
        _build[i % Capacity] = ms;
    }

    public void OnFrameDrawn(TerminalFrame frame, double drawMs, long timestamp, int drawCalls)
    {
        long i = Interlocked.Increment(ref _drawCount) - 1;
        _draw[i % Capacity] = drawMs;
        if (frame.ChangeTimestamp != 0)
        {
            long j = Interlocked.Increment(ref _latencyCount) - 1;
            _latency[j % Capacity] = Stopwatch.GetElapsedTime(frame.ChangeTimestamp, timestamp).TotalMilliseconds;
        }
        LastDrawCalls = drawCalls;
        FrameTrace.Record(frame.ChangeTimestamp, frame.BuiltTimestamp, timestamp);
        Volatile.Write(ref LastDrawnTimestamp, timestamp);
        Volatile.Write(ref LastDrawnSequence, frame.Sequence);
        Interlocked.Exchange(ref _drawnSignal, null)?.TrySetResult(frame.Sequence);
        if (_firstFrameAfter is { } probe && probe.Since() is var since && since != 0 && frame.ChangeTimestamp >= since)
        {
            _firstFrameAfter = null;
            probe.Then();
        }
    }

    private (Func<long> Since, Action Then)? _firstFrameAfter;

    /// <summary>Runs <paramref name="then"/> (render thread) once a frame showing a change at or after <paramref name="since"/>'s timestamp is drawn.</summary>
    public void FirstFrameAfter(Func<long> since, Action then) => _firstFrameAfter = (since, then);

    private TaskCompletionSource<long>? _drawnSignal;

    /// <summary>Completes (off the render thread) when the next frame has been drawn.</summary>
    public Task<long> NextFrameDrawn()
    {
        var tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var existing = Interlocked.CompareExchange(ref _drawnSignal, tcs, null);
        return (existing ?? tcs).Task;
    }

    public void Reset()
    {
        Interlocked.Exchange(ref _buildCount, 0);
        Interlocked.Exchange(ref _drawCount, 0);
        Interlocked.Exchange(ref _latencyCount, 0);
    }

    public List<double> BuildTimes() => Copy(_build, Interlocked.Read(ref _buildCount));
    public List<double> DrawTimes() => Copy(_draw, Interlocked.Read(ref _drawCount));
    public List<double> Latencies() => Copy(_latency, Interlocked.Read(ref _latencyCount));

    private static List<double> Copy(double[] ring, long count) =>
        ring.Take((int)Math.Min(count, Capacity)).ToList();
}

/// <summary>
/// Opt-in per-frame latency trace (<c>STERM_FRAME_TRACE=&lt;file&gt;</c>): one line per drawn frame with
/// the raw Stopwatch (QPC) timestamps "change built drawn", so an external tool that timestamps the
/// screen with the same clock can split end-to-end latency into its phases. Off by default.
/// </summary>
internal static class FrameTrace
{
    private static readonly string? Path = Environment.GetEnvironmentVariable("STERM_FRAME_TRACE");
    private static readonly ConcurrentQueue<string> Lines = new();
    private static readonly Timer? Flusher = Path == null ? null : new Timer(_ => Flush(), null, 500, 500);

    public static void Record(long change, long built, long drawn)
    {
        if (Path != null && Flusher != null)
            Lines.Enqueue($"{change} {built} {drawn}");
    }

    private static void Flush()
    {
        if (Lines.IsEmpty || Path == null) return;
        var batch = new List<string>();
        while (Lines.TryDequeue(out var l)) batch.Add(l);
        try { File.AppendAllLines(Path, batch); } catch { }
    }
}
