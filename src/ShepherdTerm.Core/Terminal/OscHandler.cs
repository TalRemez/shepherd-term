using System.Text;

namespace ShepherdTerm.Core.Terminal;

/// <summary>
/// Handles OSC (Operating System Command) terminal sequences.
/// Specifically detects notification sequences (OSC 9, 99, 777)
/// used by AI coding agents like Claude Code and Codex.
/// </summary>
public class OscHandler
{
    public event Action<string>? TitleChanged;
    public event Action<string>? WorkingDirectoryChanged;
    public event Action<string, string?, string>? NotificationReceived; // title, subtitle, body
    public event Action<char, string?>? ShellPromptMarker;

    /// <summary>
    /// Command-block marks for <see cref="CommandBlockTracker"/>: OSC 133 / 633 A (prompt start),
    /// B (command start), C (output start), D[;exit] (command finished) and 633 E;&lt;command line&gt;.
    /// The payload is the text after "&lt;marker&gt;;" (null when there is none). Raised while the
    /// parser runs, i.e. with the buffer lock held and the cursor where the mark was printed.
    /// </summary>
    public event Action<char, string?>? CommandMark;

    /// <summary>
    /// The shell drew a prompt: OSC 133;A / 633;A (FinalTerm / VS Code prompt start), OSC 9;12
    /// (ConEmu/Windows Terminal prompt mark) or OSC 9;9 (cwd, which oh-my-posh with
    /// <c>"pwd": "osc99"</c> and Windows Terminal's PowerShell integration emit on every prompt).
    /// Used to tell that the agent the shell was running has exited (status colors, resume).
    /// </summary>
    public event Action? PromptDrawn;

    /// <summary>
    /// OSC 9;4;&lt;state&gt;;&lt;progress&gt; (ConEmu / Windows Terminal taskbar progress, emitted by some
    /// agents while they work): state 0 remove, 1 normal, 2 error, 3 indeterminate, 4 paused.
    /// </summary>
    public event Action<int, int>? ProgressChanged;

    // Pending OSC 99 (kitty) chunks keyed by notification id, for d=0 (not done) sequences.
    private readonly Dictionary<string, (string? Title, string? Body)> _pendingKitty = new();

    /// <summary>
    /// Processes an OSC string (without the ESC ] prefix and BEL/ST terminator).
    /// </summary>
    public void Handle(string oscString)
    {
        if (string.IsNullOrEmpty(oscString)) return;

        // Split on first ';' to get the OSC code
        int semicolonIndex = oscString.IndexOf(';');
        string codeStr;
        string payload;

        if (semicolonIndex >= 0)
        {
            codeStr = oscString[..semicolonIndex];
            payload = oscString[(semicolonIndex + 1)..];
        }
        else
        {
            codeStr = oscString;
            payload = "";
        }

        if (!int.TryParse(codeStr, System.Globalization.NumberStyles.None, null, out int code))
            return;

        switch (code)
        {
            case 0: // Set icon name and window title
            case 2: // Set window title
                TitleChanged?.Invoke(payload);
                break;

            case 7: // Set working directory (file://host/path)
                HandleWorkingDirectory(payload);
                break;

            case 9: // Terminal notification (body text) or ConEmu subcommand
                HandleOsc9(payload);
                break;

            case 99: // Extended notification (key=value pairs)
                HandleOsc99(payload);
                break;

            case 777: // Custom notification (notify;title;body)
                HandleOsc777(payload);
                break;

            case 133: // Shell integration (prompt markers)
            case 633: // VS Code shell integration (same A/B/C/D markers, plus E/P properties)
                if (payload.Length > 0)
                {
                    var marker = payload[0];
                    string? markerPayload = null;

                    if (payload.Length > 1)
                    {
                        markerPayload = payload[1] == ';'
                            ? payload[2..]
                            : payload[1..];
                    }

                    if (marker == 'A')
                        PromptDrawn?.Invoke();
                    if (marker is >= 'A' and <= 'D' || (code == 633 && marker == 'E'))
                        CommandMark?.Invoke(marker, markerPayload);
                    if (code == 133 || marker is >= 'A' and <= 'D')
                        ShellPromptMarker?.Invoke(marker, string.IsNullOrWhiteSpace(markerPayload) ? null : markerPayload);
                }
                break;
        }
    }

