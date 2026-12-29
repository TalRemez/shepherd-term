using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cmux.Core.Config;
using Cmux.Core.Models;

namespace Cmux.Core.Services;

/// <summary>Snapshot of the Teams forwarding options (built from <see cref="CmuxSettings"/>).</summary>
public sealed record TeamsNotificationOptions
{
    public bool Enabled { get; init; }
    public string? WebhookUrl { get; init; }
    public bool OnlyWhenInactive { get; init; } = true;
    public bool OnlyAgentNotifications { get; init; }
    public int MinIntervalSeconds { get; init; } = 10;
    public bool IncludeWorkingDirectory { get; init; } = true;

    /// <summary>
    /// Builds options from settings. The webhook URL is only fetched (decrypted) when enabled.
    /// </summary>
    public static TeamsNotificationOptions FromSettings(CmuxSettings settings, Func<string?> webhookUrlProvider) => new()
    {
        Enabled = settings.TeamsNotificationsEnabled,
        WebhookUrl = settings.TeamsNotificationsEnabled ? webhookUrlProvider() : null,
        OnlyWhenInactive = settings.TeamsOnlyWhenInactive,
        OnlyAgentNotifications = settings.TeamsOnlyAgentNotifications,
        MinIntervalSeconds = Math.Clamp(settings.TeamsMinIntervalSeconds, 0, 86_400),
        IncludeWorkingDirectory = settings.TeamsIncludeWorkingDirectory,
    };
}

/// <summary>UI-side context for a notification, resolved by the app at dispatch time.</summary>
public sealed record TeamsNotificationContext
{
    public string? WorkspaceName { get; init; }
    public string? PaneTitle { get; init; }
    public string? WorkingDirectory { get; init; }
    /// <summary>True when a cmux window is focused/active.</summary>
    public bool IsAppActive { get; init; }
    /// <summary>True when the notification comes from a detected coding agent.</summary>
    public bool IsAgent { get; init; }
}

public enum TeamsDispatchOutcome
{
    Disabled,
    SkippedAppActive,
    SkippedNotAgent,
    NoWebhookUrl,
    InvalidWebhookUrl,
    Suppressed,
    Sent,
    Failed,
}

public sealed record TeamsSendResult(bool Success, int? StatusCode, string Message, int Attempts);

public sealed record TeamsDispatchResult(TeamsDispatchOutcome Outcome, TeamsSendResult? Send = null);

