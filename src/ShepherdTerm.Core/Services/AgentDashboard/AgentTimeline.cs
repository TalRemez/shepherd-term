using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services;

/// <summary>What happened in an agent pane (one line of its timeline).</summary>
public enum AgentTimelineEventKind
{
    /// <summary>The pane's status changed (working / idle / needs you / no agent).</summary>
    StateChanged,
    /// <summary>A notification was raised from the pane (OSC 9/99/777, <c>sterm notify</c>, hook).</summary>
    Notification,
    /// <summary>A question was raised from the pane (<c>sterm ask</c>, options/menu).</summary>
    Question,
    /// <summary>A question card for the pane was sent to Teams.</summary>
    TeamsQuestion,
    /// <summary>The user answered (typed locally, or from Teams). Never the answer text.</summary>
    Answer,
    /// <summary>A "still waiting" follow-up card went to Teams.</summary>
    FollowUp,
    /// <summary>After a restart, the agent's resume command was prepared in the pane.</summary>
    ResumePrepared,
    /// <summary>An agent session started (hook) in the pane.</summary>
    SessionStart,
    /// <summary>An agent session ended (hook).</summary>
    SessionEnd,
}

/// <summary>What caused a timeline event (mainly state changes).</summary>
public static class AgentTimelineSource
{
    public const string Hook = "hook";
    public const string Output = "output";
    public const string Bell = "bell";
    public const string Notification = "notification";
    public const string Teams = "teams";
    /// <summary>The user typed into the pane in Shepherd Term.</summary>
    public const string Input = "input";
    /// <summary>The shell drew its prompt: the agent exited.</summary>
    public const string Prompt = "prompt";
    public const string Restore = "restore";
}

/// <summary>
/// One timeline entry. Holds no prompt or answer text: titles and bodies of notifications are
/// cleaned and truncated (<see cref="AgentTimelineText.Clean"/>), answers only carry where they
/// came from and optionally their length, session ids are cut to a prefix.
/// </summary>
public sealed record AgentTimelineEvent
{
    public DateTimeOffset At { get; init; }
    public string PaneId { get; init; } = "";
    public AgentTimelineEventKind Kind { get; init; }
    /// <summary>New state (<see cref="AgentTimelineEventKind.StateChanged"/>).</summary>
    public PaneActivity? State { get; init; }
    /// <summary><see cref="AgentTimelineSource"/> value.</summary>
    public string? Source { get; init; }
    public string? Title { get; init; }
    public string? Detail { get; init; }
    public string? Agent { get; init; }
    /// <summary>First 8 characters of the agent session id.</summary>
    public string? Session { get; init; }
    /// <summary>Length of an answer (never its text), when known.</summary>
    public int? Length { get; init; }

    /// <summary>Non-color icon per event type (the timeline view and "copy as text").</summary>
    public string Icon => AgentTimelineText.IconFor(Kind, State);

    /// <summary>"Needs you (bell)", "Answered from Teams", "Notification: Build done — tests passed".</summary>
    public string Summary => AgentTimelineText.Summarize(this);

    /// <summary>One line for "copy as text": local time, icon, summary.</summary>
    public string ToText(TimeZoneInfo? zone = null)
    {
        var local = TimeZoneInfo.ConvertTime(At, zone ?? TimeZoneInfo.Local);
        return $"{local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}  {Icon}  {Summary}";
    }
}

/// <summary>Text helpers for the timeline: cleaning, icons, summaries.</summary>
public static partial class AgentTimelineText
{
    public const int MaxTitleLength = 80;
    public const int MaxDetailLength = 160;
    public const int SessionPrefixLength = 8;