    /// <summary>
    /// OSC 9. ConEmu/Windows Terminal define numeric subcommands (9;1 sleep, 9;2 message box,
    /// 9;3 tab title, 9;4 progress, 9;5 wait, 9;6 GuiMacro, 9;7 run, 9;8 env, 9;9 cwd, 9;10..9;12)
    /// which must not be shown as notifications. oh-my-posh emits <c>OSC 9;9;"&lt;cwd&gt;"</c> on
    /// every prompt. Anything else is a plain (iTerm2/growl-style) notification body.
    /// </summary>
    private void HandleOsc9(string payload)
    {
        if (TryParseConEmuSubcommand(payload, out int sub, out string args))
        {
            if (sub == 9)
            {
                var dir = Unquote(args.Trim());
                if (dir.Length > 0)
                    WorkingDirectoryChanged?.Invoke(dir);
                PromptDrawn?.Invoke();
            }
            else if (sub == 12)
            {
                PromptDrawn?.Invoke();
            }
            else if (sub == 4)
            {
                HandleProgress(args);
            }
            return;
        }

        NotificationReceived?.Invoke("Terminal", null, payload);
    }

    private void HandleProgress(string args)
    {
        var parts = args.Split(';');
        if (parts.Length == 0 || !int.TryParse(parts[0], System.Globalization.NumberStyles.None, null, out int state) || state > 4)
            return;
        int progress = 0;
        if (parts.Length > 1)
            _ = int.TryParse(parts[1], System.Globalization.NumberStyles.None, null, out progress);
        ProgressChanged?.Invoke(state, Math.Clamp(progress, 0, 100));
    }

    private static bool TryParseConEmuSubcommand(string payload, out int sub, out string args)
    {
        sub = 0;
        args = "";
        int i = 0;
        while (i < payload.Length && i < 3 && payload[i] is >= '0' and <= '9')
            i++;
        if (i == 0 || (i < payload.Length && payload[i] != ';'))
            return false;
        sub = int.Parse(payload.AsSpan(0, i));
        if (sub is < 1 or > 12)
            return false;
        args = i < payload.Length ? payload[(i + 1)..] : "";
        return true;
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
            return s[1..^1];
        if (s.Length >= 1 && s[0] == '"')
            return s[1..];
        return s;
    }

    private void HandleWorkingDirectory(string payload)
    {
        var path = ParseWorkingDirectory(payload);
        if (!string.IsNullOrEmpty(path))
            WorkingDirectoryChanged?.Invoke(path);
    }

    /// <summary>
    /// Parses an OSC 7 payload: <c>file://host/path</c> (percent-encoded) or a bare path.
    /// Windows drive paths (<c>file://host/C:/Users/x</c>, <c>file:///C:/x</c>) become <c>C:\Users\x</c>.
    /// </summary>
    public static string? ParseWorkingDirectory(string payload)
    {
        if (string.IsNullOrEmpty(payload))
            return null;

        string? rest = null;
        foreach (var scheme in new[] { "file://", "kitty-shell-cwd://" })
        {
            if (payload.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                rest = payload[scheme.Length..];
                break;
            }
        }

        if (rest == null)
            return payload;

        // The host part is informational; the path is reported as-is.
        string path;
        if (IsDrivePrefix(rest, 0))
        {
            path = rest; // file://C:/x (no host)
        }
        else
        {
            int slash = rest.IndexOf('/');
            if (slash < 0)
                return null;
            path = rest[slash..];
        }

        try
        {
            path = Uri.UnescapeDataString(path);
        }
        catch (Exception)
        {
            // keep the raw path
        }

        // "/C:/Users/x" -> "C:\Users\x"
        if (path.Length >= 3 && path[0] == '/' && IsDrivePrefix(path, 1))
            path = path[1..];
        if (IsDrivePrefix(path, 0))
        {
            path = path.Replace('/', '\\');
            if (path.Length == 2)
                path += "\\";
            return path;
        }

        return path.Length > 0 ? path : null;
    }

