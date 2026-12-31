using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace ShepherdTerm.Avalonia.Terminal;

/// <summary>
/// Caps how often panes build frames while output streams: at most one frame per display refresh.
/// A change after a quiet period is never delayed (lowest echo latency); only a frame requested
/// less than one refresh period after the previous one waits for the rest of that period. With
/// the composition swapchain Avalonia's render loop isn't paced by vblank any more, so without
/// this a streaming pane drew ~190 frames/s and starved the output parser.
/// Deadlines are served by one background thread with a high-resolution waitable timer on
/// Windows (the default 15.6 ms timer granularity would add jitter) and nanosleep elsewhere.
/// </summary>
internal static class FramePacer
{
    private static readonly object Lock = new();
    private static readonly List<(long Due, Action Callback)> Pending = [];
    private static readonly AutoResetEvent Wake = new(false);
    private static Thread? _thread;

    /// <summary>Minimum time between two frames of one pane: the display refresh period (minus a little slack).</summary>
    public static TimeSpan MinFrameInterval { get; } = DetectRefreshPeriod() - TimeSpan.FromMilliseconds(0.5);

    /// <summary>Runs <paramref name="callback"/> on the UI thread at Stopwatch timestamp <paramref name="due"/>.</summary>
    public static void Schedule(long due, Action callback)
    {
        lock (Lock)
        {
            Pending.Add((due, callback));
            if (_thread == null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "FramePacer", Priority = ThreadPriority.AboveNormal };
                _thread.Start();
            }
        }
        Wake.Set();
    }

    private static void Run()
    {
        nint timer = OperatingSystem.IsWindows() ? Win32.CreateHighResTimer() : 0;
        while (true)
        {
            long next = long.MaxValue;
            List<Action>? due = null;
            long now = Stopwatch.GetTimestamp();
            lock (Lock)
            {
                for (int i = Pending.Count - 1; i >= 0; i--)
                {
                    if (Pending[i].Due <= now)
                    {
                        (due ??= []).Add(Pending[i].Callback);
                        Pending.RemoveAt(i);
                    }
                    else if (Pending[i].Due < next)
                    {
                        next = Pending[i].Due;
                    }
                }
            }
            if (due != null)
                foreach (var cb in due)
                    Dispatcher.UIThread.Post(cb, DispatcherPriority.Render);

            if (next == long.MaxValue)
            {
                Wake.WaitOne();
                continue;
            }
            var wait = Stopwatch.GetElapsedTime(now, next);
            if (wait <= TimeSpan.Zero)
                continue;
            if (timer != 0 && Win32.WaitFor(timer, wait))
                continue;
            Wake.WaitOne(wait); // also returns early when a nearer deadline is scheduled
        }
    }

    private static TimeSpan DetectRefreshPeriod()
    {
        try
        {
            if (OperatingSystem.IsWindows() && Win32.RefreshPeriod() is { } period && period > TimeSpan.FromMilliseconds(2))
                return period;
        }
        catch { }
        // macOS/Linux: Avalonia's render loop is display-linked there; this is only a backstop (120 Hz).
        return TimeSpan.FromMilliseconds(8.33);
    }

    private static class Win32
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetWaitableTimer(nint timer, ref long dueTime, int period, nint completion, nint arg, bool resume);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(nint handle, uint ms);
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetCompositionTimingInfo(nint hwnd, ref TimingInfo info);

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct TimingInfo
        {
            public uint cbSize;
            public uint RefreshNum, RefreshDen;
            public ulong QpcRefreshPeriod;
            // The rest of DWM_TIMING_INFO (unused here): 292 bytes in total with Pack = 1, and cbSize must match.
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 272)]
            public byte[] Rest;
        }

        public static nint CreateHighResTimer() =>
            CreateWaitableTimerExW(0, null, 0x2 /* CREATE_WAITABLE_TIMER_HIGH_RESOLUTION */, 0x1F0003 /* TIMER_ALL_ACCESS */);

        /// <summary>Precise sleep; false if the timer couldn't be armed (caller falls back).</summary>
        public static bool WaitFor(nint timer, TimeSpan wait)
        {
            long due = -wait.Ticks; // relative, 100 ns units
            if (!SetWaitableTimer(timer, ref due, 0, 0, 0, false))
                return false;
            WaitForSingleObject(timer, 0xFFFFFFFF);
            return true;
        }

        public static TimeSpan? RefreshPeriod()
        {
            var info = new TimingInfo { Rest = new byte[272] };
            info.cbSize = (uint)Marshal.SizeOf<TimingInfo>();
            if (DwmGetCompositionTimingInfo(0, ref info) != 0 || info.RefreshNum == 0)
                return null;
            return TimeSpan.FromSeconds((double)info.RefreshDen / info.RefreshNum);
        }
    }
}
