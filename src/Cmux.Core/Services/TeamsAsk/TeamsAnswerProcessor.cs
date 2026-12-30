using System.Globalization;
using System.Text;
using Cmux.Core.Models;

namespace Cmux.Core.Services;

/// <summary>Display names of a live pane.</summary>
public sealed record TeamsPaneInfo(string? WorkspaceName, string? PaneTitle);

/// <summary>The app side: finds live panes and types into them. Implementations must be thread-safe.</summary>
public interface ITeamsPaneHost
{
    /// <summary>The pane's names if it still exists, else null.</summary>
    TeamsPaneInfo? FindPane(TeamsPaneRef pane);

    /// <summary>Writes input bytes to the pane's session (as if typed). False if the pane is gone.</summary>
    bool Write(TeamsPaneRef pane, byte[] data);

    /// <summary>
    /// Calls <paramref name="onOutput"/> with the pane's raw output until the result is disposed
    /// (null if the pane is gone or can't be watched). The callback runs on the session's read
    /// thread, outside the buffer lock: keep it cheap.
    /// </summary>
    IDisposable? WatchOutput(TeamsPaneRef pane, Action<byte[]> onOutput) => null;

    /// <summary>
    /// The pane's state now (prompts drawn, whether the shell runs a child process), or null if the
    /// pane is gone or its state is unknown. Used to tell that the agent has exited.
    /// </summary>
    TeamsPaneSnapshot? Snapshot(TeamsPaneRef pane) => null;
}

public sealed record TeamsAnswerDecision(bool Delivered, string Reason, TeamsQuestion? Question = null, string? Action = null)
{
    public bool IsRejected => !Delivered;
}

/// <summary>Raised after an answer was delivered (or a round-trip test question was answered).</summary>
public sealed record TeamsAnsweredEvent(TeamsQuestion Question, string Action, string PaneLabel, TimeSpan Elapsed);

/// <summary>
/// Validates one answer file and types it into the pane. The question id is the capability: an
/// answer is acted on only if its id is well formed, matches the file name, belongs to an
/// outstanding question this cmux issued, has not been answered yet (at most once), has not
/// expired, comes from "my account" (soft check), and the pane still exists. Text is only ever
/// typed (control characters stripped, Enter separate); keys only come from the whitelist.
/// An answer that arrives after the pane went back to a shell prompt (the agent exited) is
/// claimed but not typed: the shell would run it as a command. Never throws.
/// </summary>
public sealed class TeamsAnswerProcessor
{
    private readonly TeamsQuestionStore _store;
    private readonly ITeamsPaneHost _host;
    private readonly Func<TeamsAskOptions> _options;
    private readonly TeamsAskLog _log;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _statusLock = new();
    private string _lastStatus = "No answers yet";

    public TeamsAnswerProcessor(
        TeamsQuestionStore store,
        ITeamsPaneHost host,
        Func<TeamsAskOptions> options,
        TeamsAskLog log,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _store = store;
        _host = host;
        _options = options;
        _log = log;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? ((d, ct) => Task.Delay(d, ct));
    }

    /// <summary>"Last answer: ✅ Backend • Agent pane at 14:03" / "Last answer: rejected (expired) at 14:05".</summary>
    public string LastStatus
    {
        get { lock (_statusLock) return _lastStatus; }
    }

    public event Action<string>? StatusChanged;

    /// <summary>Raised (on a background thread) after a delivery.</summary>
    public event Action<TeamsAnsweredEvent>? Answered;

    /// <summary>Watches a pane after delivery and sends a "still waiting" card if it doesn't move on.</summary>
    public TeamsFollowUpService? FollowUps { get; set; }

    /// <summary>
    /// Sends a plain notify card to the user (the "had already finished" notice). Must not be
    /// rate limited and should return quickly. Null = no notice.
    /// </summary>
    public Func<TerminalNotification, Task>? NotifyUser { get; set; }

    /// <summary>Handles one answer file.</summary>
    public async Task<TeamsAnswerDecision> HandleAsync(TeamsAnswerFile file, CancellationToken cancellationToken = default)
    {
        TeamsAnswerDecision decision;
        string? responderCheck = null;
        try
        {
            (decision, responderCheck) = await DecideAndActAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            decision = new(false, $"internal error ({ex.GetType().Name})");
        }

        Log(decision, file.Path, responderCheck);
        UpdateStatus(decision);
        return decision;
    }

