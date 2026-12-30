using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// "Still waiting" follow-ups. A Teams card accepts one response (the flow then replaces it with
/// "✅ Sent to Shepherd Term"), so when an answer doesn't get the agent moving (wrong kind of input, answer
/// rejected and asked again without a new line…) the user would have no way to continue from the
/// phone. After an answer is typed into a pane, the pane's output is watched for
/// <see cref="TeamsAskOptions.FollowUpWindow"/>: no new line (<c>\n</c>) in that time means the
/// agent is probably still waiting, and a new question card for the same pane is sent through the
/// normal dispatch path (so focus / Away / defer rules apply). The echo of the typed answer never
/// contains a new line (answers are sanitized to one line), so it doesn't count as moving on.
/// At most <see cref="MaxFollowUps"/> per original question; none after local input or when the
/// pane closed. Never throws.
/// </summary>
public sealed class TeamsFollowUpService
{
    public const int MaxFollowUps = 3;
    public const int SummaryLength = 40;
    /// <summary>Remembered questions (in memory only; a card answered after a restart gets no follow-up).</summary>
    public const int MaxTracked = 1000;

    private readonly ITeamsPaneHost _host;
    private readonly Func<TeamsAskOptions> _options;
    private readonly TeamsAskLog _log;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _lock = new();

    // Question id → what was asked (and how deep in a follow-up chain it is).
    private readonly Dictionary<string, Chain> _chains = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _chainOrder = new();
    // Follow-up notification id → its chain, until the dispatch path issues its question id.
    private readonly Dictionary<string, Chain> _outgoing = new(StringComparer.Ordinal);
    private readonly Queue<string> _outgoingOrder = new();
    private readonly List<Watch> _active = [];
    private readonly List<Task> _running = [];
    // OnLocalInput runs on every keystroke: the empty case is a single volatile read.
    private volatile int _activeCount;

    /// <param name="Root">The original question (body, options, menu are repeated on every follow-up).</param>
    /// <param name="Depth">0 for the original question, 1… for follow-ups.</param>
    /// <param name="After">For follow-ups: the question id it follows.</param>
    /// <param name="Baseline">For follow-ups: the pane state when the original question was issued.</param>
    private sealed record Chain(TerminalNotification Root, int Depth, string? After, TeamsPaneSnapshot? Baseline = null);

    private sealed class Watch(TeamsFollowUpService owner, TeamsQuestion question, Chain chain) : IDisposable
    {
        public TeamsQuestion Question { get; } = question;
        public Chain Chain { get; } = chain;
        public IDisposable? Subscription;
        public volatile bool MovedOn;
        public volatile bool LocalInput;
        public volatile bool PaneClosed;
        private int _disposed;

        public void OnOutput(byte[] data)
        {
            if (!MovedOn && Array.IndexOf(data, (byte)'\n') >= 0)
                MovedOn = true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { Subscription?.Dispose(); } catch { }
            owner.Remove(this);
        }
    }

    /// <param name="delay">Test hook: the wait for the follow-up window.</param>
    public TeamsFollowUpService(
        ITeamsPaneHost host,
        Func<TeamsAskOptions> options,
        TeamsAskLog log,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _host = host;
        _options = options;
        _log = log;
        _delay = delay ?? ((d, ct) => Task.Delay(d, ct));
    }

    /// <summary>
    /// Sends a follow-up notification through the normal Teams dispatch path (the app resolves the
    /// context on the UI thread and enqueues it). Null = follow-ups are not sent.
    /// </summary>
    public Func<TerminalNotification, Task>? Send { get; set; }

    /// <summary>Panes being watched right now.</summary>
    public int ActiveWatches => _activeCount;

    /// <summary>
    /// A question id was issued for <paramref name="notification"/>: remember what was asked. For a
    /// follow-up notification this links the new question to its chain and logs <c>FOLLOWUP sent</c>.
    /// </summary>
    public void Remember(string questionId, TerminalNotification notification)
    {
        if (string.IsNullOrEmpty(questionId) || string.IsNullOrEmpty(notification.PaneId))
            return;
        Chain chain;
        bool isFollowUp;
        lock (_lock)
        {
            isFollowUp = _outgoing.Remove(notification.Id, out var pending);
            chain = pending ?? new Chain(notification, 0, null);
            Add(_chains, _chainOrder, questionId, chain);
        }
        if (isFollowUp)
            _log.Write($"FOLLOWUP sent q={Prefix(questionId)} after={Prefix(chain.After)} pane={notification.PaneId}");
    }

    /// <summary>
    /// For a follow-up notification about to be issued: the pane state when the original question
    /// was issued (answers to the follow-up are checked against it). Null for anything else.
    /// </summary>
    public TeamsPaneSnapshot? BaselineFor(string notificationId)
    {
        lock (_lock)
            return _outgoing.TryGetValue(notificationId, out var chain) ? chain.Baseline : null;
    }

    /// <summary>
    /// Starts watching the question's pane, before the answer is typed. Null when the question
    /// isn't one Shepherd Term remembers (test question, issued before a restart) or follow-ups are off.
    /// Dispose the result if typing fails; otherwise pass it to <see cref="Delivered"/>.
    /// </summary>
    public IDisposable? BeginWatch(TeamsQuestion question)
    {
        try
        {
            if (question.IsTest || _options().FollowUpWindow <= TimeSpan.Zero)
                return null;
            Watch watch;
            lock (_lock)
            {
                if (!_chains.Remove(question.Id, out var chain))
                    return null;
                watch = new Watch(this, question, chain);
                _active.Add(watch);
                _activeCount = _active.Count;
            }
            watch.Subscription = _host.WatchOutput(question.Pane, watch.OnOutput);
            if (watch.Subscription == null)
                watch.PaneClosed = true;
            return watch;
        }
        catch (Exception ex)
        {
            _log.Write($"ERROR follow-up watch pane={question.PaneId}: {TeamsNotificationService.DescribeError(ex)}");
            return null;
        }
    }

