using System.Diagnostics;
using System.Text;
#if WINDOWS
using Microsoft.Toolkit.Uwp.Notifications;
#endif

namespace ShepherdTerm.Avalonia.Platform;

/// <summary>One OS notification: what it says and which notification it opens when clicked.</summary>
public sealed record OsNotification(string Title, string Body, string? Attribution, string NotificationId);

/// <summary>
/// Desktop notifications per OS (shown when the window isn't active):
/// <list type="bullet">
/// <item>Windows: a toast (Microsoft.Toolkit.Uwp.Notifications, as in the WPF app). Only in the
/// <c>net10.0-windows</c> build; the plain <c>net10.0</c> build on Windows shows nothing.</item>
/// <item>macOS: UNUserNotificationCenter (<see cref="MacUserNotifications"/>) when the app runs from
/// its bundle (needs a bundle id) and the user allowed it; else <c>/usr/bin/osascript</c> "display
/// notification", with title and body as separate arguments read through <c>on run argv</c>, never
/// put into the script text.</item>
/// <item>Linux: <c>notify-send</c> (libnotify) when it's on PATH, else nothing.</item>
/// </list>
/// Clicking a Windows toast, a native macOS notification, or a Linux notification whose server
/// supports actions, raises <see cref="Activated"/> (any thread) with the notification id. Clicking
/// an osascript notification opens Script Editor's owner app, so that one is informational only.
/// Never throws.
/// </summary>
public static class OsNotifications
{
    public const int MaxTitleLength = 120;
    public const int MaxBodyLength = 400;
    private const string AppName = "Shepherd Term";
    private const int MaxWaitingLinuxNotifications = 4;
    private static readonly TimeSpan LinuxWaitLimit = TimeSpan.FromMinutes(30);

#if WINDOWS
    private static int _activationHooked;
#endif
    private static int _linuxWaiting;
    private static bool? _notifySendHasActions;
    private static string? _notifySendPath;
    private static bool _notifySendResolved;

    /// <summary>A notification was clicked: its <see cref="OsNotification.NotificationId"/> (any thread).</summary>
    public static event Action<string>? Activated;

    private static int _prepared;

    /// <summary>
    /// Call once at startup: on macOS this sets up native notifications (delegate, the one-time
    /// permission request) so the first notification doesn't race the permission prompt.
    /// </summary>
    public static void Prepare()
    {
        if (!OperatingSystem.IsMacOS() || Interlocked.Exchange(ref _prepared, 1) == 1)
            return;
        try
        {
            MacUserNotifications.Activated += id => Activated?.Invoke(id);
            MacUserNotifications.Prepare();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[OsNotifications] prepare failed: {ex.GetType().Name}");
        }
    }

    /// <summary>Whether this build/OS can show desktop notifications at all.</summary>
    public static bool IsSupported
    {
        get
        {
#if WINDOWS
            if (OperatingSystem.IsWindows())
                return true;
#endif
            if (OperatingSystem.IsMacOS())
                return File.Exists(OsaScript);
            if (OperatingSystem.IsLinux())
                return NotifySendPath() != null;
            return false;
        }
    }