/// <summary>
/// Forwards cmux notifications to a Microsoft Teams Workflows webhook as Adaptive Cards.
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
    private readonly object _lock = new();
    private readonly Dictionary<string, PaneRateState> _rateState = [];
    private string _lastStatus = "No messages sent yet";

    private sealed class PaneRateState
    {
        public DateTimeOffset LastSent;
        public int Suppressed;
    }

    /// <param name="optionsProvider">Returns the current options (called per notification).</param>
    /// <param name="handler">Test hook: custom HTTP handler. Production uses a single static HttpClient.</param>
    /// <param name="utcNow">Test hook: clock.</param>
    /// <param name="delay">Test hook: backoff delay.</param>
    public TeamsNotificationService(
        Func<TeamsNotificationOptions> optionsProvider,
        HttpMessageHandler? handler = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _optionsProvider = optionsProvider;
        _client = handler == null ? SharedClient : new HttpClient(handler, disposeHandler: false) { Timeout = RequestTimeout };
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? ((d, ct) => Task.Delay(d, ct));
    }

    /// <summary>Human-readable last result ("Last send: OK at 14:02" / "Last error: 403 ..."). Never contains the URL.</summary>
    public string LastStatus
    {
        get { lock (_lock) return _lastStatus; }
    }

    /// <summary>Raised (on a background thread) whenever <see cref="LastStatus"/> changes.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>
    /// Optional: returns the reply code (without '#') to show on a card that is about to be sent,
    /// or null for no code. Called only for notifications that pass filters and rate limiting.
    /// </summary>
    public Func<TerminalNotification, TeamsNotificationContext, string?>? ReplyCodeProvider { get; set; }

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
            catch { /* never surface into callers */ }
        });
    }

    /// <summary>
    /// Applies filters and rate limiting, then sends. Never throws.
    /// </summary>
    public async Task<TeamsDispatchResult> DispatchAsync(
        TerminalNotification notification,
        TeamsNotificationContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var options = _optionsProvider();
            if (!options.Enabled)
                return new(TeamsDispatchOutcome.Disabled);

            if (options.OnlyWhenInactive && context.IsAppActive)
                return new(TeamsDispatchOutcome.SkippedAppActive);

            if (options.OnlyAgentNotifications && !context.IsAgent)
                return new(TeamsDispatchOutcome.SkippedNotAgent);

            if (!ValidateWebhookUrl(options.WebhookUrl, out var urlError))
            {
                SetStatus($"Last error: {urlError}");
                return new(string.IsNullOrWhiteSpace(options.WebhookUrl)
                    ? TeamsDispatchOutcome.NoWebhookUrl
                    : TeamsDispatchOutcome.InvalidWebhookUrl);
            }

            var key = notification.PaneId ?? notification.SurfaceId ?? notification.WorkspaceId ?? "";
            if (string.IsNullOrEmpty(key))
                key = notification.WorkspaceId ?? "";

            int suppressed;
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
                    return new(TeamsDispatchOutcome.Suppressed);
                }

                suppressed = state.Suppressed;
                state.Suppressed = 0;
                state.LastSent = now;
            }

            string? replyCode = null;
            try { replyCode = ReplyCodeProvider?.Invoke(notification, context); }
            catch { /* a broken code provider must not block the notification */ }

            var json = TeamsCardBuilder.BuildJson(notification, context, options.IncludeWorkingDirectory, suppressed, replyCode);
            var result = await PostWithRetryAsync(options.WebhookUrl!.Trim(), json, cancellationToken).ConfigureAwait(false);
            return new(result.Success ? TeamsDispatchOutcome.Sent : TeamsDispatchOutcome.Failed, result);
        }
        catch (Exception ex)
        {
            var message = $"Last error: {ex.GetType().Name}";
            SetStatus(message);
            return new(TeamsDispatchOutcome.Failed, new TeamsSendResult(false, null, message, 0));
        }
    }

    /// <summary>
    /// Sends a test card to <paramref name="webhookUrl"/> (ignores enable/filters/rate limit). Never throws.
    /// </summary>
    public async Task<TeamsSendResult> SendTestAsync(
        string? webhookUrl,
        TeamsNotificationContext? context = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!ValidateWebhookUrl(webhookUrl, out var urlError))
            {
                var msg = $"Last error: {urlError}";
                SetStatus(msg);
                return new TeamsSendResult(false, null, msg, 0);
            }

            var notification = new TerminalNotification
            {
                WorkspaceId = "",
                SurfaceId = "",
                Title = "cmux test notification",
                Subtitle = "Teams forwarding is working",
                Body = "If you can read this in Teams, cmux will forward agent notifications to this channel/chat.",
                Source = NotificationSource.Cli,
                Timestamp = _utcNow().UtcDateTime,
            };
            var ctx = context ?? new TeamsNotificationContext
            {
                WorkspaceName = "Settings",
                PaneTitle = "Test",
                WorkingDirectory = Environment.CurrentDirectory,
            };

            var json = TeamsCardBuilder.BuildJson(notification, ctx, includeWorkingDirectory: true, suppressedCount: 0);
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
    /// Posts a prebuilt card payload (inbound confirmations, help, status). Exempt from the focus and
    /// agent filters and from the per-pane rate limit, but requires forwarding to be enabled with a
    /// valid webhook URL. Never throws.
    /// </summary>
    public async Task<TeamsSendResult> SendCardAsync(JsonObject payload, CancellationToken cancellationToken = default)
    {
        try
        {
            var options = _optionsProvider();
            if (!options.Enabled)
                return new TeamsSendResult(false, null, "Teams forwarding is disabled", 0);
            if (!ValidateWebhookUrl(options.WebhookUrl, out var urlError))
                return new TeamsSendResult(false, null, $"Last error: {urlError}", 0);

            var json = payload.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
            return await PostWithRetryAsync(options.WebhookUrl!.Trim(), json, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new TeamsSendResult(false, null, $"Last error: {ex.GetType().Name}", 0);
        }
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
