using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Cmux.Core.Services;

/// <summary>
/// Issues short reply codes (#K7Q) that tie a Teams reply to one pane.
/// <para>
/// Policy: one code per pane. While the pane keeps asking and hasn't been answered, later
/// notifications reuse its code (and extend its lifetime). Once a reply has been routed, or the
/// code expired, the pane's next notification gets a fresh code and the old one is retired, so a
/// late reply to an old question can never land on a newer one.
/// </para>
/// Retired/expired codes are kept for <see cref="HistoryRetention"/> so they are not reissued
/// and a late reply gets an "expired" answer instead of "unknown".
/// </summary>
public sealed partial class TeamsReplyCodeRegistry
{
    /// <summary>No 0/O, 1/I/L: unambiguous when read on a phone.</summary>
    public const string Alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
    public const int CodeLength = 3;
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan HistoryRetention = TimeSpan.FromDays(7);

    private readonly TeamsInboundStateStore _store;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<int, int> _random;

    /// <param name="random">Test hook: returns a value in [0, n).</param>
    public TeamsReplyCodeRegistry(TeamsInboundStateStore store, Func<DateTimeOffset>? utcNow = null, Func<int, int>? random = null)
    {
        _store = store;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _random = random ?? RandomNumberGenerator.GetInt32;
    }

    /// <summary>True for 3–4 characters from <see cref="Alphabet"/> (case-insensitive, no '#').</summary>
    public static bool IsWellFormed(string? code) =>
        code is { Length: >= 3 and <= 4 } && code.ToUpperInvariant().All(c => Alphabet.Contains(c));

    /// <summary>All <c>#CODE</c> tokens in <paramref name="text"/> (upper-cased, distinct, in order).</summary>
    public static IReadOnlyList<string> FindCodeTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return [];
        return CodeTokenRegex().Matches(text)
            .Select(m => m.Groups[1].Value.ToUpperInvariant())
            .Where(IsWellFormed)
            .Distinct()
            .ToList();
    }

    /// <summary>Removes every <c>#CODE</c> token for <paramref name="code"/> from the text.</summary>
    public static string RemoveCodeToken(string text, string code) =>
        Regex.Replace(text, $@"(?<![A-Za-z0-9])#{Regex.Escape(code)}(?![A-Za-z0-9])", " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Generates a random code of the given length.</summary>
    public string Generate(int length = CodeLength)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
            chars[i] = Alphabet[_random(Alphabet.Length)];
        return new string(chars);
    }

    /// <summary>Returns the pane's code for a new notification (reused or fresh, see class docs).</summary>
    public TeamsReplyCodeEntry Issue(
        TeamsPaneRef pane,
        string? workspaceName,
        string? paneTitle,
        string? questionSummary,
        TimeSpan? lifetime = null)
    {
        var life = lifetime is { } l && l > TimeSpan.Zero ? l : DefaultLifetime;
        return _store.Update(state =>
        {
            var now = _utcNow();
            Prune(state, now);

            var current = state.Codes.FirstOrDefault(c => c.RetiredAt == null && SamePane(c, pane));
            if (current != null && current.IsActive(now) && current.AnsweredAt == null)
            {
                current.LastNotifiedAt = now;
                current.ExpiresAt = now + life;
                current.WorkspaceName = workspaceName ?? current.WorkspaceName;
                current.PaneTitle = paneTitle ?? current.PaneTitle;
                current.QuestionSummary = questionSummary ?? current.QuestionSummary;
                return current with { };
            }

            if (current != null)
                current.RetiredAt = now;

            var entry = new TeamsReplyCodeEntry
            {
                Code = NewUniqueCode(state),
                WorkspaceId = pane.WorkspaceId,
                SurfaceId = pane.SurfaceId,
                PaneId = pane.PaneId,
                WorkspaceName = workspaceName,
                PaneTitle = paneTitle,
                QuestionSummary = questionSummary,
                CreatedAt = now,
                LastNotifiedAt = now,
                ExpiresAt = now + life,
            };
            state.Codes.Add(entry);
            return entry with { };
        });
    }

    /// <summary>Any known code (active, expired or retired), or null.</summary>
    public TeamsReplyCodeEntry? Find(string code)
    {
        var key = code.TrimStart('#').ToUpperInvariant();
        return _store.Read(s => s.Codes.LastOrDefault(c => c.Code == key) is { } e ? e with { } : null);
    }

    /// <summary>The code if it is currently routable, else null.</summary>
    public TeamsReplyCodeEntry? FindActive(string code)
    {
        var e = Find(code);
        return e != null && e.IsActive(_utcNow()) ? e : null;
    }

    public IReadOnlyList<TeamsReplyCodeEntry> GetActive()
    {
        var now = _utcNow();
        return _store.Read(s => s.Codes.Where(c => c.IsActive(now)).Select(c => c with { }).ToList());
    }

    /// <summary>Marks a code as answered; optionally extends its lifetime from now.</summary>
    public void MarkAnswered(string code, TimeSpan? extendBy = null)
    {
        var key = code.TrimStart('#').ToUpperInvariant();
        _store.Update(s =>
        {
            var now = _utcNow();
            var e = s.Codes.LastOrDefault(c => c.Code == key);
            if (e == null) return;
            e.AnsweredAt = now;
            if (extendBy is { } ext && now + ext > e.ExpiresAt)
                e.ExpiresAt = now + ext;
        });
    }

    /// <summary>Retires every active code for panes that no longer exist.</summary>
    public int RetireWhere(Func<TeamsReplyCodeEntry, bool> predicate) => _store.Update(s =>
    {
        var now = _utcNow();
        var n = 0;
        foreach (var e in s.Codes.Where(c => c.IsActive(now) && predicate(c with { })))
        {
            e.RetiredAt = now;
            n++;
        }
        return n;
    });

    private string NewUniqueCode(TeamsInboundState state)
    {
        var used = new HashSet<string>(state.Codes.Select(c => c.Code), StringComparer.Ordinal);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var code = Generate(CodeLength);
            if (!used.Contains(code))
                return code;
        }
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var code = Generate(CodeLength + 1);
            if (!used.Contains(code))
                return code;
        }
        throw new InvalidOperationException("Could not allocate a unique reply code");
    }

    private static void Prune(TeamsInboundState state, DateTimeOffset now) =>
        state.Codes.RemoveAll(c => (c.RetiredAt ?? c.ExpiresAt) + HistoryRetention < now);

    private static bool SamePane(TeamsReplyCodeEntry e, TeamsPaneRef pane) =>
        e.PaneId == pane.PaneId && e.SurfaceId == pane.SurfaceId && e.WorkspaceId == pane.WorkspaceId;

    [GeneratedRegex(@"(?<![A-Za-z0-9&])#([A-Za-z0-9]{3,4})(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex CodeTokenRegex();
}
