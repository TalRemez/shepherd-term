using System.Globalization;
using System.Text;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Core.Services;

/// <summary>Snapshot of the Teams ask &amp; answer options, built from <see cref="ShepherdSettings"/>.</summary>
public sealed record TeamsAskOptions
{
    public const int DefaultMaxAnswerLength = 2000;

    /// <summary>Teams forwarding is on: questions can be issued and the answers folder is watched.</summary>
    public bool Enabled { get; init; }
    /// <summary>Ordinary pane notifications become questions (explicit <c>sterm ask</c> always does).</summary>
    public bool TwoWay { get; init; } = true;
    /// <summary>Resolved answers folder (null if none could be determined).</summary>
    public string? AnswersFolder { get; init; }
    public TimeSpan QuestionLifetime { get; init; } = TimeSpan.FromHours(24);
    /// <summary>Keep a "Message an agent" card in the Teams chat (setting on; Teams configuration is checked separately).</summary>
    public bool MessageCard { get; init; } = true;
    /// <summary>Configured recipient UPN ("my account"); null = use the one learned from the first answer.</summary>
    public string? MyAccount { get; init; }
    public int MaxAnswerLength { get; init; } = DefaultMaxAnswerLength;
    /// <summary>Pause between typing the text and pressing Enter (TUIs treat one fast chunk as a paste).</summary>
    public TimeSpan EnterDelay { get; init; } = TimeSpan.FromMilliseconds(150);
    /// <summary>
    /// How long a pane may stay without printing a new line after an answer was typed before Shepherd Term
    /// sends a "still waiting" follow-up card. Zero = no follow-ups.
    /// </summary>
    public TimeSpan FollowUpWindow { get; init; } = TimeSpan.FromSeconds(8);

    public static TeamsAskOptions FromSettings(ShepherdSettings s, Func<string, string?>? environment = null) => new()
    {
        Enabled = s.TeamsNotificationsEnabled,
        TwoWay = s.TeamsTwoWayReplies,
        AnswersFolder = ResolveAnswersFolder(s.TeamsAnswersFolder, environment ?? Environment.GetEnvironmentVariable),
        QuestionLifetime = LifetimeFromHours(s.TeamsQuestionLifetimeHours),
        MessageCard = s.TeamsMessageCardEnabled,
        MyAccount = string.IsNullOrWhiteSpace(s.TeamsRecipient) ? null : s.TeamsRecipient.Trim(),
        FollowUpWindow = TimeSpan.FromSeconds(Math.Clamp(s.TeamsFollowUpSeconds, 0, 600)),
    };

    /// <summary>Longest question lifetime: the flow's "wait for a response" gives up after 30 days.</summary>
    public const int MaxQuestionLifetimeHours = 24 * 30;

    /// <summary>The lifetime setting (hours), clamped to 1 h … 30 days.</summary>
    public static TimeSpan LifetimeFromHours(int hours) =>
        TimeSpan.FromHours(Math.Clamp(hours, 1, MaxQuestionLifetimeHours));

    /// <summary>
    /// Configured folder (environment variables expanded), else <c>%OneDriveCommercial%\cmux\answers</c>,
    /// else <c>%OneDrive%\cmux\answers</c>, else null. The OneDrive folder keeps its cmux-era name on
    /// purpose: the Power Automate flow (docs/teams-flow/sterm-teams-flow.zip, and every flow users
    /// already imported) writes answers to <c>/cmux/answers</c>.
    /// </summary>
    public static string? ResolveAnswersFolder(string? configured, Func<string, string?> environment)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return ExpandVariables(configured.Trim(), environment);

        foreach (var variable in new[] { "OneDriveCommercial", "OneDrive" })
        {
            var root = environment(variable);
            if (!string.IsNullOrWhiteSpace(root))
                return System.IO.Path.Combine(root.Trim(), "cmux", "answers");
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
/// Append-only decision log (<c>%LOCALAPPDATA%\ShepherdTerm\logs\teams-inbound.log</c> in production).
/// Records decisions, reasons, a short question-id prefix and pane ids; never answer text or the
/// webhook URL. Rotates at 1 MB.
/// </summary>
public sealed class TeamsAskLog
{
    public const long MaxBytes = 1024 * 1024;

    public static string DefaultPath { get; } =
        ShepherdTerm.Core.Config.ShepherdPaths.Combine("logs", "teams-inbound.log");

    private readonly string? _path;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _lock = new();

    public TeamsAskLog(string? path, Func<DateTimeOffset>? utcNow = null)
    {
        _path = path;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public string? Path => _path;

    public void Write(string line)
    {
        var entry = $"{_utcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)} {OneLine(line)}";
        System.Diagnostics.Debug.WriteLine($"[TeamsAsk] {entry}");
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
                // Logging must never break answer handling.
            }
        }
    }

    private static string OneLine(string s) => s.Replace('\r', ' ').Replace('\n', ' ');
}
