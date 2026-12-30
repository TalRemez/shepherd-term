using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// Two-way Teams ("ask &amp; answer cards"): issues question ids for outbound question cards and
/// delivers the answers a Power Automate flow saves as <c>&lt;questionId&gt;.json</c> into a
/// OneDrive-synced folder. Composes <see cref="TeamsQuestionStore"/>, <see cref="TeamsAnswerWatcher"/>
/// and <see cref="TeamsAnswerProcessor"/>. All paths are injectable; nothing here touches the real
/// profile unless the app passes those paths.
/// </summary>
public sealed class TeamsAskService : IDisposable
{
    private readonly Func<TeamsAskOptions> _options;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ITeamsPaneHost _host;
    private readonly object _lock = new();
    private TeamsAnswerWatcher? _watcher;

    public TeamsAskService(
        Func<TeamsAskOptions> options,
        ITeamsPaneHost host,
        string? statePath,
        string? logPath,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<TimeSpan, CancellationToken, Task>? followUpDelay = null)
    {
        _options = options;
        _host = host;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        Store = new TeamsQuestionStore(statePath, _utcNow);
        Log = new TeamsAskLog(logPath, _utcNow);
        FollowUps = new TeamsFollowUpService(host, options, Log, followUpDelay);
        Processor = new TeamsAnswerProcessor(Store, host, options, Log, _utcNow, delay) { FollowUps = FollowUps };
    }

    public TeamsQuestionStore Store { get; }
    /// <summary>The options right now (read per call).</summary>
    public TeamsAskOptions CurrentOptions => _options();
    public TeamsAskLog Log { get; }
    public TeamsAnswerProcessor Processor { get; }
    /// <summary>"Still waiting" cards after an answer didn't get the agent moving.</summary>
    public TeamsFollowUpService FollowUps { get; }

    /// <summary>A pane question was issued (any thread). Feeds the pane status colors ("needs you").</summary>
    public event Action<TeamsQuestion>? QuestionIssued;

    /// <summary>Folder being watched, or null when stopped.</summary>
    public string? WatchedFolder
    {
        get { lock (_lock) return _watcher?.Folder; }
    }

    public bool IsRunning => WatchedFolder != null;