    /// <summary>
    /// Single line, no control characters, secrets redacted (same rules as the command log), URLs
    /// cut to their host (webhook URLs carry their signature in the query), truncated with "…".
    /// </summary>
    public static string? Clean(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var sb = new StringBuilder(Math.Min(text.Length, maxLength * 2));
        var space = false;
        foreach (var c in text)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space)
            {
                sb.Append(' ');
                space = false;
            }
            sb.Append(c);
            if (sb.Length > maxLength * 4)
                break;
        }
        var clean = UrlRegex().Replace(CommandLogService.RedactSecrets(sb.ToString()), "$1/…");
        if (clean.Length > maxLength)
            clean = clean[..Math.Max(0, maxLength - 1)].TrimEnd() + "…";
        return clean.Length == 0 ? null : clean;
    }

    public static string? SessionPrefix(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;
        var id = sessionId.Trim();
        return id.Length <= SessionPrefixLength ? id : id[..SessionPrefixLength];
    }

    public static string IconFor(AgentTimelineEventKind kind, PaneActivity? state) => kind switch
    {
        AgentTimelineEventKind.StateChanged => state switch
        {
            PaneActivity.NeedsInput => "!",
            PaneActivity.Working => "⟳",
            PaneActivity.Idle => "○",
            _ => "■",
        },
        AgentTimelineEventKind.Notification => "✉",
        AgentTimelineEventKind.Question => "?",
        AgentTimelineEventKind.TeamsQuestion => "⇗",
        AgentTimelineEventKind.Answer => "✓",
        AgentTimelineEventKind.FollowUp => "⟲",
        AgentTimelineEventKind.ResumePrepared => "↻",
        AgentTimelineEventKind.SessionStart => "▶",
        AgentTimelineEventKind.SessionEnd => "◼",
        _ => "·",
    };

    /// <summary>Filter / legend name of an event type.</summary>
    public static string KindLabel(AgentTimelineEventKind kind) => kind switch
    {
        AgentTimelineEventKind.StateChanged => "Status",
        AgentTimelineEventKind.Notification => "Notification",
        AgentTimelineEventKind.Question => "Question",
        AgentTimelineEventKind.TeamsQuestion => "Sent to Teams",
        AgentTimelineEventKind.Answer => "Answer",
        AgentTimelineEventKind.FollowUp => "Follow-up",
        AgentTimelineEventKind.ResumePrepared => "Resume",
        AgentTimelineEventKind.SessionStart => "Session start",
        AgentTimelineEventKind.SessionEnd => "Session end",
        _ => kind.ToString(),
    };

    public static string SourceLabel(string? source) => source switch
    {
        AgentTimelineSource.Input => "typed locally",
        AgentTimelineSource.Teams => "from Teams",
        AgentTimelineSource.Prompt => "shell prompt",
        null or "" => "",
        _ => source,
    };

    public static string Summarize(AgentTimelineEvent e)
    {
        var text = e.Kind switch
        {
            AgentTimelineEventKind.StateChanged => (e.State is PaneActivity.None or null ? "No agent" : PaneActivityTracker.Label(e.State.Value))
                + (string.IsNullOrEmpty(e.Source) ? "" : $" ({SourceLabel(e.Source)})"),
            AgentTimelineEventKind.Notification => Join("Notification", e.Title, e.Detail),
            AgentTimelineEventKind.Question => Join("Question", e.Title, e.Detail),
            AgentTimelineEventKind.TeamsQuestion => "Question sent to Teams",
            AgentTimelineEventKind.Answer => (e.Source == AgentTimelineSource.Teams ? "Answered from Teams" : "Answered (typed locally)")
                + (e.Length is int n ? $", {n} chars" : ""),
            AgentTimelineEventKind.FollowUp => Join("Follow-up sent", e.Title, null),
            AgentTimelineEventKind.ResumePrepared => "Resume prepared" + AgentSuffix(e),
            AgentTimelineEventKind.SessionStart => "Session started" + AgentSuffix(e),
            AgentTimelineEventKind.SessionEnd => "Session ended" + AgentSuffix(e),
            _ => e.Kind.ToString(),
        };
        return text;

        static string Join(string label, string? title, string? detail)
        {
            var parts = new[] { title, detail }.Where(p => !string.IsNullOrEmpty(p)).ToList();
            return parts.Count == 0 ? label : $"{label}: {string.Join(" — ", parts)}";
        }

        static string AgentSuffix(AgentTimelineEvent e)
        {
            var name = string.IsNullOrEmpty(e.Agent) ? null : RestoreBannerAgent(e.Agent);
            if (name == null && e.Session == null)
                return "";
            return " (" + string.Join(" ", new[] { name, e.Session }.Where(p => p != null)) + ")";
        }
    }

    /// <summary>"Claude" / "Codex" / the name as given.</summary>
    public static string RestoreBannerAgent(string agent) => agent.ToLowerInvariant() switch
    {
        AgentSessionInfo.Claude => "Claude",
        AgentSessionInfo.Codex => "Codex",
        _ => agent,
    };

    [GeneratedRegex(@"(\b[a-zA-Z][a-zA-Z0-9+.-]*://[^/\s?#]+)[^\s]*")]
    private static partial Regex UrlRegex();
}

