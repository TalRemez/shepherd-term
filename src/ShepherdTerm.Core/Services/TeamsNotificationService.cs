using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services;

/// <summary>Snapshot of the Teams forwarding options (built from <see cref="ShepherdSettings"/>).</summary>
public sealed record TeamsNotificationOptions
{
    public bool Enabled { get; init; }
    public string? WebhookUrl { get; init; }
    public bool OnlyWhenInactive { get; init; } = true;
    public bool OnlyAgentNotifications { get; init; }
    public int MinIntervalSeconds { get; init; } = 10;
    public bool IncludeWorkingDirectory { get; init; } = true;
    /// <summary>Pane notifications become answerable question cards (<c>sterm ask</c> always does).</summary>
    public bool TwoWay { get; init; } = true;
    /// <summary>The user's Teams UPN, sent as <c>recipient</c> so the flow knows whom to message.</summary>
    public string? Recipient { get; init; }
    /// <summary>A question deferred because Shepherd Term was focused is sent once the user is idle this long.</summary>
    public int QuestionIdleSeconds { get; init; } = 60;
    /// <summary>Deferred (unsent) questions are dropped after this long, like any question.</summary>
    public TimeSpan QuestionLifetime { get; init; } = TimeSpan.FromHours(24);
    /// <summary>"Away from Shepherd Term": Shepherd Term counts as inactive, so nothing is dropped or deferred for focus.</summary>
    public bool Away { get; init; }

    /// <summary>
    /// Builds options from settings. The webhook URL is only fetched (decrypted) when enabled.
    /// </summary>
    public static TeamsNotificationOptions FromSettings(ShepherdSettings settings, Func<string?> webhookUrlProvider, Func<string?>? recipientProvider = null) => new()
    {
        Enabled = settings.TeamsNotificationsEnabled,
        WebhookUrl = settings.TeamsNotificationsEnabled ? webhookUrlProvider() : null,
        OnlyWhenInactive = settings.TeamsOnlyWhenInactive,
        OnlyAgentNotifications = settings.TeamsOnlyAgentNotifications,
        MinIntervalSeconds = Math.Clamp(settings.TeamsMinIntervalSeconds, 0, 86_400),
        IncludeWorkingDirectory = settings.TeamsIncludeWorkingDirectory,
        TwoWay = settings.TeamsTwoWayReplies,
        Recipient = settings.TeamsNotificationsEnabled ? recipientProvider?.Invoke() : null,
        QuestionIdleSeconds = Math.Clamp(settings.TeamsQuestionIdleSeconds, 5, 86_400),
        QuestionLifetime = TeamsAskOptions.LifetimeFromHours(settings.TeamsQuestionLifetimeHours),
        Away = settings.TeamsAway,
    };
}

/// <summary>UI-side context for a notification, resolved by the app at dispatch time.</summary>
public sealed record TeamsNotificationContext
{
    public string? WorkspaceName { get; init; }
    public string? PaneTitle { get; init; }
    public string? WorkingDirectory { get; init; }
    /// <summary>True when a Shepherd Term window is focused/active.</summary>
    public bool IsAppActive { get; init; }
    /// <summary>True when the notification comes from a detected coding agent.</summary>
    public bool IsAgent { get; init; }
}

public enum TeamsDispatchOutcome
{
    Disabled,
    SkippedAppActive,
    /// <summary>A question raised while Shepherd Term was focused: queued until focus is lost or the user is idle.</summary>
    Deferred,
    SkippedNotAgent,
    NoWebhookUrl,
    InvalidWebhookUrl,
    Suppressed,
    Sent,
    Failed,
}

public sealed record TeamsSendResult(bool Success, int? StatusCode, string Message, int Attempts);

