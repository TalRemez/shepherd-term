namespace ShepherdTerm.Core.Platform;

/// <summary>Small process-level helpers for macOS/Linux; no-ops on Windows.</summary>
public static class UnixProcess
{
    /// <summary>
    /// Moves this process into a new session without a controlling terminal (<c>setsid</c>). The daemon
    /// calls it first: it must outlive the app like on Windows, but as the app's child it sits in the
    /// app's process group, so closing the terminal the app was started from (SIGHUP to the foreground
    /// group) would otherwise end it and every shell it owns. Returns false when nothing changed.
    /// </summary>
    public static bool DetachFromTerminal()
    {
        if (OperatingSystem.IsWindows())
            return false;
        try
        {
            return UnixNative.setsid() != -1; // EPERM: already a group leader (e.g. started by launchd/systemd)
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }
}
