using System.Text.Json;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// The fields Shepherd Term uses from an agent hook payload. Deliberately excludes the prompt, tool input
/// and transcript: only ids, cwd, the event name and (for Notification) the message shown to the user.
/// </summary>
public sealed record AgentHookPayload(
    string? EventName,
    string? SessionId,
    string? Cwd,
    string? Message,
    string? Title);

/// <summary>
/// <c>sterm hook</c>: one command for every agent hook event. Parses the payload the agent writes to
/// stdin (Claude Code: <c>session_id</c>, <c>transcript_path</c>, <c>cwd</c>, <c>hook_event_name</c>, …;
/// Codex <c>notify</c>: a JSON argument with <c>type</c> and <c>thread-id</c>), maps the event to a
/// <see cref="PaneActivity"/> report and builds the <c>PANE.HOOK</c> pipe arguments.
/// </summary>
public static class AgentHook
{
    public const string PipeCommand = "PANE.HOOK";

    /// <summary>Largest payload read from stdin; Claude Code payloads are small, but a PreToolUse with a big edit isn't.</summary>
    public const int MaxPayloadChars = 4 * 1024 * 1024;

    /// <summary>Parses a hook payload; null when it isn't a JSON object.</summary>
    public static AgentHookPayload? ParsePayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            return new AgentHookPayload(
                EventName: Str(root, "hook_event_name") ?? Str(root, "type"),
                SessionId: Str(root, "session_id") ?? Str(root, "thread-id") ?? Str(root, "thread_id"),
                Cwd: Str(root, "cwd"),
                Message: Str(root, "message"),
                Title: Str(root, "title"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// The pane state an event means, or false for events that don't change it (PreCompact, …).
    /// Session start is Idle, not Working: the agent waits for the first prompt.
    /// </summary>
    public static bool TryMapEvent(string? eventName, out PaneActivity? state)
    {
        state = null;
        switch (eventName?.Trim().ToLowerInvariant())
        {
            case "userpromptsubmit" or "pretooluse" or "posttooluse":
                state = PaneActivity.Working;
                return true;
            case "notification":
                state = PaneActivity.NeedsInput;
                return true;
            case "sessionstart" or "stop" or "subagentstop" or "agent-turn-complete":
                state = PaneActivity.Idle;
                return true;
            case "sessionend":
                state = null; // clear
                return true;
            default:
                return false;
        }
    }

    /// <summary>Is this a Notification event (the hook also raises a Shepherd Term notification)?</summary>
    public static bool IsNotification(string? eventName) =>
        string.Equals(eventName?.Trim(), "Notification", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Pipe arguments for <c>sterm hook</c>, or null when there is nothing to report (unknown or
    /// missing payload and no <paramref name="stateOverride"/>, or not inside a Shepherd Term pane).
    /// </summary>
    public static Dictionary<string, string>? BuildPipeArgs(
        string? payloadJson, string? agent, string? stateOverride, Func<string, string?> environment)
    {
        // Panes started by cmux (before the rename) only have the CMUX_* names.
        environment = Config.ShepherdInstance.WithLegacyFallback(environment);
        var paneId = environment(ShepherdTerm.Core.Terminal.StermPaneEnvironment.PaneIdVariable)?.Trim();
        if (string.IsNullOrEmpty(paneId))
            return null;

        var payload = ParsePayload(payloadJson);
        string? state = null;
        if (!string.IsNullOrWhiteSpace(stateOverride) && PaneActivityTracker.TryParseReport(stateOverride, out var overridden))
            state = PaneActivityTracker.ReportName(overridden);
        else if (TryMapEvent(payload?.EventName, out var mapped))
            state = PaneActivityTracker.ReportName(mapped);

        if (state == null && payload?.SessionId == null)
            return null;

        var args = new Dictionary<string, string> { ["paneId"] = paneId };
        Add(args, "surfaceId", environment(ShepherdTerm.Core.Terminal.StermPaneEnvironment.SurfaceIdVariable));
        Add(args, "workspaceId", environment(ShepherdTerm.Core.Terminal.StermPaneEnvironment.WorkspaceIdVariable));
        Add(args, "agent", string.IsNullOrWhiteSpace(agent) ? "claude" : agent.Trim().ToLowerInvariant());
        Add(args, "state", state);
        Add(args, "event", payload?.EventName);
        Add(args, "sessionId", payload?.SessionId);
        Add(args, "cwd", payload?.Cwd);
        if (IsNotification(payload?.EventName))
        {
            Add(args, "message", payload?.Message);
            Add(args, "title", payload?.Title);
        }
        return args;

        static void Add(Dictionary<string, string> target, string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                target[key] = value.Trim();
        }
    }
}

/// <summary>A Shepherd Term notification raised by a Notification hook.</summary>
public sealed record AgentHookNotification(string PaneId, string? SurfaceId, string? WorkspaceId, string Title, string Body);

/// <summary>
/// App side of <c>PANE.HOOK</c>: reports the state to the <see cref="PaneActivityTracker"/>, records
/// the pane's <see cref="AgentSessionInfo"/>, and raises a notification for Notification events.
/// </summary>
public sealed class AgentHookHandler(
    PaneActivityTracker tracker,
    PaneAgentSessionStore sessions,
    Func<DateTimeOffset>? utcNow = null)
{
    private readonly Func<DateTimeOffset> _now = utcNow ?? (() => DateTimeOffset.UtcNow);

    /// <summary>Does the pane exist in this Shepherd Term? (null = accept every pane)</summary>
    public Func<string, bool>? PaneExists { get; set; }

    /// <summary>Raises the Shepherd Term notification for a Notification hook (the app adds it to NotificationService).</summary>
    public Action<AgentHookNotification>? Notify { get; set; }

    /// <summary>
    /// Attention source "hooks" (Settings): false = state reports and the hook's notification are
    /// ignored. The agent session record (resume after restart) is still kept. Null = on.
    /// </summary>
    public Func<bool>? ReportsEnabled { get; set; }

    /// <summary>Does a Notification hook also create a Shepherd Term notification (panel, badge, toast)? Null = on.</summary>
    public Func<bool>? NotificationsEnabled { get; set; }

    public string Handle(IReadOnlyDictionary<string, string> args)
    {
        var paneId = args.GetValueOrDefault("paneId")?.Trim();
        if (string.IsNullOrEmpty(paneId))
            return JsonSerializer.Serialize(new { error = "No pane (STERM_PANE_ID)." });
        if (PaneExists != null && !PaneExists(paneId))
            return JsonSerializer.Serialize(new { error = $"Pane not found: {paneId}" });

        var agent = args.GetValueOrDefault("agent") ?? "claude";
        var eventName = args.GetValueOrDefault("event");
        var sessionId = args.GetValueOrDefault("sessionId");
        var previous = sessions.Get(paneId);
        if (sessionId != null)
        {
            // Same session: keep what we knew (cwd) when this event didn't carry it.
            var same = previous != null && previous.SessionId == sessionId && previous.Agent == agent;
            sessions.Set(paneId, new AgentSessionInfo
            {
                Agent = agent,
                SessionId = sessionId,
                Cwd = args.GetValueOrDefault("cwd") ?? (same ? previous!.Cwd : null),
                LastEvent = eventName,
                UpdatedAt = _now(),
                LaunchArgs = same ? previous!.LaunchArgs : null,
            });
        }

        if (ReportsEnabled?.Invoke() == false)
            return JsonSerializer.Serialize(new { ok = true, paneId, state = (string?)null, ignored = "hooks off" });

        string? reported = null;
        if (args.TryGetValue("state", out var stateText) && PaneActivityTracker.TryParseReport(stateText, out var state))
        {
            tracker.Report(paneId, state);
            reported = PaneActivityTracker.ReportName(state);
        }

        if (AgentHook.IsNotification(eventName) && NotificationsEnabled?.Invoke() != false)
        {
            var title = args.GetValueOrDefault("title") ?? AgentTitle(agent);
            var body = args.GetValueOrDefault("message") ?? $"{AgentTitle(agent)} needs your input";
            Notify?.Invoke(new AgentHookNotification(paneId, args.GetValueOrDefault("surfaceId"), args.GetValueOrDefault("workspaceId"), title, body));
        }

        tracker.Tick();
        return JsonSerializer.Serialize(new { ok = true, paneId, state = reported });
    }

    private static string AgentTitle(string agent) => agent.ToLowerInvariant() switch
    {
        "claude" => "Claude Code",
        "codex" => "Codex",
        _ => agent,
    };
}
