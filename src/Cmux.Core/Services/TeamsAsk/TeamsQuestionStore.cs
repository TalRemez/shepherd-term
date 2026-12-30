using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cmux.Core.Services;

/// <summary>Identifies a pane: workspace → surface (tab) → pane.</summary>
public sealed record TeamsPaneRef(string WorkspaceId, string SurfaceId, string PaneId);

/// <summary>What kind of card a <see cref="TeamsQuestion"/> belongs to (persisted; null = a question).</summary>
public static class TeamsQuestionKind
{
    /// <summary>An update (<c>cmux notify --update</c>): the agent isn't waiting; a reply is optional.</summary>
    public const string Update = "update";
    /// <summary>The "Message an agent" card: the answer names the pane (a per-card token).</summary>
    public const string Message = "message";
}

/// <summary>
/// One entry of a "Message an agent" card's pane dropdown. The card only carries the opaque
/// <see cref="Token"/>; the pane ids never leave cmux.
/// </summary>
public sealed record TeamsPaneChoice
{
    public string Token { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string SurfaceId { get; set; } = "";
    public string PaneId { get; set; } = "";
    public string? Label { get; set; }

    [JsonIgnore]
    public TeamsPaneRef Pane => new(WorkspaceId, SurfaceId, PaneId);
}

/// <summary>A question card cmux sent; its id is the capability that lets an answer reach the pane.</summary>
public sealed record TeamsQuestion
{
    public string Id { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string SurfaceId { get; set; } = "";
    public string PaneId { get; set; } = "";
    public string? WorkspaceName { get; set; }
    public string? PaneTitle { get; set; }
    /// <summary>Settings → "Test round trip": no pane, nothing is typed.</summary>
    public bool IsTest { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AnsweredAt { get; set; }
    /// <summary>
    /// Items of a <c>--menu</c> question (null otherwise): a single digit 1..n answer is typed
    /// without Enter, since single-key menus (ReadKey) would pass the Enter on to the next prompt.
    /// </summary>
    public int? MenuCount { get; set; }

    /// <summary><see cref="TeamsQuestionKind"/> (null = a question an agent is waiting on).</summary>
    public string? Kind { get; set; }

    /// <summary>"Message an agent" card: the panes it offers, by token (null for other kinds).</summary>
    public List<TeamsPaneChoice>? Choices { get; set; }

    /// <summary>
    /// "Message an agent" card replaced by a newer one (the pane list changed). Informational: the
    /// old card still works while it is outstanding and the chosen pane exists.
    /// </summary>
    public string? SupersededBy { get; set; }

    [JsonIgnore]
    public bool IsUpdate => Kind == TeamsQuestionKind.Update;

    [JsonIgnore]
    public bool IsMessageCard => Kind == TeamsQuestionKind.Message;

    /// <summary>The message card's choice for <paramref name="token"/> (exact match), else null.</summary>
    public TeamsPaneChoice? FindChoice(string? token) =>
        string.IsNullOrEmpty(token) ? null : Choices?.FirstOrDefault(c => string.Equals(c.Token, token, StringComparison.Ordinal));

    /// <summary>
    /// The pane when the question was issued, to detect that the agent has exited by the time the
    /// answer arrives. In memory only: after a restart prompt counters start over.
    /// </summary>
    [JsonIgnore]
    public TeamsPaneSnapshot? IssuedState { get; set; }

    [JsonIgnore]
    public TeamsPaneRef Pane => new(WorkspaceId, SurfaceId, PaneId);

    public bool IsOutstanding(DateTimeOffset now) => AnsweredAt == null && now < ExpiresAt;
}

public sealed class TeamsAskState
{
    public List<TeamsQuestion> Questions { get; set; } = [];
    /// <summary>Responder UPN learned from the first valid answer (soft responder check).</summary>
    public string? MyAccount { get; set; }
    /// <summary>The live "Message an agent" card (at most one), and when it was posted.</summary>
    public string? MessageCardId { get; set; }
    public DateTimeOffset? MessageCardPostedAt { get; set; }
}

/// <summary>
/// Thread-safe, persisted question registry (<c>teams-ask-state.json</c>). The path is injectable
/// so tests never touch <c>%LOCALAPPDATA%</c>. Questions survive restarts, so a card answered
/// after cmux restarted still reaches its pane.
/// </summary>
public sealed class TeamsQuestionStore
{
    /// <summary>16 random bytes → 26 base32 characters (128 bits of entropy).</summary>
    public const int IdLength = 26;
    public const int MaxQuestions = 5000;
    /// <summary>Answered/expired questions are kept this long so late answers get a precise reason.</summary>
    public static readonly TimeSpan KeepAfterExpiry = TimeSpan.FromDays(7);

    private const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    public static string DefaultPath { get; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cmux", "teams-ask-state.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string? _path;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _lock = new();
    private TeamsAskState _state;

    /// <param name="path">State file (null = in memory only).</param>
    public TeamsQuestionStore(string? path, Func<DateTimeOffset>? utcNow = null)
    {
        _path = path;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _state = Load(path);
    }

    public string? Path => _path;

    /// <summary>A new cryptographically random question id (lowercase base32, <see cref="IdLength"/> chars).</summary>
    public static string NewId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        var chars = new char[IdLength];
        int buffer = 0, bits = 0, n = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                chars[n++] = Base32Alphabet[(buffer >> (bits - 5)) & 31];
                bits -= 5;
            }
        }
        if (bits > 0)
            chars[n++] = Base32Alphabet[(buffer << (5 - bits)) & 31];
        return new string(chars, 0, n);
    }