    private async Task<(TeamsAnswerDecision, string?)> DecideAndActAsync(TeamsAnswerFile file, CancellationToken ct)
    {
        var options = _options();
        if (!TeamsAnswerParser.TryParse(file.Content, out var answer, out var parseError))
            return (Reject(parseError), null);

        if (!TeamsQuestionStore.IsWellFormedId(answer.QuestionId))
            return (Reject("malformed questionId"), null);

        // The flow names the file after the question; a mismatch means someone else wrote it.
        var stem = Path.GetFileNameWithoutExtension(file.Path);
        if (!string.Equals(stem, answer.QuestionId, StringComparison.OrdinalIgnoreCase))
            return (Reject("file name does not match questionId"), null);

        var question = _store.Find(answer.QuestionId);
        if (question == null)
            return (Reject("unknown question"), null);
        if (question.AnsweredAt != null)
            return (Reject("already answered", question), null);
        if (_utcNow() >= question.ExpiresAt)
            return (Reject("expired", question), null);

        // Soft check: only when both the responder and "my account" are known.
        var myAccount = options.MyAccount ?? _store.LearnedAccount;
        string responderCheck;
        if (answer.ResponderUpn == null)
            responderCheck = "unknown";
        else if (myAccount == null)
            responderCheck = "learned";
        else if (string.Equals(answer.ResponderUpn, myAccount, StringComparison.OrdinalIgnoreCase))
            responderCheck = "match";
        else
            return (Reject("responder is not my account", question), "mismatch");

        var action = TeamsAnswerKeys.ParseAction(answer.Action);
        if (action.Kind == TeamsAnswerActionKind.Invalid)
            return (Reject("invalid action", question), responderCheck);

        var text = "";
        if (action.Kind == TeamsAnswerActionKind.Text && !question.IsTest)
        {
            // An --options button types its label; Send types the text input.
            var raw = action.OptionText ?? answer.Text;
            if ((raw?.Length ?? 0) > options.MaxAnswerLength)
                return (Reject($"answer too long ({raw!.Length} > {options.MaxAnswerLength})", question), responderCheck);
            // Empty after sanitizing = Send with an empty box: press Enter alone, so the user can
            // submit whatever is already typed at the prompt (or accept a default).
            text = TeamsAnswerKeys.SanitizeTypedText(raw);
        }

        TeamsPaneInfo? info = null;
        if (!question.IsTest)
        {
            info = _host.FindPane(question.Pane);
            if (info == null)
                return (Reject("pane no longer exists", question), responderCheck);
        }

        // Claim before acting: an answer is delivered at most once, even if two files race.
        var claimError = _store.TryClaim(question.Id);
        if (claimError != null)
            return (Reject(claimError, question), responderCheck);
        if (responderCheck == "learned")
            _store.LearnAccount(answer.ResponderUpn);

        var described = action.Describe();
        if (!question.IsTest)
        {
            // A menu answer is the digit alone: the Enter would answer whatever the agent asks next.
            var digitOnly = IsMenuDigit(question, action, text);
            if (digitOnly)
                text = text.Trim();
            // What the cards quote back: the typed text, else the key name.
            var summary = action.Kind == TeamsAnswerActionKind.Key ? action.KeyName
                : text.Length > 0 ? text : "Enter";

            // Checked after the claim (the answer is used up either way), right before typing.
            if (TeamsPaneSnapshot.IsStale(question.IssuedState, Snapshot(question.Pane)))
            {
                await NotifyFinishedAsync(question, info!, summary).ConfigureAwait(false);
                return (Reject("agent finished", question, described), responderCheck);
            }

            // Watch before typing, so no output produced in response to the answer is missed.
            var watch = FollowUps?.BeginWatch(question);
            if (!await TypeAsync(question, action, text, digitOnly, options, ct).ConfigureAwait(false))
            {
                watch?.Dispose();
                return (Reject("write failed (pane gone)", question, described), responderCheck);
            }
            FollowUps?.Delivered(watch, summary);
        }

        var label = question.IsTest ? "round-trip test" : PaneLabel(info?.WorkspaceName ?? question.WorkspaceName, info?.PaneTitle ?? question.PaneTitle);
        var evt = new TeamsAnsweredEvent(question, described, label, _utcNow() - question.CreatedAt);
        try { Answered?.Invoke(evt); } catch { }
        return (new TeamsAnswerDecision(true, question.IsTest ? "round-trip test answered" : "delivered", question, described), responderCheck);
    }

    /// <summary>
    /// A <c>--menu</c> question answered with exactly one digit 1..n (after trimming). Menus of more
    /// than 9 items keep Enter (a "1" could be the start of "10").
    /// </summary>
    public static bool IsMenuDigit(TeamsQuestion question, TeamsAnswerAction action, string text)
    {
        if (question.MenuCount is not (> 0 and <= 9) || action.Kind != TeamsAnswerActionKind.Text)
            return false;
        var t = text.Trim();
        return t.Length == 1 && t[0] >= '1' && t[0] <= '0' + question.MenuCount.Value;
    }

    /// <summary>The pane's state now; null when unknown. Never throws.</summary>
    private TeamsPaneSnapshot? Snapshot(TeamsPaneRef pane)
    {
        try { return _host.Snapshot(pane); }
        catch (Exception ex)
        {
            _log.Write($"ERROR pane snapshot pane={pane.PaneId}: {TeamsNotificationService.DescribeError(ex)}");
            return null;
        }
    }

