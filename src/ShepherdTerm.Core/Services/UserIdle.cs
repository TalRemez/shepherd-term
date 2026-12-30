using System.Runtime.InteropServices;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// System-wide user idle time (no keyboard/mouse input in any app), via <c>GetLastInputInfo</c>.
/// System-wide on purpose: a user who walked away from the PC should get their questions in Teams.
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

    /// <summary>Time since the last input, or zero if it can't be determined (then nothing counts as idle).</summary>
    public static TimeSpan GetIdleTime()
    {
        try
        {
            var info = new LastInputInfo { CbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfoNative(ref info))
                return TimeSpan.Zero;
            // Both are 32-bit millisecond tick counts; unsigned subtraction survives the 49.7-day wrap.
            var idleMs = unchecked((uint)Environment.TickCount - info.DwTime);
            return TimeSpan.FromMilliseconds(idleMs);
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }
}