/// <summary>A pane's current situation as the timeline recorder sees it (for the dashboard).</summary>
public sealed record AgentPaneSummary(
    PaneActivity State,
    DateTimeOffset? StateSince,
    bool HadAgent,
    string? LastMessage,
    DateTimeOffset? LastMessageAt,
    bool TeamsQuestionPending);

/// <summary>
/// Per-pane agent activity timeline: a ring buffer (default 500 events per pane, in memory) of state
/// changes with their cause, notifications and questions, answers (where from, never what), follow-ups,
/// resume and agent sessions. Thread-safe and clock-injectable. Callers feed it from the same events
/// the status colors use; it never touches the UI and does nothing per output chunk.
/// <para>
/// State-change sources are inferred: the edge signal noted (<see cref="NoteSignal"/>) within
/// <see cref="SignalWindow"/> before the change wins (hook, notification, Teams, typed input);
/// otherwise needs-you means a BEL, no agent means a shell prompt, anything else the pane's output.
/// </para>
/// </summary>
public sealed class AgentTimelineRecorder
{
    public const int DefaultCapacity = 500;
    public static readonly TimeSpan SignalWindow = TimeSpan.FromSeconds(2);
    /// <summary>An agent record older than this when first seen is history (restored), not a new session.</summary>
    public static readonly TimeSpan FreshSessionWindow = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private readonly Dictionary<string, PaneLog> _panes = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _now;
    private readonly int _capacity;

    public AgentTimelineRecorder(Func<DateTimeOffset>? utcNow = null, int capacity = DefaultCapacity)
    {
        _now = utcNow ?? (() => DateTimeOffset.UtcNow);
        _capacity = Math.Max(1, capacity);
    }

    /// <summary>An event was recorded (raised on the caller's thread, outside the lock).</summary>
    public event Action<AgentTimelineEvent>? Recorded;

    public int Capacity => _capacity;

    private sealed class PaneLog(int capacity)
    {
        public readonly AgentTimelineEvent?[] Ring = new AgentTimelineEvent?[capacity];
        public int Next;
        public int Count;
        public PaneActivity State;
        public DateTimeOffset? StateSince;
        public bool HadAgent;
        public string? Signal;
        public DateTimeOffset SignalAt;
        public string? LastMessage;
        public DateTimeOffset? LastMessageAt;
        public bool TeamsPending;
        public bool Answered;
        public string? SessionKey;
        public string? EndedKey;

        public void Add(AgentTimelineEvent e)
        {
            Ring[Next] = e;
            Next = (Next + 1) % Ring.Length;
            Count = Math.Min(Count + 1, Ring.Length);
        }
    }

    private PaneLog Get(string paneId)
    {
        if (!_panes.TryGetValue(paneId, out var log))
            _panes[paneId] = log = new PaneLog(_capacity);
        return log;
    }

    /// <summary>Runs <paramref name="change"/> under the lock and raises <see cref="Recorded"/> for what it returns.</summary>
    private void Do(string? paneId, Func<PaneLog, DateTimeOffset, AgentTimelineEvent?> change)
    {
        if (string.IsNullOrEmpty(paneId))
            return;
        AgentTimelineEvent? recorded;
        lock (_lock)
        {
            var log = Get(paneId);
            recorded = change(log, _now());
            if (recorded != null)
                log.Add(recorded);
        }
        if (recorded != null)
            Recorded?.Invoke(recorded);
    }

    // ── Inputs ──────────────────────────────────────────────────

    /// <summary>An edge signal just reached the pane's status (see <see cref="AgentTimelineSource"/>).</summary>
    public void NoteSignal(string paneId, string source) => Do(paneId, (p, now) =>
    {
        p.Signal = source;
        p.SignalAt = now;
        return null;
    });