/// <param name="QuestionId">Set when the message was sent as a question card.</param>
public sealed record TeamsDispatchResult(TeamsDispatchOutcome Outcome, TeamsSendResult? Send = null, string? QuestionId = null)
{
    public bool IsQuestion => QuestionId != null;
    /// <summary>Sent (or skipped) as an update card (<see cref="TerminalNotification.IsUpdate"/>).</summary>
    public bool IsUpdate { get; init; }
    /// <summary>Set when dispatch threw ("ExceptionType: message", redacted); Outcome is then Failed.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// Forwards Shepherd Term notifications to a Microsoft Teams Workflows webhook as Adaptive Cards.
/// Async, rate limited per pane (bursts are collapsed and counted), retries 429/5xx with
/// backoff (honoring Retry-After), never throws into callers and never logs the webhook URL.
/// </summary>
public sealed partial class TeamsNotificationService
{
    /// <summary>Secret-store key for the webhook URL (DPAPI-encrypted, not in settings.json).</summary>
    public const string WebhookSecretName = "teams.webhookUrl";

    public const int MaxRetries = 3;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);

    private static readonly HttpClient SharedClient = new() { Timeout = RequestTimeout };

    private static readonly string[] AgentKeywords =
        ["claude", "codex", "aider", "copilot", "cursor", "cline", "windsurf", "gemini", "opencode"];

    private readonly Func<TeamsNotificationOptions> _optionsProvider;
    private readonly HttpClient _client;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<TimeSpan> _idleTime;
    private readonly object _lock = new();
    private readonly Dictionary<string, PaneRateState> _rateState = [];
    private string _lastStatus = "No messages sent yet";

    // Questions raised while Shepherd Term was focused, per pane in raise order. OnLocalInput runs on every
    // keystroke, so the empty case is a single volatile read.
    private readonly Dictionary<string, List<PendingQuestion>> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private volatile int _pendingCount;
    private long _pendingSeq;
    private bool? _appFocused;

    private sealed record PendingQuestion(
        long Seq, string QuestionId, TerminalNotification Notification, TeamsNotificationContext Context, DateTimeOffset QueuedAt)
    {
        public string PaneId => Notification.PaneId ?? "";
    }

    private sealed class PaneRateState
    {
        public DateTimeOffset LastSent;
        public int Suppressed;
    }

    /// <param name="optionsProvider">Returns the current options (called per notification).</param>
    /// <param name="handler">Test hook: custom HTTP handler. Production uses a single static HttpClient.</param>
    /// <param name="utcNow">Test hook: clock.</param>
    /// <param name="delay">Test hook: backoff delay.</param>
    /// <param name="idleTime">Test hook: time since the user's last keyboard/mouse input (default: system-wide).</param>
    public TeamsNotificationService(
        Func<TeamsNotificationOptions> optionsProvider,
        HttpMessageHandler? handler = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<TimeSpan>? idleTime = null)
    {
        _optionsProvider = optionsProvider;
        _client = handler == null ? SharedClient : new HttpClient(handler, disposeHandler: false) { Timeout = RequestTimeout };
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? ((d, ct) => Task.Delay(d, ct));
        _idleTime = idleTime ?? UserIdle.GetIdleTime;
    }

    /// <summary>Decision log for deferred questions (QUEUED / SENT / CANCELLED); ids appear as 6-char prefixes only.</summary>
    public TeamsAskLog? Log { get; set; }

    /// <summary>
    /// Does the pane still exist? Checked before a deferred question is sent (null = assume yes).
    /// Only called from the flush path (may hop to the UI thread).
    /// </summary>
    public Func<TeamsPaneRef, bool>? PaneExists { get; set; }

    /// <summary>Questions waiting because Shepherd Term was focused.</summary>
    public int PendingCount => _pendingCount;

    /// <summary>Raised (on any thread) when <see cref="PendingCount"/> changes.</summary>
    public event Action<int>? PendingChanged;

    /// <summary>Human-readable last result ("Last send: OK at 14:02" / "Last error: 403 ..."). Never contains the URL.</summary>
    public string LastStatus
    {
        get { lock (_lock) return _lastStatus; }
    }

    /// <summary>Raised (on a background thread) whenever <see cref="LastStatus"/> changes.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>
    /// Issues a question id for a notification that should become a question card, or returns null
    /// (then it is sent as a plain notification). Called only after the filters pass.
    /// </summary>
    public Func<TerminalNotification, TeamsNotificationContext, string?>? QuestionProvider { get; set; }

