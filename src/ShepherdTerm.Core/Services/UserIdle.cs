using System.Runtime.InteropServices;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// System-wide user idle time (no keyboard/mouse input in any app). System-wide on purpose: a user who
/// walked away from the PC should get their questions in Teams.
/// <list type="bullet">
/// <item>Windows: <c>GetLastInputInfo</c>.</item>
/// <item>macOS: <c>CGEventSourceSecondsSinceLastEventType(kCGEventSourceStateCombinedSessionState,
/// kCGAnyInputEventType)</c> from CoreGraphics (works without a window or accessibility permission).</item>
/// <item>Linux: unknown (X11/Wayland have no common API a headless daemon can use).</item>
/// </list>
/// Unknown idle time reads as zero, i.e. "the user is here": deferred questions then go out on focus
/// loss or Away, never because of idle time.
/// </summary>
public static class UserIdle
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint CbSize;
        public uint DwTime;
    }

    [DllImport("user32.dll", EntryPoint = "GetLastInputInfo")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfoNative(ref LastInputInfo info);

    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const int CombinedSessionState = 0;      // kCGEventSourceStateCombinedSessionState
    private const uint AnyInputEventType = 0xFFFFFFFF; // kCGAnyInputEventType

    [DllImport(CoreGraphics)]
    private static extern double CGEventSourceSecondsSinceLastEventType(int stateId, uint eventType);

    /// <summary>Time since the last input, or zero if it can't be determined (then nothing counts as idle).</summary>
    public static TimeSpan GetIdleTime() => TryGetIdleTime(out var idle) ? idle : TimeSpan.Zero;

    /// <summary>Time since the last input; false when this OS (Linux) or session can't tell.</summary>
    public static bool TryGetIdleTime(out TimeSpan idle)
    {
        idle = TimeSpan.Zero;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var info = new LastInputInfo { CbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
                if (!GetLastInputInfoNative(ref info))
                    return false;
                // Both are 32-bit millisecond tick counts; unsigned subtraction survives the 49.7-day wrap.
                var idleMs = unchecked((uint)Environment.TickCount - info.DwTime);
                idle = TimeSpan.FromMilliseconds(idleMs);
                return true;
            }
            if (OperatingSystem.IsMacOS())
            {
                var seconds = CGEventSourceSecondsSinceLastEventType(CombinedSessionState, AnyInputEventType);
                if (double.IsNaN(seconds) || seconds < 0 || double.IsInfinity(seconds))
                    return false;
                idle = TimeSpan.FromSeconds(seconds);
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}