    /// <summary>
    /// The answer was typed: after the follow-up window, decide whether the agent moved on and send
    /// a "still waiting" card if not. Runs in the background; <paramref name="summary"/> (the typed
    /// text or key name) goes on the card only, never into the log.
    /// </summary>
    public void Delivered(IDisposable? handle, string summary)
    {
        if (handle is not Watch watch)
            return;
        var task = Task.Run(() => EvaluateAsync(watch, summary));
        lock (_lock)
        {
            _running.RemoveAll(t => t.IsCompleted);
            _running.Add(task);
        }
    }

    /// <summary>Test hook: completes when every follow-up decision in progress is done.</summary>
    public Task WhenIdle()
    {
        lock (_lock) return Task.WhenAll(_running.ToArray());
    }

    /// <summary>The user typed into the pane at the PC: they're handling it, no follow-up.</summary>
    public void OnLocalInput(string? paneId) => Mark(paneId, w => w.LocalInput = true);

    /// <summary>The pane closed: no follow-up.</summary>
    public void OnPaneClosed(string? paneId) => Mark(paneId, w => w.PaneClosed = true);

    private void Mark(string? paneId, Action<Watch> mark)
    {
        if (_activeCount == 0 || string.IsNullOrEmpty(paneId))
            return;
        lock (_lock)
        {
            foreach (var w in _active)
            {
                if (string.Equals(w.Question.PaneId, paneId, StringComparison.Ordinal))
                    mark(w);
            }
        }
    }

    private void Remove(Watch watch)
    {
        lock (_lock)
        {
            _active.Remove(watch);
            _activeCount = _active.Count;
        }
    }

    private async Task EvaluateAsync(Watch watch, string summary)
    {
        try
        {
            try
            {
                await _delay(_options().FollowUpWindow, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                watch.Dispose();
            }

            var info = watch.PaneClosed ? null : _host.FindPane(watch.Question.Pane);
            string? skip = info == null ? "pane closed"
                : watch.LocalInput ? "local input"
                : AgentFinished(watch.Question) ? "agent finished"
                : watch.MovedOn ? "moved on"
                : watch.Chain.Depth >= MaxFollowUps ? "cap"
                : Send == null ? "not configured"
                : null;
            if (skip != null)
            {
                _log.Write($"FOLLOWUP skipped reason={skip} q={Prefix(watch.Question.Id)} pane={watch.Question.PaneId}");
                return;
            }

            var notification = BuildFollowUp(watch.Chain.Root, watch.Question, info!, summary);
            lock (_lock)
                Add(_outgoing, _outgoingOrder, notification.Id, new Chain(watch.Chain.Root, watch.Chain.Depth + 1, watch.Question.Id, watch.Question.IssuedState));
            await Send!(notification).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Write($"ERROR follow-up pane={watch.Question.PaneId}: {TeamsNotificationService.DescribeError(ex)}");
        }
    }

    /// <summary>The pane went back to a shell prompt since the question was issued: nobody is waiting.</summary>
    private bool AgentFinished(TeamsQuestion question)
    {
        try { return TeamsPaneSnapshot.IsStale(question.IssuedState, _host.Snapshot(question.Pane)); }
        catch { return false; }
    }

    /// <summary>"&lt;pane&gt; is still waiting": the original question again, the same options/menu, and what was typed.</summary>
    public static TerminalNotification BuildFollowUp(TerminalNotification root, TeamsQuestion question, TeamsPaneInfo pane, string summary)
    {
        var paneTitle = !string.IsNullOrWhiteSpace(pane.PaneTitle) ? pane.PaneTitle!.Trim()
            : !string.IsNullOrWhiteSpace(question.PaneTitle) ? question.PaneTitle!.Trim()
            : "The agent";
        var answer = TeamsCardBuilder.Truncate(TeamsAnswerKeys.SanitizeTypedText(summary), SummaryLength);
        var note = $"Your answer '{answer}' was typed but the agent hasn't moved on.";
        return new TerminalNotification
        {
            WorkspaceId = question.WorkspaceId,
            SurfaceId = question.SurfaceId,
            PaneId = question.PaneId,
            Title = $"{paneTitle} is still waiting",
            Subtitle = root.Subtitle,
            Body = string.IsNullOrWhiteSpace(root.Body) ? note : root.Body.TrimEnd() + "\n\n" + note,
            Options = root.Options,
            Menu = root.Menu,
            Source = root.Source,
            // Always a question, whoever raised the original: the user is mid-conversation with it.
            Ask = true,
        };
    }

    private static void Add(Dictionary<string, Chain> map, Queue<string> order, string key, Chain chain)
    {
        map[key] = chain;
        order.Enqueue(key);
        while (order.Count > MaxTracked)
            map.Remove(order.Dequeue());
    }

    private static string Prefix(string? id) =>
        string.IsNullOrEmpty(id) ? "-" : id[..Math.Min(6, id.Length)] + "…";
}