    private static bool IsDrivePrefix(string s, int i) =>
        s.Length >= i + 2 && char.IsAsciiLetter(s[i]) && s[i + 1] == ':'
        && (s.Length == i + 2 || s[i + 2] is '/' or '\\');

    /// <summary>
    /// OSC 99: Extended notification format.
    /// Kitty format: <c>99 ; key=value:key=value ; payload</c> (keys: i id, d done, p payload type, e base64).
    /// Legacy format: <c>key=value;key=value</c> with t (title), b (body), s (subtitle).
    /// Plain format: <c>99 ; body</c>.
    /// </summary>
    private void HandleOsc99(string payload)
    {
        var parts = payload.Split(';', 2);
        if (parts.Length == 2 && IsKittyMetadata(parts[0]) && !IsLegacyKeyValue(parts[1]))
        {
            HandleKittyNotification(parts[0], parts[1]);
            return;
        }

        // Legacy key=value format
        if (payload.Contains('='))
        {
            string? title = null;
            string? body = null;
            string? subtitle = null;

            foreach (var pair in payload.Split(';'))
            {
                int eq = pair.IndexOf('=');
                if (eq < 0) continue;
                var key = pair[..eq].Trim();
                var value = pair[(eq + 1)..].Trim();

                switch (key)
                {
                    case "t": title = value; break;
                    case "b": body = value; break;
                    case "s": subtitle = value; break;
                }
            }

            if (title != null || body != null)
            {
                NotificationReceived?.Invoke(
                    title ?? "Terminal",
                    subtitle,
                    body ?? title ?? "");
            }
        }
        else if (payload.Length > 0)
        {
            // Simpler format: OSC 99 ; body
            NotificationReceived?.Invoke("Terminal", null, payload);
        }
    }

    private static bool IsKittyMetadata(string meta)
    {
        if (meta.Length == 0) return true;
        foreach (var item in meta.Split(':'))
        {
            if (item.Length < 2 || !char.IsAsciiLetterLower(item[0]) || item[1] != '=')
                return false;
        }
        return true;
    }

    private static bool IsLegacyKeyValue(string s) =>
        s.Length >= 2 && s[0] is 't' or 'b' or 's' && s[1] == '=';

    private void HandleKittyNotification(string meta, string text)
    {
        string id = "";
        bool done = true;
        string kind = "title";
        bool base64 = false;
        foreach (var item in meta.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = item[0];
            var value = item[2..];
            switch (key)
            {
                case 'i': id = value; break;
                case 'd': done = value != "0"; break;
                case 'p': kind = value; break;
                case 'e': base64 = value == "1"; break;
            }
        }

        // Queries, close requests, icons, buttons etc. are not displayable text.
        if (kind is not ("title" or "body"))
            return;

        if (base64)
        {
            try { text = Encoding.UTF8.GetString(Convert.FromBase64String(text)); }
            catch (FormatException) { return; }
        }

        _pendingKitty.TryGetValue(id, out var pending);
        if (kind == "title") pending.Title = (pending.Title ?? "") + text;
        else pending.Body = (pending.Body ?? "") + text;

        if (!done)
        {
            _pendingKitty[id] = pending;
            return;
        }

        _pendingKitty.Remove(id);
        if (pending.Body == null)
            NotificationReceived?.Invoke("Terminal", null, pending.Title ?? "");
        else
            NotificationReceived?.Invoke(pending.Title ?? "Terminal", null, pending.Body);
    }

    /// <summary>
    /// OSC 777: notify;title;body format.
    /// Used by rxvt-unicode and adopted by other terminals. Other 777 subcommands
    /// (precmd/preexec/container markers) are not notifications.
    /// </summary>
    private void HandleOsc777(string payload)
    {
        var parts = payload.Split(';', 3);
        if (parts[0] != "notify")
            return;

        string title = parts.Length >= 2 ? parts[1] : "Terminal";
        string body = parts.Length >= 3 ? parts[2] : "";
        NotificationReceived?.Invoke(title, null, body);
    }
}