    /// <summary>Sends the "had already finished" notice (card only: the answer is never logged).</summary>
    private async Task NotifyFinishedAsync(TeamsQuestion question, TeamsPaneInfo info, string summary)
    {
        var notify = NotifyUser;
        if (notify == null)
            return;
        try
        {
            await notify(BuildFinishedNotice(question, info, summary)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Write($"ERROR finished notice pane={question.PaneId}: {TeamsNotificationService.DescribeError(ex)}");
        }
    }

    /// <summary>"&lt;pane&gt; had already finished; your answer '…' was not typed."</summary>
    public static TerminalNotification BuildFinishedNotice(TeamsQuestion question, TeamsPaneInfo pane, string summary)
    {
        var paneTitle = !string.IsNullOrWhiteSpace(pane.PaneTitle) ? pane.PaneTitle!.Trim()
            : !string.IsNullOrWhiteSpace(question.PaneTitle) ? question.PaneTitle!.Trim()
            : "The agent";
        var answer = TeamsCardBuilder.Truncate(TeamsAnswerKeys.SanitizeTypedText(summary), TeamsFollowUpService.SummaryLength);
        return new TerminalNotification
        {
            WorkspaceId = question.WorkspaceId,
            SurfaceId = question.SurfaceId,
            PaneId = question.PaneId,
            Title = $"{paneTitle} had already finished",
            Body = $"{paneTitle} had already finished; your answer '{answer}' was not typed.",
            Source = NotificationSource.Cli,
        };
    }

    /// <summary>
    /// Types the answer: a whitelisted key, a menu digit alone, or text then a separate Enter
    /// (empty text = Enter alone).
    /// </summary>
    private async Task<bool> TypeAsync(TeamsQuestion question, TeamsAnswerAction action, string text, bool digitOnly, TeamsAskOptions options, CancellationToken ct)
    {
        if (action.Kind == TeamsAnswerActionKind.Key)
            return _host.Write(question.Pane, TeamsAnswerKeys.KeyBytes(action.KeyName));
        if (digitOnly)
            return _host.Write(question.Pane, Encoding.UTF8.GetBytes(text));
        if (text.Length > 0)
        {
            if (!_host.Write(question.Pane, Encoding.UTF8.GetBytes(text)))
                return false;
            // Separate Enter: TUIs (Claude Code, Codex) treat text+CR in one chunk as a paste.
            await _delay(options.EnterDelay, ct).ConfigureAwait(false);
        }
        return _host.Write(question.Pane, TeamsAnswerKeys.KeyBytes("enter"));
    }

    /// <summary>"Backend • Agent pane" (or whichever part is known).</summary>
    public static string PaneLabel(string? workspaceName, string? paneTitle)
    {
        var parts = new[] { workspaceName, paneTitle }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()).ToList();
        return parts.Count == 0 ? "pane" : string.Join(" • ", parts);
    }

    private static TeamsAnswerDecision Reject(string reason, TeamsQuestion? question = null, string? action = null) =>
        new(false, reason, question, action);

    private void Log(TeamsAnswerDecision d, string? source, string? responderCheck)
    {
        var sb = new StringBuilder();
        sb.Append(d.Delivered ? "DELIVERED" : "REJECTED").Append(" reason=\"").Append(d.Reason).Append('"');
        // A short prefix is enough to correlate with the flow's run history; never the full capability.
        if (d.Question != null) sb.Append(" q=").Append(d.Question.Id[..Math.Min(6, d.Question.Id.Length)]).Append('…');
        if (d.Question is { IsTest: false } q) sb.Append(" pane=").Append(q.PaneId);
        if (d.Action != null) sb.Append(" action=").Append(d.Action);
        if (responderCheck != null) sb.Append(" responder=").Append(responderCheck);
        // The file name is the question id (the capability), so only its prefix is logged too.
        if (!string.IsNullOrEmpty(source)) sb.Append(" file=").Append(Short(Path.GetFileName(source), 6)).Append('…');
        _log.Write(sb.ToString());
    }

    private void UpdateStatus(TeamsAnswerDecision d)
    {
        var time = _utcNow().ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        var status = d.Delivered
            ? d.Question is { IsTest: true }
                ? $"Last answer: ✅ round-trip test at {time}"
                : $"Last answer: ✅ {PaneLabel(d.Question?.WorkspaceName, d.Question?.PaneTitle)} at {time}"
            : $"Last answer: rejected ({d.Reason}) at {time}";
        lock (_statusLock) _lastStatus = status;
        try { StatusChanged?.Invoke(status); } catch { }
    }

    private static string Short(string s, int max) => s.Length <= max ? s : s[..max];
}
