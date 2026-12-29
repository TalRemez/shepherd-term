using System.Globalization;
using System.Text;
using Cmux.Core.Config;

namespace Cmux.Core.Services;

/// <summary>Snapshot of the Teams inbound (reply) options, built from <see cref="CmuxSettings"/>.</summary>
public sealed record TeamsInboundOptions
{
    public const int DefaultMaxMessageLength = 2000;

    public bool Enabled { get; init; }
    /// <summary>Resolved inbox folder (null if none could be determined).</summary>
    public string? InboxFolder { get; init; }
    public bool AllowScreen { get; init; }
    public TimeSpan CodeLifetime { get; init; } = TimeSpan.FromHours(24);
    public TimeSpan MaxMessageAge { get; init; } = TimeSpan.FromMinutes(15);
    public bool NormalizePunctuation { get; init; } = true;
    /// <summary>
    /// Codes live for <see cref="CodeLifetime"/> after the pane's last notification. When false,
    /// a routed reply also extends the code so a back-and-forth can continue past that window.
    /// </summary>
    public bool RequireRecentNotification { get; init; } = true;
    public int MaxMessageLength { get; init; } = DefaultMaxMessageLength;
    /// <summary>Pause between typing the text and pressing Enter (TUIs treat one fast chunk as a paste).</summary>
    public TimeSpan EnterDelay { get; init; } = TimeSpan.FromMilliseconds(150);

    public static TeamsInboundOptions FromSettings(CmuxSettings s, Func<string, string?>? environment = null) => new()
    {
        Enabled = s.TeamsInboundEnabled,
        InboxFolder = ResolveInboxFolder(s.TeamsInboundFolder, environment ?? Environment.GetEnvironmentVariable),
        AllowScreen = s.TeamsInboundAllowScreen,
        CodeLifetime = TimeSpan.FromHours(Math.Clamp(s.TeamsInboundCodeLifetimeHours, 1, 24 * 14)),
        MaxMessageAge = TimeSpan.FromMinutes(Math.Clamp(s.TeamsInboundMaxMessageAgeMinutes, 1, 24 * 60)),
        NormalizePunctuation = s.TeamsInboundNormalizePunctuation,
        RequireRecentNotification = s.TeamsInboundRequireRecentNotification,
    };

    /// <summary>
    /// Configured folder (environment variables expanded), else <c>%OneDriveCommercial%\cmux\inbox</c>,
    /// else <c>%OneDrive%\cmux\inbox</c>, else null.
    /// </summary>
    public static string? ResolveInboxFolder(string? configured, Func<string, string?> environment)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return ExpandVariables(configured.Trim(), environment);

        foreach (var variable in new[] { "OneDriveCommercial", "OneDrive" })
        {
            var root = environment(variable);
            if (!string.IsNullOrWhiteSpace(root))
                return System.IO.Path.Combine(root.Trim(), "cmux", "inbox");
        }
        return null;
    }

    /// <summary>Expands <c>%NAME%</c> through the injected environment (unknown names are left as is).</summary>
    public static string ExpandVariables(string value, Func<string, string?> environment)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < value.Length)
        {
            var start = value.IndexOf('%', i);
            var end = start >= 0 ? value.IndexOf('%', start + 1) : -1;
            if (start < 0 || end < 0)
            {
                sb.Append(value, i, value.Length - i);
                break;
            }
            sb.Append(value, i, start - i);
            var name = value[(start + 1)..end];
            var replacement = name.Length > 0 ? environment(name) : null;
            sb.Append(replacement ?? value[start..(end + 1)]);
            i = end + 1;
        }
        return sb.ToString();
    }
}

/// <summary>
/// Append-only decision log (<c>%LOCALAPPDATA%\cmux\logs\teams-inbound.log</c> in production).
/// Records decisions and reasons, never message text or the webhook URL. Rotates at 1 MB.
/// </summary>
public sealed class TeamsInboundLog
{
    public const long MaxBytes = 1024 * 1024;

    public static string DefaultPath { get; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cmux", "logs", "teams-inbound.log");

    private readonly string? _path;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _lock = new();

    public TeamsInboundLog(string? path, Func<DateTimeOffset>? utcNow = null)
    {
        _path = path;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public string? Path => _path;

    public void Write(string line)
    {
        var entry = $"{_utcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)} {OneLine(line)}";
        System.Diagnostics.Debug.WriteLine($"[TeamsInbound] {entry}");
        if (string.IsNullOrEmpty(_path))
            return;
        lock (_lock)
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var info = new FileInfo(_path);
                if (info.Exists && info.Length > MaxBytes)
                    File.Move(_path, _path + ".1", overwrite: true);
                File.AppendAllText(_path, entry + Environment.NewLine);
            }
            catch
            {
                // Logging must never break message handling.
            }
        }
    }

    private static string OneLine(string s) => s.Replace('\r', ' ').Replace('\n', ' ');
}