    /// <summary>Test hooks for the watcher created by <see cref="Apply"/>.</summary>
    public TimeSpan StableFor { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan RescanInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Starts, restarts or stops watching according to the current options.</summary>
    public void Apply()
    {
        var options = _options();
        var folder = options.Enabled ? options.AnswersFolder : null;
        lock (_lock)
        {
            if (folder != null && _watcher != null && string.Equals(_watcher.Folder, folder, StringComparison.OrdinalIgnoreCase))
                return;

            if (_watcher != null)
            {
                _watcher.Dispose();
                _watcher = null;
                Log.Write("STOPPED");
            }

            if (folder == null)
                return;

            _watcher = CreateWatcher(folder);
            _watcher.Start();
            Log.Write("STARTED watching answers folder");
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    /// <summary>Creates (without starting) a watcher bound to this service; tests drive it with ScanOnceAsync.</summary>
    public TeamsAnswerWatcher CreateWatcher(string folder) =>
        new(folder, HandleFileAsync, _utcNow, Log)
        {
            StableFor = StableFor,
            RescanInterval = RescanInterval,
        };

    /// <summary>
    /// A new question for <paramref name="pane"/>, or null when answers can't come back (Teams off,
    /// no answers folder) or the notification isn't tied to a pane. Records the pane's state
    /// (<paramref name="issuedState"/>, else a fresh snapshot) so an answer arriving after the agent
    /// exited is not typed into the shell.
    /// </summary>
    public TeamsQuestion? IssueQuestion(
        TeamsPaneRef? pane, string? workspaceName, string? paneTitle,
        TeamsPaneSnapshot? issuedState = null, int? menuCount = null, string? kind = null)
    {
        var options = _options();
        if (pane == null || string.IsNullOrEmpty(pane.PaneId) || !options.Enabled || options.AnswersFolder == null)
        {
            var reason = !options.Enabled ? "answers from Teams off"
                : options.AnswersFolder == null ? "no answers folder"
                : "no pane";
            Log.Write($"NOT ISSUED ({reason}) pane={(string.IsNullOrEmpty(pane?.PaneId) ? "-" : pane.PaneId)}");
            return null;
        }
        issuedState ??= Snapshot(pane);
        var question = Store.Issue(pane, workspaceName, paneTitle, options.QuestionLifetime, issuedState: issuedState, menuCount: menuCount, kind: kind);
        Log.Write($"ISSUED{(kind != null ? " " + kind : "")} q={question.Id[..6]}… pane={pane.PaneId}");
        // An update doesn't wait on the user, so it must not mark the pane as needing attention.
        if (kind != TeamsQuestionKind.Update)
        {
            try { QuestionIssued?.Invoke(question); }
            catch (Exception ex) { Log.Write($"ERROR question issued handler pane={pane.PaneId}: {TeamsNotificationService.DescribeError(ex)}"); }
        }
        return question;
    }

    /// <summary>
    /// A "Message an agent" card offering <paramref name="choices"/> (pane-less: the answer names
    /// the pane through a token), or null when answers can't come back.
    /// </summary>
    public TeamsQuestion? IssueMessageCard(IReadOnlyList<TeamsPaneChoice> choices)
    {
        var options = _options();
        if (!options.Enabled || options.AnswersFolder == null || choices.Count == 0)
            return null;
        var question = Store.Issue(null, null, "Message an agent", options.QuestionLifetime, kind: TeamsQuestionKind.Message, choices: choices);
        Log.Write($"ISSUED message q={question.Id[..6]}… panes={choices.Count}");
        return question;
    }

    /// <summary>
    /// The question provider for Teams dispatch: issues a question for a pane notification and
    /// remembers what was asked (for "still waiting" follow-ups). Null for pane-less notifications.
    /// </summary>
    public string? IssueQuestionFor(TerminalNotification notification, TeamsNotificationContext context)
    {
        if (string.IsNullOrEmpty(notification.PaneId))
            return null;
        if (notification.IsUpdate)
        {
            // Nobody waits on an update: not remembered, so no "still waiting" follow-ups.
            return IssueQuestion(
                new TeamsPaneRef(notification.WorkspaceId, notification.SurfaceId, notification.PaneId),
                context.WorkspaceName, context.PaneTitle, kind: TeamsQuestionKind.Update)?.Id;
        }
        // A follow-up keeps the original question's baseline: if the agent exited since then, an
        // answer to the follow-up must not reach the shell either.
        var question = IssueQuestion(
            new TeamsPaneRef(notification.WorkspaceId, notification.SurfaceId, notification.PaneId),
            context.WorkspaceName,
            context.PaneTitle,
            FollowUps.BaselineFor(notification.Id),
            TeamsCardBuilder.MenuCount(notification));
        if (question != null)
            FollowUps.Remember(question.Id, notification);
        return question?.Id;
    }

    /// <summary>The pane's state now (null if unknown). Never throws.</summary>
    public TeamsPaneSnapshot? Snapshot(TeamsPaneRef pane)
    {
        try { return _host.Snapshot(pane); }
        catch (Exception ex)
        {
            Log.Write($"ERROR pane snapshot pane={pane.PaneId}: {TeamsNotificationService.DescribeError(ex)}");
            return null;
        }
    }

    /// <summary>A pane-less question for Settings → "Test round trip" (answering it types nothing).</summary>
    public TeamsQuestion IssueTestQuestion()
    {
        var question = Store.Issue(null, "Settings", "Test round trip", _options().QuestionLifetime, isTest: true);
        Log.Write($"ISSUED test q={question.Id[..6]}…");
        return question;
    }

    public async Task<TeamsAnswerFileResult> HandleFileAsync(TeamsAnswerFile file)
    {
        var decision = await Processor.HandleAsync(file).ConfigureAwait(false);
        return new TeamsAnswerFileResult(decision.IsRejected, decision.Reason);
    }

    public void Dispose() => Stop();
}