    /// <summary>
    /// Heuristic: does the notification text mention a known coding agent?
    /// (Used in addition to process-based agent detection.)
    /// </summary>
    public static bool LooksLikeAgentNotification(TerminalNotification notification)
    {
        var text = $"{notification.Title} {notification.Subtitle}";
        foreach (var keyword in AgentKeywords)
        {
            if (Regex.IsMatch(text, $@"\b{keyword}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Should this notification be sent as a question? <c>sterm ask</c> always; otherwise any
    /// notification tied to a pane while two-way replies are on.
    /// </summary>
    public static bool WantsQuestion(TerminalNotification notification, TeamsNotificationOptions options) =>
        notification.Ask || (options.TwoWay && !string.IsNullOrEmpty(notification.PaneId));

    /// <summary>Validates the webhook URL: absolute https with a host.</summary>
    public static bool ValidateWebhookUrl(string? url, out string error)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            error = "Webhook URL is not configured";
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            error = "Webhook URL is not a valid absolute URL";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Webhook URL must use https://";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Fire-and-forget dispatch. Safe to call from any thread; never throws.
    /// </summary>
    public void Enqueue(TerminalNotification notification, TeamsNotificationContext context)
    {
        _ = Task.Run(async () =>
        {
            try { await DispatchAsync(notification, context).ConfigureAwait(false); }
            catch (Exception ex) { Log?.Write($"ERROR dispatch pane={LogPane(notification.PaneId)}: {DescribeError(ex)}"); }
        });
    }

    /// <summary>
    /// Applies filters, then sends a question card (never rate limited: each question is its own
    /// card and flow run) or a rate-limited notification. Never throws.
    /// </summary>
    public async Task<TeamsDispatchResult> DispatchAsync(
        TerminalNotification notification,
        TeamsNotificationContext context,
        CancellationToken cancellationToken = default)
    {
        var result = await DispatchCoreAsync(notification, context, cancellationToken).ConfigureAwait(false);
        LogDispatch(notification, result);
        return result;
    }

    /// <summary>
    /// One DISPATCH line per notification that reaches Teams forwarding, so a notification that
    /// never turns into a card is never silent. No titles, bodies, full ids or URLs.
    /// </summary>
    private void LogDispatch(TerminalNotification notification, TeamsDispatchResult result)
    {
        if (result.Outcome == TeamsDispatchOutcome.Disabled || Log == null)
            return;
        try
        {
            var outcome = result.Error != null ? "Error" : result.Outcome.ToString();
            var kind = result.IsUpdate ? "update" : result.IsQuestion ? "question" : "notify";
            var line = $"DISPATCH outcome={outcome} kind={kind} pane={LogPane(notification.PaneId)} src={notification.Source}";
            if (result.QuestionId != null)
                line += $" q={result.QuestionId[..Math.Min(6, result.QuestionId.Length)]}…";
            if (result.Send?.StatusCode is { } status)
                line += $" status={status.ToString(CultureInfo.InvariantCulture)}";
            if (result.Error != null)
                line += $" error={result.Error}";
            Log.Write(line);
        }
        catch
        {
            // Logging must never affect dispatch.
        }
    }

    private static string LogPane(string? paneId) => string.IsNullOrEmpty(paneId) ? "-" : paneId;

    /// <summary>"ExceptionType: message" with URLs redacted, for the inbound log.</summary>
    public static string DescribeError(Exception ex) =>
        $"{ex.GetType().Name}: {Redact(ex.Message, null)}";

    private async Task<TeamsDispatchResult> DispatchCoreAsync(
        TerminalNotification notification,
        TeamsNotificationContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var options = _optionsProvider();
            if (!options.Enabled)
                return new(TeamsDispatchOutcome.Disabled);

            if (notification.IsUpdate)
                return await DispatchUpdateAsync(notification, context, options, cancellationToken).ConfigureAwait(false);

            // While Shepherd Term is focused, plain notifications are dropped but questions are only deferred:
            // an agent waiting for input must reach the user once they switch away or walk off.
            // "Away from Shepherd Term" overrides focus: the user said they're not at this screen.
            var defer = options.OnlyWhenInactive && context.IsAppActive && !options.Away;
            if (defer && !WantsQuestion(notification, options))
                return new(TeamsDispatchOutcome.SkippedAppActive);

            // An explicit `sterm ask` is always meant for the user, whoever runs it.
            if (options.OnlyAgentNotifications && !context.IsAgent && !notification.Ask)
                return new(TeamsDispatchOutcome.SkippedNotAgent);

            if (!ValidateWebhookUrl(options.WebhookUrl, out var urlError))
            {
                SetStatus($"Last error: {urlError}");
                return new(string.IsNullOrWhiteSpace(options.WebhookUrl)
                    ? TeamsDispatchOutcome.NoWebhookUrl
                    : TeamsDispatchOutcome.InvalidWebhookUrl);
            }

            string? questionId = null;
            if (WantsQuestion(notification, options))
            {
                try { questionId = QuestionProvider?.Invoke(notification, context); }
                catch (Exception ex)
                {
                    // A broken provider must not block the notification, but must not be silent either.
                    Log?.Write($"ERROR question provider pane={LogPane(notification.PaneId)}: {DescribeError(ex)}");
                }
                if (questionId == null)
                    Log?.Write($"NO QUESTION (not issued, sending as notification) pane={LogPane(notification.PaneId)} src={notification.Source}");
            }

            if (defer && questionId == null)
                return new(TeamsDispatchOutcome.SkippedAppActive);

            if (questionId != null && defer && TryQueue(questionId, notification, context))
                return new(TeamsDispatchOutcome.Deferred, null, questionId);

            if (questionId != null)
            {
                var questionJson = TeamsCardBuilder.BuildQuestionJson(notification, context, questionId, options.IncludeWorkingDirectory, options.Recipient);
                var sent = await PostWithRetryAsync(options.WebhookUrl!.Trim(), questionJson, cancellationToken).ConfigureAwait(false);
                return new(sent.Success ? TeamsDispatchOutcome.Sent : TeamsDispatchOutcome.Failed, sent, questionId);
            }

            if (!TryTakeRateSlot(RateKey(notification), options, out var suppressed))
                return new(TeamsDispatchOutcome.Suppressed);

            var json = TeamsCardBuilder.BuildJson(notification, context, options.IncludeWorkingDirectory, suppressed, options.Recipient);
            var result = await PostWithRetryAsync(options.WebhookUrl!.Trim(), json, cancellationToken).ConfigureAwait(false);
            return new(result.Success ? TeamsDispatchOutcome.Sent : TeamsDispatchOutcome.Failed, result);
        }
        catch (Exception ex)
        {
            var message = $"Last error: {ex.GetType().Name}";
            SetStatus(message);
            return new(TeamsDispatchOutcome.Failed, new TeamsSendResult(false, null, message, 0)) { Error = DescribeError(ex) };
        }
    }

    /// <summary>
    /// An update: nobody is waiting, so it follows the plain-notification rules (dropped while Shepherd Term
    /// is focused unless Away, agent filter, per-pane rate limit with bursts collapsed) and is never
    /// deferred. If it is sent and belongs to a pane, it carries a question id so the user can reply
    /// (the reply is typed into the pane), but it never gets "still waiting" follow-ups.
    /// </summary>
    private async Task<TeamsDispatchResult> DispatchUpdateAsync(
        TerminalNotification notification,
        TeamsNotificationContext context,
        TeamsNotificationOptions options,
        CancellationToken cancellationToken)
    {
        if (options.OnlyWhenInactive && context.IsAppActive && !options.Away)
            return new(TeamsDispatchOutcome.SkippedAppActive) { IsUpdate = true };
        if (options.OnlyAgentNotifications && !context.IsAgent)
            return new(TeamsDispatchOutcome.SkippedNotAgent) { IsUpdate = true };
        if (!ValidateWebhookUrl(options.WebhookUrl, out var urlError))
        {
            SetStatus($"Last error: {urlError}");
            return new(string.IsNullOrWhiteSpace(options.WebhookUrl)
                ? TeamsDispatchOutcome.NoWebhookUrl
                : TeamsDispatchOutcome.InvalidWebhookUrl) { IsUpdate = true };
        }

        // Own rate-limit slot: an update burst must not eat the pane's plain notifications (or vice versa).
        if (!TryTakeRateSlot("update|" + RateKey(notification), options, out var suppressed))
            return new(TeamsDispatchOutcome.Suppressed) { IsUpdate = true };

        // Issued only once the update is really going out (suppressed ones would never be answered).
        string? questionId = null;
        if (!string.IsNullOrEmpty(notification.PaneId))
        {
            try { questionId = QuestionProvider?.Invoke(notification, context); }
            catch (Exception ex)
            {
                Log?.Write($"ERROR question provider pane={LogPane(notification.PaneId)}: {DescribeError(ex)}");
            }
        }

        var json = TeamsCardBuilder.BuildUpdateJson(notification, context, questionId, options.IncludeWorkingDirectory, suppressed, options.Recipient);
        var sent = await PostWithRetryAsync(options.WebhookUrl!.Trim(), json, cancellationToken).ConfigureAwait(false);
        return new(sent.Success ? TeamsDispatchOutcome.Sent : TeamsDispatchOutcome.Failed, sent, questionId) { IsUpdate = true };
    }

    private static string RateKey(TerminalNotification notification)
    {
        var key = notification.PaneId ?? notification.SurfaceId ?? notification.WorkspaceId ?? "";
        return string.IsNullOrEmpty(key) ? notification.WorkspaceId ?? "" : key;
    }

    /// <summary>
    /// Per-key rate limit: false (and the burst counter goes up) while the last send is younger than
    /// the minimum interval; else takes the slot and returns how many were collapsed since.
    /// </summary>
    private bool TryTakeRateSlot(string key, TeamsNotificationOptions options, out int suppressed)
    {
        lock (_lock)
        {
            var now = _utcNow();
            if (!_rateState.TryGetValue(key, out var state))
            {
                state = new PaneRateState { LastSent = DateTimeOffset.MinValue };
                _rateState[key] = state;
            }

            var interval = TimeSpan.FromSeconds(options.MinIntervalSeconds);
            if (options.MinIntervalSeconds > 0 && state.LastSent != DateTimeOffset.MinValue && now - state.LastSent < interval)
            {
                state.Suppressed++;
                suppressed = 0;
                return false;
            }

            suppressed = state.Suppressed;
            state.Suppressed = 0;
            state.LastSent = now;
            return true;
        }
    }

    /// <summary>
    /// Sends a plain notify card about an answer the user just gave from Teams (e.g. "the agent had
    /// already finished"). Not rate limited and not dropped for focus or the agent filter: the user
    /// is on Teams waiting for the result. Logs a DISPATCH line like any notification. Never throws.
    /// </summary>
    public async Task<TeamsDispatchResult> SendNoticeAsync(
        TerminalNotification notification,
        TeamsNotificationContext context,
        CancellationToken cancellationToken = default)
    {
        TeamsDispatchResult result;
        try
        {
            var options = _optionsProvider();
            if (!options.Enabled)
            {
                result = new(TeamsDispatchOutcome.Disabled);
            }
            else if (!ValidateWebhookUrl(options.WebhookUrl, out var urlError))
            {
                SetStatus($"Last error: {urlError}");
                result = new(string.IsNullOrWhiteSpace(options.WebhookUrl)
                    ? TeamsDispatchOutcome.NoWebhookUrl
                    : TeamsDispatchOutcome.InvalidWebhookUrl);
            }
            else
            {
                var json = TeamsCardBuilder.BuildJson(notification, context, options.IncludeWorkingDirectory, 0, options.Recipient);
                var sent = await PostWithRetryAsync(options.WebhookUrl!.Trim(), json, cancellationToken).ConfigureAwait(false);
                result = new(sent.Success ? TeamsDispatchOutcome.Sent : TeamsDispatchOutcome.Failed, sent);
            }
        }
        catch (Exception ex)
        {
            var message = $"Last error: {ex.GetType().Name}";
            SetStatus(message);
            result = new(TeamsDispatchOutcome.Failed, new TeamsSendResult(false, null, message, 0)) { Error = DescribeError(ex) };
        }
        LogDispatch(notification, result);
        return result;
    }

    /// <summary>
    /// Sends a test card to <paramref name="webhookUrl"/> (ignores enable/filters/rate limit). Never throws.
    /// </summary>
    public async Task<TeamsSendResult> SendTestAsync(
        string? webhookUrl,
        TeamsNotificationContext? context = null,
        CancellationToken cancellationToken = default,
        string? recipient = null)
    {
        var notification = new TerminalNotification
        {
            WorkspaceId = "",
            SurfaceId = "",
            Title = "Shepherd Term test notification",
            Subtitle = "Teams forwarding is working",
            Body = "If you can read this in Teams, Shepherd Term will forward agent notifications to this channel/chat.",
            Source = NotificationSource.Cli,
            Timestamp = _utcNow().UtcDateTime,
        };
        var ctx = context ?? new TeamsNotificationContext
        {
            WorkspaceName = "Settings",
            PaneTitle = "Test",
            WorkingDirectory = Environment.CurrentDirectory,
        };

        return await SendJsonAsync(webhookUrl, TeamsCardBuilder.BuildJson(notification, ctx, includeWorkingDirectory: true, suppressedCount: 0, recipient), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Posts a prebuilt payload (e.g. the round-trip test question) to <paramref name="webhookUrl"/>,
    /// ignoring enable/filters/rate limit. Never throws.
    /// </summary>
    public async Task<TeamsSendResult> SendJsonAsync(string? webhookUrl, string json, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!ValidateWebhookUrl(webhookUrl, out var urlError))
            {
                var msg = $"Last error: {urlError}";
                SetStatus(msg);
                return new TeamsSendResult(false, null, msg, 0);
            }
            return await PostWithRetryAsync(webhookUrl!.Trim(), json, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var msg = $"Last error: {ex.GetType().Name}";
            SetStatus(msg);
            return new TeamsSendResult(false, null, msg, 0);
        }
    }

    /// <summary>
    /// The Shepherd Term window gained or lost focus (deactivated or minimized). Losing focus sends every
    /// deferred question, oldest first. Never throws.
    /// </summary>
    public Task OnAppFocusChanged(bool focused)
    {
        lock (_lock) _appFocused = focused;
        return focused ? Task.CompletedTask : FlushPendingAsync("app deactivated");
    }

    /// <summary>
    /// "Away from Shepherd Term" was switched. Turning it on sends every deferred question right away
    /// (oldest first); the options must already report the new state. Never throws.
    /// </summary>
    public Task OnAwayChanged(bool away) =>
        away ? FlushPendingAsync("away") : Task.CompletedTask;

    /// <summary>
    /// The user typed into <paramref name="paneId"/> from the Shepherd Term UI, i.e. answered locally: the
    /// pane's deferred (unsent) questions are cancelled. Questions already sent stay answerable.
    /// Called per keystroke; one volatile read when nothing is pending.
    /// </summary>
    public void OnLocalInput(string? paneId) => RemovePane(paneId, "CANCELLED (local input)");

    /// <summary>The pane closed: its deferred questions are dropped.</summary>
    public void OnPaneClosed(string? paneId) => RemovePane(paneId, "DROPPED (pane closed)");

    /// <summary>
    /// Periodic check (the app calls it every few seconds): drops expired deferred questions and
    /// sends the rest once the user has been idle for <see cref="TeamsNotificationOptions.QuestionIdleSeconds"/>,
    /// Shepherd Term is known to be unfocused, or the focus filter was switched off. Never throws.
    /// </summary>
    public async Task ProcessPendingAsync()
    {
        if (_pendingCount == 0)
            return;
        try
        {
            var options = _optionsProvider();
            DropExpired(options);
            if (_pendingCount == 0)
                return;

            bool? focused;
            lock (_lock) focused = _appFocused;
            if (!options.Enabled || !options.OnlyWhenInactive)
            {
                await FlushPendingAsync("focus filter off").ConfigureAwait(false);
                return;
            }
            if (options.Away)
            {
                await FlushPendingAsync("away").ConfigureAwait(false);
                return;
            }
            if (focused == false)
            {
                await FlushPendingAsync("app deactivated").ConfigureAwait(false);
                return;
            }

            TimeSpan idle;
            try { idle = _idleTime(); }
            catch { idle = TimeSpan.Zero; }
            if (idle >= TimeSpan.FromSeconds(options.QuestionIdleSeconds))
                await FlushPendingAsync("idle").ConfigureAwait(false);
        }
        catch
        {
            // Deferred questions must never take the app down.
        }
    }

    /// <summary>Queues a question unless Shepherd Term is already known to be unfocused (then it is sent now).</summary>
    private bool TryQueue(string questionId, TerminalNotification notification, TeamsNotificationContext context)
    {
        PendingQuestion pending;
        lock (_lock)
        {
            // The window may have been deactivated between resolving the context and getting here.
            if (_appFocused == false)
                return false;
            pending = new PendingQuestion(++_pendingSeq, questionId, notification, context, _utcNow());
            if (!_pending.TryGetValue(pending.PaneId, out var list))
                _pending[pending.PaneId] = list = [];
            list.Add(pending);
            _pendingCount++;
        }
        LogPending("QUEUED (Shepherd Term focused)", pending);
        RaisePendingChanged();
        return true;
    }

    private void RemovePane(string? paneId, string decision)
    {
        if (_pendingCount == 0 || string.IsNullOrEmpty(paneId))
            return;
        List<PendingQuestion>? removed;
        lock (_lock)
        {
            if (!_pending.Remove(paneId, out removed))
                return;
            _pendingCount -= removed.Count;
        }
        foreach (var p in removed)
            LogPending(decision, p);
        RaisePendingChanged();
    }

    private void DropExpired(TeamsNotificationOptions options)
    {
        var now = _utcNow();
        var expired = new List<PendingQuestion>();
        lock (_lock)
        {
            foreach (var pane in _pending.Keys.ToList())
            {
                var list = _pending[pane];
                expired.AddRange(list.Where(p => now - p.QueuedAt >= options.QuestionLifetime));
                list.RemoveAll(p => now - p.QueuedAt >= options.QuestionLifetime);
                if (list.Count == 0)
                    _pending.Remove(pane);
            }
            _pendingCount -= expired.Count;
        }
        foreach (var p in expired)
            LogPending("EXPIRED (never sent)", p);
        if (expired.Count > 0)
            RaisePendingChanged();
    }

    /// <summary>Sends every deferred question, oldest first. Serialized so order holds across callers.</summary>
    private async Task FlushPendingAsync(string reason)
    {
        if (_pendingCount == 0)
            return;
        await _flushGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var options = _optionsProvider();
            DropExpired(options);

            List<PendingQuestion> batch;
            lock (_lock)
            {
                batch = _pending.Values.SelectMany(l => l).OrderBy(p => p.Seq).ToList();
                _pending.Clear();
                _pendingCount = 0;
            }
            if (batch.Count == 0)
                return;
            RaisePendingChanged();

            foreach (var p in batch)
            {
                if (!options.Enabled || !ValidateWebhookUrl(options.WebhookUrl, out _))
                {
                    LogPending("DROPPED (Teams off or no webhook)", p);
                    continue;
                }

                var pane = new TeamsPaneRef(p.Notification.WorkspaceId, p.Notification.SurfaceId, p.PaneId);
                bool exists;
                try { exists = PaneExists?.Invoke(pane) ?? true; }
                catch { exists = true; }
                if (!exists)
                {
                    LogPending("DROPPED (pane closed)", p);
                    continue;
                }

                var json = TeamsCardBuilder.BuildQuestionJson(p.Notification, p.Context, p.QuestionId, options.IncludeWorkingDirectory, options.Recipient);
                var sent = await PostWithRetryAsync(options.WebhookUrl!.Trim(), json, CancellationToken.None).ConfigureAwait(false);
                LogPending(sent.Success
                    ? $"SENT (deferred, {reason})"
                    : $"FAILED (deferred, {reason}) status={sent.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "-"}", p);
            }
        }
        catch
        {
            // Never surface into callers.
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private void LogPending(string decision, PendingQuestion p) =>
        Log?.Write($"{decision} q={p.QuestionId[..Math.Min(6, p.QuestionId.Length)]}… pane={p.PaneId}");

    private void RaisePendingChanged()
    {
        try { PendingChanged?.Invoke(_pendingCount); } catch { }
    }

    /// <summary>Clears per-pane rate-limit state.</summary>
    public void ResetRateLimits()
    {
        lock (_lock) _rateState.Clear();
    }

    private async Task<TeamsSendResult> PostWithRetryAsync(string url, string json, CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (true)
        {
            attempt++;
            HttpResponseMessage? response = null;
            string? transportError = null;

            try
            {
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                response = await _client.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                transportError = $"timed out after {RequestTimeout.TotalSeconds:0} s";
            }
            catch (HttpRequestException ex)
            {
                transportError = Redact(ex.Message, url);
            }

            using (response)
            {
                if (response != null && response.IsSuccessStatusCode)
                {
                    var code = (int)response.StatusCode;
                    var ok = $"Last send: OK ({code}) at {LocalTimeString()}";
                    SetStatus(ok);
                    return new TeamsSendResult(true, code, ok, attempt);
                }

                var transient = transportError != null || IsTransient(response!.StatusCode);
                if (!transient || attempt > MaxRetries)
                {
                    string message;
                    if (transportError != null)
                    {
                        message = $"Last error: {transportError} at {LocalTimeString()}";
                    }
                    else
                    {
                        var code = (int)response!.StatusCode;
                        var reason = string.IsNullOrWhiteSpace(response.ReasonPhrase) ? response.StatusCode.ToString() : response.ReasonPhrase;
                        var detail = await ReadErrorSnippetAsync(response, url).ConfigureAwait(false);
                        message = $"Last error: {code} {reason}{(detail.Length > 0 ? " - " + detail : "")} at {LocalTimeString()}";
                    }

                    if (attempt > 1)
                        message += $" (after {attempt} attempts)";
                    SetStatus(message);
                    return new TeamsSendResult(false, response != null ? (int)response.StatusCode : null, message, attempt);
                }

                var delay = GetRetryDelay(response, attempt);
                await _delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests
        || status == HttpStatusCode.RequestTimeout
        || (int)status >= 500;

    /// <summary>Retry-After (delta or date) if present, else exponential backoff 1s, 2s, 4s. Capped at 60 s.</summary>
    private TimeSpan GetRetryDelay(HttpResponseMessage? response, int attempt)
    {
        TimeSpan? delay = null;
        var retryAfter = response?.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
            delay = delta;
        else if (retryAfter?.Date is { } date)
            delay = date - _utcNow();

        delay ??= TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        if (delay > MaxRetryDelay) delay = MaxRetryDelay;
        return delay.Value;
    }

    private static async Task<string> ReadErrorSnippetAsync(HttpResponseMessage response, string url)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            body = Redact(Regex.Replace(body ?? "", @"\s+", " ").Trim(), url);
            if (body.Length > 160) body = body[..160] + "…";
            return body;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>Removes the webhook URL (and any signature query parameters) from text.</summary>
    public static string Redact(string? text, string? url)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var result = text;
        if (!string.IsNullOrEmpty(url))
        {
            result = result.Replace(url, "[webhook]", StringComparison.OrdinalIgnoreCase);
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                var withoutQuery = uri.GetLeftPart(UriPartial.Path);
                if (withoutQuery.Length > 0)
                    result = result.Replace(withoutQuery, "[webhook]", StringComparison.OrdinalIgnoreCase);
                if (uri.Query.Length > 1)
                    result = result.Replace(uri.Query.TrimStart('?'), "[redacted]", StringComparison.OrdinalIgnoreCase);
            }
        }

        // Any other URL-looking text (e.g. a truncated echo of the webhook) is dropped entirely.
        result = AnyUrlRegex().Replace(result, "[url]");
        return SignatureRegex().Replace(result, "$1=[redacted]");
    }

    private string LocalTimeString() =>
        _utcNow().ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private void SetStatus(string status)
    {
        lock (_lock) _lastStatus = status;
        System.Diagnostics.Debug.WriteLine($"[Teams] {status}");
        try { StatusChanged?.Invoke(status); } catch { }
    }

    [GeneratedRegex(@"\b(sig|code|sv|sp|token)=[^&\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex SignatureRegex();

    [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex AnyUrlRegex();
}
