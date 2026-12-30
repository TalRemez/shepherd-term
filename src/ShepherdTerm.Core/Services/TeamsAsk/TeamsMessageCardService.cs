namespace ShepherdTerm.Core.Services;

/// <summary>
/// Keeps one "Message an agent" card in the Teams chat: a dropdown of open panes (values are
/// opaque per-card tokens, never pane ids), a text box and Send. The flow takes one response per
/// card, so a fresh card is posted right after the live one was used (answered, or a submission
/// was rejected). It is also replaced when it expired, or when the set of open panes changed, but
/// then at most once per <see cref="RefreshInterval"/>. A replaced card is marked superseded and
/// still works while it is outstanding and the chosen pane exists.
/// <para>
/// Security is the question model's: the card's question id is the capability (answers go
/// through <see cref="TeamsAnswerProcessor"/>: responder check, at most once, expiry), and the
/// chosen token must be one this card offered and map to a pane that still exists.
/// </para>
/// The live card id is persisted (<c>teams-ask-state.json</c>), so a restart doesn't post a second
/// card. Never throws.
/// </summary>
public sealed class TeamsMessageCardService
{
    /// <summary>The pane list changed: replace the card at most this often.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);
    /// <summary>After a failed post, wait this long before trying again.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);
    /// <summary>Panes offered on one card (the dropdown gets unwieldy beyond that).</summary>
    public const int MaxPanes = 50;
    public const int TokenLength = 10;

    private readonly TeamsAskService _ask;
    private readonly Func<bool> _canPost;
    private readonly Func<IReadOnlyList<TeamsPaneEntry>> _listPanes;
    private readonly Func<string?> _recipient;
    private readonly Func<string, Task<TeamsSendResult>> _post;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private readonly List<Task> _running = [];
    private string? _usedId;
    private DateTimeOffset? _lastFailure;

    /// <param name="canPost">Teams forwarding is on and a webhook URL resolves (checked only when a card is due).</param>
    /// <param name="listPanes">Open panes in display order (any thread).</param>
    /// <param name="recipient">The user's UPN for the payload.</param>
    /// <param name="post">Posts a payload to the flow (no focus rules or rate limit).</param>
    public TeamsMessageCardService(
        TeamsAskService ask,
        Func<bool> canPost,
        Func<IReadOnlyList<TeamsPaneEntry>> listPanes,
        Func<string?> recipient,
        Func<string, Task<TeamsSendResult>> post,
        Func<DateTimeOffset>? utcNow = null)
    {
        _ask = ask;
        _canPost = canPost;
        _listPanes = listPanes;
        _recipient = recipient;
        _post = post;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        ask.Processor.Handled += OnAnswerHandled;
    }

    /// <summary>The live card's question id (null if none was posted yet).</summary>
    public string? LiveCardId => _ask.Store.MessageCard.Id;

    /// <summary>
    /// Posts a card if one is due (none yet, used, expired, or the pane set changed and the last
    /// card is older than <see cref="RefreshInterval"/>). Returns the new card's id, or null if
    /// nothing was posted. Cheap when nothing is due; safe to call every few seconds.
    /// </summary>
    public async Task<string?> TickAsync(string trigger = "tick")
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
            return null; // another tick is posting; it sees the same state
        try
        {
            var options = _ask.CurrentOptions;
            if (!options.Enabled || !options.MessageCard || options.AnswersFolder == null)
                return null;

            var now = _utcNow();
            var panes = Distinct(_listPanes()).Take(MaxPanes).ToList();
            if (panes.Count == 0)
                return null; // nothing to offer; the next tick posts once a pane is open

            var (liveId, postedAt) = _ask.Store.MessageCard;
            var live = _ask.Store.Find(liveId);
            string? reason;
            lock (_lock)
            {
                reason = live == null ? "none"
                    : live.AnsweredAt != null || string.Equals(_usedId, live.Id, StringComparison.OrdinalIgnoreCase) ? "used"
                    : now >= live.ExpiresAt ? "expired"
                    : !SamePanes(live, panes) && (postedAt == null || now - postedAt.Value >= RefreshInterval) ? "panes changed"
                    : null;
                if (reason == null)
                    return null;
                if (_lastFailure is { } failed && now - failed < RetryInterval)
                    return null;
            }

            if (!_canPost())
                return null;

            var choices = panes.Select(p => new TeamsPaneChoice
            {
                Token = NewToken(),
                WorkspaceId = p.Pane.WorkspaceId,
                SurfaceId = p.Pane.SurfaceId,
                PaneId = p.Pane.PaneId,
                Label = TeamsCardBuilder.PaneChoiceLabel(p.WorkspaceName, p.PaneTitle),
            }).ToList();
            var card = _ask.IssueMessageCard(choices);
            if (card == null)
                return null;

            var json = TeamsCardBuilder.BuildMessageCardJson(card.Id, card.Choices ?? choices, now.UtcDateTime, _recipient());
            var sent = await _post(json).ConfigureAwait(false);
            if (!sent.Success)
            {
                lock (_lock) _lastFailure = now;
                _ask.Log.Write($"MESSAGECARD failed q={Prefix(card.Id)} reason={reason} status={sent.StatusCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}");
                return null;
            }

            lock (_lock) _lastFailure = null;
            _ask.Store.SetMessageCard(card.Id, now);
            _ask.Log.Write($"MESSAGECARD posted q={Prefix(card.Id)} reason={reason} trigger={trigger} panes={choices.Count}" +
                (live != null && reason != "used" ? $" supersedes={Prefix(live.Id)}" : ""));
            return card.Id;
        }
        catch (Exception ex)
        {
            _ask.Log.Write($"ERROR message card: {TeamsNotificationService.DescribeError(ex)}");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Test hook: completes when the refresh started by an answer is done.</summary>
    public Task WhenIdle()
    {
        lock (_lock) return Task.WhenAll(_running.ToArray());
    }

    /// <summary>
    /// Any submission of the live card (delivered or rejected) used it up in Teams: post a fresh one
    /// now. Answers to older (superseded) cards don't touch the live one.
    /// </summary>
    private void OnAnswerHandled(TeamsAnswerDecision decision)
    {
        if (decision.Question is not { IsMessageCard: true } q)
            return;
        if (!string.Equals(q.Id, _ask.Store.MessageCard.Id, StringComparison.OrdinalIgnoreCase))
            return;
        lock (_lock)
        {
            _usedId = q.Id;
            _lastFailure = null;
            _running.RemoveAll(t => t.IsCompleted);
            _running.Add(Task.Run(() => TickAsync("answered")));
        }
    }

    /// <summary>The live card offers exactly the open panes (by id; titles may change freely).</summary>
    private static bool SamePanes(TeamsQuestion card, IReadOnlyList<TeamsPaneEntry> panes)
    {
        var offered = (card.Choices ?? []).Select(c => c.PaneId).ToHashSet(StringComparer.Ordinal);
        return offered.SetEquals(panes.Select(p => p.Pane.PaneId));
    }

    private static IEnumerable<TeamsPaneEntry> Distinct(IReadOnlyList<TeamsPaneEntry>? panes)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in panes ?? [])
        {
            if (!string.IsNullOrEmpty(p.Pane.PaneId) && seen.Add(p.Pane.PaneId))
                yield return p;
        }
    }

    /// <summary>A random dropdown value (50 bits): meaningless outside its card.</summary>
    private static string NewToken() => TeamsQuestionStore.NewId()[..TokenLength];

    private static string Prefix(string? id) =>
        string.IsNullOrEmpty(id) ? "-" : id[..Math.Min(6, id.Length)] + "…";
}