    /// <summary>The pane's published status changed (from <c>PaneActivityTracker.StateChanged</c>).</summary>
    public void OnStateChanged(string paneId, PaneActivity state) => Do(paneId, (p, now) =>
    {
        if (p.State == state && p.StateSince != null)
            return null;
        // A pane that never had an agent and stays undecorated isn't worth a line.
        if (state == PaneActivity.None && !p.HadAgent)
            return null;
        var source = p.Signal != null && now - p.SignalAt <= SignalWindow
            ? p.Signal
            : state switch
            {
                PaneActivity.NeedsInput => AgentTimelineSource.Bell,
                PaneActivity.None => AgentTimelineSource.Prompt,
                _ => AgentTimelineSource.Output,
            };
        if (state == PaneActivity.NeedsInput && p.State != PaneActivity.NeedsInput)
            p.Answered = false;
        if (state != PaneActivity.NeedsInput)
            p.TeamsPending = false;
        p.State = state;
        p.StateSince = now;
        if (state != PaneActivity.None)
            p.HadAgent = true;
        return new AgentTimelineEvent { At = now, PaneId = paneId, Kind = AgentTimelineEventKind.StateChanged, State = state, Source = source };
    });

    /// <summary>A notification (or, with <paramref name="question"/>, a question) was raised from the pane.</summary>
    public void OnNotification(string paneId, string? title, string? body, bool question) => Do(paneId, (p, now) =>
    {
        p.Signal = AgentTimelineSource.Notification;
        p.SignalAt = now;
        p.HadAgent = true;
        var cleanTitle = AgentTimelineText.Clean(title, AgentTimelineText.MaxTitleLength);
        var cleanBody = AgentTimelineText.Clean(body, AgentTimelineText.MaxDetailLength);
        p.LastMessage = cleanBody == null ? cleanTitle : cleanTitle == null ? cleanBody : $"{cleanTitle}: {cleanBody}";
        p.LastMessageAt = now;
        return new AgentTimelineEvent
        {
            At = now,
            PaneId = paneId,
            Kind = question ? AgentTimelineEventKind.Question : AgentTimelineEventKind.Notification,
            Source = AgentTimelineSource.Notification,
            Title = cleanTitle,
            Detail = cleanBody,
        };
    });

    /// <summary>A question card for the pane went to Teams: a Teams question is pending until answered.</summary>
    public void OnTeamsQuestion(string paneId) => Do(paneId, (p, now) =>
    {
        p.Signal = AgentTimelineSource.Teams;
        p.SignalAt = now;
        p.TeamsPending = true;
        p.HadAgent = true;
        return new AgentTimelineEvent { At = now, PaneId = paneId, Kind = AgentTimelineEventKind.TeamsQuestion, Source = AgentTimelineSource.Teams };
    });

    /// <summary>An answer from Teams was typed into the pane. Takes the length only: answer text is never recorded.</summary>
    public void OnTeamsAnswer(string paneId, int? length = null) => Do(paneId, (p, now) =>
    {
        p.Signal = AgentTimelineSource.Teams;
        p.SignalAt = now;
        p.TeamsPending = false;
        p.Answered = true;
        return new AgentTimelineEvent
        {
            At = now, PaneId = paneId, Kind = AgentTimelineEventKind.Answer, Source = AgentTimelineSource.Teams,
            Length = length is >= 0 ? length : null,
        };
    });

    /// <summary>
    /// The user typed into the pane in Shepherd Term (per keystroke; cheap). The first input while the pane
    /// needs the user is recorded as an answer typed locally; what was typed is never seen here.
    /// </summary>
    public void OnLocalInput(string paneId) => Do(paneId, (p, now) =>
    {
        p.Signal = AgentTimelineSource.Input;
        p.SignalAt = now;
        if (p.State != PaneActivity.NeedsInput || p.Answered)
            return null;
        p.Answered = true;
        p.TeamsPending = false;
        return new AgentTimelineEvent { At = now, PaneId = paneId, Kind = AgentTimelineEventKind.Answer, Source = AgentTimelineSource.Input };
    });

