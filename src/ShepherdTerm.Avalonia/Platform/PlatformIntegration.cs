using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;

namespace ShepherdTerm.Avalonia.Platform;

/// <summary>
/// OS integrations the app uses for attention and accessibility, one place per platform:
/// Windows (taskbar flash, raise without focus, system sound, "Show animations"), macOS (Dock
/// bounce and badge, NSBeep, "Reduce motion"), Linux (best effort: no-ops where there's no
/// portable API). Every call is safe to make on any OS and never throws.
/// </summary>
public static class PlatformIntegration
{
    /// <summary>The user hasn't turned animations off (Windows "Show animations", macOS "Reduce motion").</summary>
    public static bool AnimationsEnabled()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return !Win32.SystemParametersInfo(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, out int on, 0) || on != 0;
            if (OperatingSystem.IsMacOS())
                return !MacOS.ReduceMotion();
        }
        catch { }
        return true;
    }

    /// <summary>
    /// Asks for the user's attention without stealing focus: taskbar button flashes until the user
    /// switches to the app (Windows), Dock icon bounces (macOS, critical request until activated).
    /// </summary>
    public static void RequestAttention(Window window)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => RequestAttention(window));
            return;
        }
        try
        {
            if (OperatingSystem.IsWindows() && Handle(window) is { } hwnd)
            {
                var info = new Win32.FlashWInfo
                {
                    cbSize = (uint)Marshal.SizeOf<Win32.FlashWInfo>(),
                    hwnd = hwnd,
                    dwFlags = 0x3 | 0xC, // FLASHW_ALL | FLASHW_TIMERNOFG
                };
                Win32.FlashWindowEx(ref info);
            }
            else if (OperatingSystem.IsMacOS())
            {
                MacOS.RequestUserAttention();
            }
        }
        catch { }
    }

    /// <summary>
    /// Raises the window above others without activating it (Windows), so text typed elsewhere never
    /// lands in Shepherd Term. Elsewhere the attention request is the only cue.
    /// </summary>
    public static void PopWithoutFocus(Window window)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || Handle(window) is not { } hwnd)
                return;
            if (Win32.IsIconic(hwnd))
                Win32.ShowWindow(hwnd, 4 /* SW_SHOWNOACTIVATE */);
            const uint flags = 0x1 | 0x2 | 0x10; // NOSIZE | NOMOVE | NOACTIVATE
            Win32.SetWindowPos(hwnd, -1 /* TOPMOST */, 0, 0, 0, 0, flags);
            Win32.SetWindowPos(hwnd, -2 /* NOTOPMOST */, 0, 0, 0, 0, flags);
        }
        catch { }
    }

    /// <summary>The system alert sound.</summary>
    public static void Beep()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Win32.MessageBeep(0x30 /* MB_ICONEXCLAMATION */);
            else if (OperatingSystem.IsMacOS())
                MacOS.NSBeep();
        }
        catch { }
    }

    private static string? _badge;

    /// <summary>
    /// Unread/needs-you count on the Dock icon (macOS); 0 clears it. AppKit is main-thread only, so
    /// a call from another thread is posted to the UI thread (Avalonia's UI thread is the main
    /// thread on macOS); unchanged labels aren't sent again (this runs on every status change).
    /// </summary>
    public static void SetBadge(int count)
    {
        if (!OperatingSystem.IsMacOS())
            return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetBadge(count));
            return;
        }
        var label = BadgeLabel(count);
        if (label == _badge)
            return;
        try
        {
            MacOS.SetDockBadge(label);
            _badge = label;
        }
        catch { }
    }

    /// <summary>The Dock badge text: null (no badge) for 0, the count, "99+" above 99 (the badge stays a small circle).</summary>
    public static string? BadgeLabel(int count) => count <= 0 ? null : count > 99 ? "99+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>macOS app menu: Hide Shepherd Term (<c>[NSApp hide:]</c>).</summary>
    public static void HideApp() => MacAppCommand("hide:");

    /// <summary>macOS app menu: Hide Others (<c>[NSApp hideOtherApplications:]</c>).</summary>
    public static void HideOtherApps() => MacAppCommand("hideOtherApplications:");

    /// <summary>macOS app menu: Show All (<c>[NSApp unhideAllApplications:]</c>).</summary>
    public static void ShowAllApps() => MacAppCommand("unhideAllApplications:");

    private static void MacAppCommand(string selector)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
                MacOS.AppAction(selector);
        }
        catch { }
    }

    private static nint? Handle(Window window) =>
        window.TryGetPlatformHandle()?.Handle is { } h && h != 0 ? h : null;

    private static class Win32
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct FlashWInfo
        {
            public uint cbSize;
            public nint hwnd;
            public uint dwFlags;
            public uint uCount;
            public uint dwTimeout;
        }

        [DllImport("user32.dll")] public static extern bool FlashWindowEx(ref FlashWInfo info);
        [DllImport("user32.dll")] public static extern bool IsIconic(nint hwnd);
        [DllImport("user32.dll")] public static extern bool ShowWindow(nint hwnd, int cmd);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool MessageBeep(uint type);
        [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint action, uint param, out int value, uint winIni);
    }

    /// <summary>A few AppKit calls through the Objective-C runtime (no extra dependency).</summary>
    private static class MacOS
    {
        private const string ObjC = "/usr/lib/libobjc.A.dylib";
        private const string AppKit = "/System/Library/Frameworks/AppKit.framework/AppKit";

        [DllImport(ObjC)] private static extern nint objc_getClass(string name);
        [DllImport(ObjC)] private static extern nint sel_registerName(string name);
        [DllImport(ObjC)] private static extern nint objc_autoreleasePoolPush();
        [DllImport(ObjC)] private static extern void objc_autoreleasePoolPop(nint pool);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint arg);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendLong(nint receiver, nint selector, long arg);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SendBool(nint receiver, nint selector);
        [DllImport(AppKit)] public static extern void NSBeep();

        private static nint App => Send(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));

        /// <summary>An NSApplication action method taking a sender (nil).</summary>
        public static void AppAction(string selector) => Send(App, sel_registerName(selector), 0);

        public static void RequestUserAttention() =>
            SendLong(App, sel_registerName("requestUserAttention:"), 0 /* NSCriticalRequest */);

        public static void SetDockBadge(string? label)
        {
            // Our own pool: the autoreleased NSString is released here, not whenever (or if) the
            // run loop drains one; nil clears the badge.
            var pool = objc_autoreleasePoolPush();
            nint utf8 = label == null ? 0 : Marshal.StringToCoTaskMemUTF8(label);
            try
            {
                var tile = Send(App, sel_registerName("dockTile"));
                if (tile == 0)
                    return;
                var str = utf8 == 0 ? 0 : Send(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), utf8);
                Send(tile, sel_registerName("setBadgeLabel:"), str);
            }
            finally
            {
                if (utf8 != 0) Marshal.FreeCoTaskMem(utf8);
                objc_autoreleasePoolPop(pool);
            }
        }

        public static bool ReduceMotion()
        {
            var ws = Send(objc_getClass("NSWorkspace"), sel_registerName("sharedWorkspace"));
            return SendBool(ws, sel_registerName("accessibilityDisplayShouldReduceMotion"));
        }
    }
}