    /// <summary>26–32 characters of base32 (or hex, which is a subset of [a-z0-9]): anything else is never ours.</summary>
    public static bool IsWellFormedId(string? id)
    {
        if (id == null || id.Length < 26 || id.Length > 32)
            return false;
        foreach (var c in id)
        {
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'))
                return false;
        }
        return true;
    }

    /// <summary>Issues a question for <paramref name="pane"/> (or a pane-less test question).</summary>
    public TeamsQuestion Issue(
        TeamsPaneRef? pane, string? workspaceName, string? paneTitle, TimeSpan lifetime, bool isTest = false,
        TeamsPaneSnapshot? issuedState = null, int? menuCount = null,
        string? kind = null, IReadOnlyList<TeamsPaneChoice>? choices = null)
    {
        var now = _utcNow();
        lock (_lock)
        {
            string id;
            do id = NewId();
            while (_state.Questions.Any(q => string.Equals(q.Id, id, StringComparison.OrdinalIgnoreCase)));

            var question = new TeamsQuestion
            {
                Id = id,
                WorkspaceId = pane?.WorkspaceId ?? "",
                SurfaceId = pane?.SurfaceId ?? "",
                PaneId = pane?.PaneId ?? "",
                WorkspaceName = workspaceName,
                PaneTitle = paneTitle,
                IsTest = isTest,
                CreatedAt = now,
                ExpiresAt = now + lifetime,
                IssuedState = issuedState,
                MenuCount = menuCount is > 0 ? menuCount : null,
                Kind = kind,
                Choices = choices is { Count: > 0 } ? choices.Select(c => c with { }).ToList() : null,
            };
            _state.Questions.Add(question);
            Prune(now);
            Save();
            return question with { };
        }
    }

    public TeamsQuestion? Find(string? id)
    {
        if (string.IsNullOrEmpty(id))
            return null;
        lock (_lock)
            return _state.Questions.FirstOrDefault(q => string.Equals(q.Id, id, StringComparison.OrdinalIgnoreCase)) is { } q ? q with { } : null;
    }

    /// <summary>Questions that can still be answered.</summary>
    public IReadOnlyList<TeamsQuestion> Outstanding()
    {
        var now = _utcNow();
        lock (_lock)
            return _state.Questions.Where(q => q.IsOutstanding(now)).Select(q => q with { }).ToList();
    }

    /// <summary>
    /// Marks the question answered if it is still outstanding. Atomic: of two answers racing for one
    /// question, exactly one wins. Returns null on success, else the reason.
    /// </summary>
    public string? TryClaim(string id)
    {
        var now = _utcNow();
        lock (_lock)
        {
            var q = _state.Questions.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (q == null)
                return "unknown question";
            if (q.AnsweredAt != null)
                return "already answered";
            if (now >= q.ExpiresAt)
                return "expired";
            q.AnsweredAt = now;
            Save();
            return null;
        }
    }

    /// <summary>The live "Message an agent" card id and when it was posted (both null if none).</summary>
    public (string? Id, DateTimeOffset? PostedAt) MessageCard
    {
        get { lock (_lock) return (_state.MessageCardId, _state.MessageCardPostedAt); }
    }

    /// <summary>Records the live "Message an agent" card; the previous one (if unanswered) is marked superseded.</summary>
    public void SetMessageCard(string id, DateTimeOffset postedAt)
    {
        lock (_lock)
        {
            var previous = _state.MessageCardId;
            if (previous != null && !string.Equals(previous, id, StringComparison.OrdinalIgnoreCase)
                && _state.Questions.FirstOrDefault(q => string.Equals(q.Id, previous, StringComparison.OrdinalIgnoreCase)) is { AnsweredAt: null } old)
                old.SupersededBy = id;
            _state.MessageCardId = id;
            _state.MessageCardPostedAt = postedAt;
            Save();
        }
    }

    public string? LearnedAccount
    {
        get { lock (_lock) return _state.MyAccount; }
    }

    /// <summary>Remembers the responder of the first valid answer (no-op once known).</summary>
    public void LearnAccount(string? upn)
    {
        if (string.IsNullOrWhiteSpace(upn))
            return;
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(_state.MyAccount))
                return;
            _state.MyAccount = upn.Trim();
            Save();
        }
    }

    /// <summary>Forgets the learned account (Settings).</summary>
    public void ForgetAccount()
    {
        lock (_lock)
        {
            _state.MyAccount = null;
            Save();
        }
    }

    private void Prune(DateTimeOffset now)
    {
        _state.Questions.RemoveAll(q => now - q.ExpiresAt > KeepAfterExpiry);
        if (_state.Questions.Count > MaxQuestions)
            _state.Questions.RemoveRange(0, _state.Questions.Count - MaxQuestions);
    }

    private static TeamsAskState Load(string? path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return new TeamsAskState();
            var state = JsonSerializer.Deserialize<TeamsAskState>(File.ReadAllText(path), JsonOptions) ?? new TeamsAskState();
            state.Questions ??= [];
            return state;
        }
        catch
        {
            // Corrupt state: start fresh. Old cards then simply can't be answered any more.
            return new TeamsAskState();
        }
    }

    private void Save()
    {
        if (string.IsNullOrEmpty(_path))
            return;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, JsonOptions));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // Persistence is best effort; in-memory state stays authoritative.
        }
    }
}