    /// <summary>A "still waiting" follow-up card for the pane went to Teams.</summary>
    public void OnFollowUp(string paneId, string? title) => Do(paneId, (p, now) =>
    {
        p.Signal = AgentTimelineSource.Teams;
        p.SignalAt = now;
        p.TeamsPending = true;
        return new AgentTimelineEvent
        {
            At = now, PaneId = paneId, Kind = AgentTimelineEventKind.FollowUp, Source = AgentTimelineSource.Teams,
            Title = AgentTimelineText.Clean(title, AgentTimelineText.MaxTitleLength),
        };
    });

    /// <summary>After a restart the pane's agent resume command was prepared.</summary>
    public void OnResumePrepared(string paneId, string? agent, string? sessionId) => Do(paneId, (p, now) =>
    {
        p.HadAgent = true;
        return new AgentTimelineEvent
        {
            At = now, PaneId = paneId, Kind = AgentTimelineEventKind.ResumePrepared, Source = AgentTimelineSource.Restore,
            Agent = agent, Session = AgentTimelineText.SessionPrefix(sessionId),
        };
    });

    /// <summary>
    /// The pane's agent session record changed (<c>PaneAgentSessionStore.Changed</c>): a new session id
    /// is a session start, a <c>SessionEnd</c> hook event an end. A fresh record also counts as a hook
    /// signal for the next state change. Records older than <see cref="FreshSessionWindow"/> seen for
    /// the first time (restored from disk) are remembered without an event.
    /// </summary>
    public void OnAgentSession(string paneId, AgentSessionInfo? info) => Do(paneId, (p, now) =>
    {
        if (info == null || string.IsNullOrEmpty(info.Agent))
            return null;
        var fresh = now - info.UpdatedAt <= FreshSessionWindow;
        if (fresh)
        {
            p.Signal = AgentTimelineSource.Hook;
            p.SignalAt = now;
        }
        p.HadAgent = true;
        var key = $"{info.Agent}|{info.SessionId}";
        var session = AgentTimelineText.SessionPrefix(info.SessionId);
        if (string.Equals(info.LastEvent, "SessionEnd", StringComparison.OrdinalIgnoreCase))
        {
            p.SessionKey = key;
            if (p.EndedKey == key || !fresh)
                return null;
            p.EndedKey = key;
            return new AgentTimelineEvent { At = now, PaneId = paneId, Kind = AgentTimelineEventKind.SessionEnd, Source = AgentTimelineSource.Hook, Agent = info.Agent, Session = session };
        }
        if (p.SessionKey == key)
            return null;
        var first = p.SessionKey == null;
        p.SessionKey = key;
        p.EndedKey = null;
        if (first && !fresh)
            return null;
        return new AgentTimelineEvent { At = now, PaneId = paneId, Kind = AgentTimelineEventKind.SessionStart, Source = AgentTimelineSource.Hook, Agent = info.Agent, Session = session };
    });

    // ── Queries ─────────────────────────────────────────────────

    /// <summary>The pane's events, newest first.</summary>
    public IReadOnlyList<AgentTimelineEvent> Events(string paneId)
    {
        lock (_lock)
        {
            if (!_panes.TryGetValue(paneId, out var p) || p.Count == 0)
                return [];
            var list = new List<AgentTimelineEvent>(p.Count);
            for (var i = 1; i <= p.Count; i++)
                list.Add(p.Ring[(p.Next - i + p.Ring.Length) % p.Ring.Length]!);
            return list;
        }
    }

    public AgentPaneSummary? Summary(string paneId)
    {
        lock (_lock)
        {
            if (!_panes.TryGetValue(paneId, out var p))
                return null;
            return new AgentPaneSummary(p.State, p.StateSince, p.HadAgent, p.LastMessage, p.LastMessageAt, p.TeamsPending);
        }
    }

    public IReadOnlyCollection<string> Panes
    {
        get { lock (_lock) return _panes.Keys.ToList(); }
    }

    /// <summary>Everything as text, newest first (the timeline's "Copy").</summary>
    public static string ToText(IEnumerable<AgentTimelineEvent> events, TimeZoneInfo? zone = null) =>
        string.Join(Environment.NewLine, events.Select(e => e.ToText(zone)));
}