    public static void Show(OsNotification notification)
    {
        try
        {
            var title = Clean(notification.Title, MaxTitleLength);
            if (title.Length == 0)
                title = AppName;
            var body = Clean(notification.Body, MaxBodyLength);
            var attribution = Clean(notification.Attribution, MaxTitleLength);
#if WINDOWS
            if (OperatingSystem.IsWindows())
            {
                ShowWindowsToast(title, body, attribution, notification.NotificationId);
                return;
            }
#endif
            if (OperatingSystem.IsMacOS())
                ShowMac(title, body, attribution, notification.NotificationId);
            else if (OperatingSystem.IsLinux())
                ShowLinux(title, body, attribution, notification.NotificationId);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[OsNotifications] show failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>One line or a few, no control characters (no escape sequences reach the OS), capped.</summary>
    internal static string Clean(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var sb = new StringBuilder(Math.Min(text.Length, maxLength * 2));
        foreach (var ch in text)
        {
            if (sb.Length > maxLength * 2)
                break;
            if (ch == '\n')
                sb.Append('\n');
            else if (ch is '\r' or '\t')
                sb.Append(' ');
            else if (!char.IsControl(ch))
                sb.Append(ch);
        }
        var result = sb.ToString().Trim();
        return result.Length > maxLength ? result[..(maxLength - 1)].TrimEnd() + "…" : result;
    }

    // ── macOS ───────────────────────────────────────────────────

    private const string OsaScript = "/usr/bin/osascript";

    /// <summary>
    /// The osascript call: a fixed script plus the texts as argv items. Exposed for tests (the
    /// texts must never end up inside the script).
    /// </summary>
    internal static ProcessStartInfo MacStartInfo(string title, string body, string subtitle)
    {
        var psi = new ProcessStartInfo(OsaScript)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var line in new[]
        {
            "on run argv",
            "display notification (item 2 of argv) with title (item 1 of argv) subtitle (item 3 of argv)",
            "end run",
        })
        {
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(line);
        }
        // osascript parses options until the first non-option: a text starting with "-" would be
        // read as one, so such texts get a leading space.
        psi.ArgumentList.Add(NotAnOption(title));
        psi.ArgumentList.Add(NotAnOption(body));
        psi.ArgumentList.Add(NotAnOption(subtitle));
        return psi;
    }

    private static string NotAnOption(string text) => text.StartsWith('-') ? " " + text : text;

    private static void ShowMac(string title, string body, string? attribution, string notificationId)
    {
        Prepare();
        if (MacUserNotifications.TryShow(title, body, attribution ?? "", notificationId))
            return;
        // The user turned Shepherd Term's notifications off: don't route around it through osascript.
        if (MacUserNotifications.Current == MacNotifier.None)
            return;
        if (!File.Exists(OsaScript))
            return;
        using var process = Process.Start(MacStartInfo(title, body.Length > 0 ? body : " ", attribution ?? ""));
        if (process == null)
            return;
        // Don't leave zombies: reap it off the UI thread.
        _ = Task.Run(() =>
        {
            try { process.WaitForExit(10_000); }
            catch (Exception) { /* best effort */ }
        });
    }

    // ── Linux ───────────────────────────────────────────────────

    private static string? NotifySendPath()
    {
        if (_notifySendResolved)
            return _notifySendPath;
        _notifySendResolved = true;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, "notify-send");
            if (File.Exists(candidate))
                return _notifySendPath = candidate;
        }
        return null;
    }

    /// <summary>notify-send arguments: options, then "--" and the texts (so a text starting with "-" is never an option).</summary>
    internal static ProcessStartInfo LinuxStartInfo(string executable, string title, string body, bool withAction)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--app-name=" + AppName);
        if (withAction)
        {
            psi.ArgumentList.Add("--action=default=Open");
            psi.ArgumentList.Add("--wait");
        }
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(title);
        // Most notification servers read the body as markup.
        psi.ArgumentList.Add(EscapeMarkup(body));
        return psi;
    }

    internal static string EscapeMarkup(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    private static void ShowLinux(string title, string body, string? attribution, string notificationId)
    {
        if (!string.IsNullOrEmpty(attribution))
            body = body.Length > 0 ? $"{body}\n{attribution}" : attribution;
        // Off the UI thread: the first call probes `notify-send --help`.
        _ = Task.Run(() =>
        {
            if (NotifySendPath() is not { } exe)
                return;
            bool withAction = false;
            if (NotifySendHasActions(exe))
            {
                // A clickable notification keeps its notify-send process waiting: cap how many.
                withAction = Interlocked.Increment(ref _linuxWaiting) <= MaxWaitingLinuxNotifications;
                if (!withAction)
                    Interlocked.Decrement(ref _linuxWaiting);
            }
            try
            {
                using var process = Process.Start(LinuxStartInfo(exe, title, body, withAction));
                if (process == null)
                    return;
                if (!withAction)
                {
                    process.WaitForExit(10_000);
                    return;
                }
                // --wait: prints the invoked action's key ("default") when the notification is clicked.
                var output = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit((int)LinuxWaitLimit.TotalMilliseconds))
                {
                    try { process.Kill(); } catch (Exception) { /* already gone */ }
                    return;
                }
                if (output.Wait(1000) && output.Result.Trim() == "default")
                    Activated?.Invoke(notificationId);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[OsNotifications] notify-send failed: {ex.GetType().Name}");
            }
            finally
            {
                if (withAction)
                    Interlocked.Decrement(ref _linuxWaiting);
            }
        });
    }

    /// <summary>libnotify 0.7.10+ has --action/--wait; older ones reject unknown options (nothing would show).</summary>
    private static bool NotifySendHasActions(string exe)
    {
        if (_notifySendHasActions is { } known)
            return known;
        bool has = false;
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("--help");
            using var process = Process.Start(psi);
            if (process != null)
            {
                var help = process.StandardOutput.ReadToEnd();
                process.WaitForExit(2000);
                has = help.Contains("--action", StringComparison.Ordinal) && help.Contains("--wait", StringComparison.Ordinal);
            }
        }
        catch (Exception) { /* treat as no actions */ }
        _notifySendHasActions = has;
        return has;
    }

    // ── Windows ─────────────────────────────────────────────────

#if WINDOWS
    private static void ShowWindowsToast(string title, string body, string? attribution, string notificationId)
    {
        HookWindowsActivation();
        var builder = new ToastContentBuilder()
            .AddText(title)
            .AddArgument("action", "jumpToNotification")
            .AddArgument("notificationId", notificationId);
        if (body.Length > 0)
            builder.AddText(body);
        if (!string.IsNullOrEmpty(attribution))
            builder.AddAttributionText(attribution);
        builder.Show();
    }

    private static void HookWindowsActivation()
    {
        if (Interlocked.Exchange(ref _activationHooked, 1) == 1)
            return;
        // Raised on a background thread when the user clicks one of our toasts while the app runs.
        ToastNotificationManagerCompat.OnActivated += e =>
        {
            try
            {
                var args = ToastArguments.Parse(e.Argument);
                if (args.TryGetValue("notificationId", out var id) && !string.IsNullOrEmpty(id))
                    Activated?.Invoke(id);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[OsNotifications] activation failed: {ex.GetType().Name}");
            }
        };
    }
#endif
}
