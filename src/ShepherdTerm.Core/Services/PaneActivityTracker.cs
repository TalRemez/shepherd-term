using System.Text.Json;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Core.Services;

/// <summary>What an agent pane is doing, for the status colors. Ordered by priority (see <see cref="PaneActivityTracker.Aggregate"/>).</summary>
public enum PaneActivity
{
    /// <summary>No agent (plain shell) or nothing known: no decoration.</summary>
    None = 0,
    /// <summary>An agent pane that is quiet and doesn't need the user.</summary>
    Idle = 1,
    /// <summary>The agent is producing output / reported it is working.</summary>
    Working = 2,
    /// <summary>The agent asked something (notification, question, BEL, hook) and waits for the user.</summary>
    NeedsInput = 3,
}

/// <summary>Tunables for <see cref="PaneActivityTracker"/>.</summary>
public sealed record PaneActivityOptions
{
    /// <summary>Output within this window means Working.</summary>
    public TimeSpan WorkingWindow { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Output this soon after a local keystroke may be its echo.</summary>
    public TimeSpan EchoWindow { get; init; } = TimeSpan.FromMilliseconds(300);
    /// <summary>Echo allowance per keystroke: a shell or an agent's input box redraws a few hundred bytes per key.</summary>
    public int EchoBytesPerInput { get; init; } = 384;
    /// <summary>An explicit report (and OSC 9;4 progress) holds until the next report or this long without output.</summary>
    public TimeSpan ExplicitTimeout { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>BEL from a pane that isn't focused means it needs the user.</summary>
    public bool BellMeansAttention { get; init; } = true;
    /// <summary>A BEL from the focused pane while Shepherd Term is active counts too (needs <see cref="BellMeansAttention"/>).</summary>
    public bool BellFromFocusedPane { get; init; }
    /// <summary>Bells within this window of the last bell that counted are the same attention event.</summary>
    public TimeSpan BellDebounce { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>Notifications (OSC 9/99/777, sterm notify/ask, hook notifications) mark the pane.</summary>
    public bool NotificationsMeanAttention { get; init; } = true;
    /// <summary>Teams questions mark the pane.</summary>
    public bool TeamsQuestionsMeanAttention { get; init; } = true;

    /// <summary>The tracker options for the user's settings (attention sources, bell, working window).</summary>
    public static PaneActivityOptions FromSettings(ShepherdSettings s) => new()
    {
        WorkingWindow = TimeSpan.FromSeconds(Math.Clamp(s.AgentStatusWorkingWindowSeconds, 1, 60)),
        BellMeansAttention = s.AgentStatusBellMeansAttention,
        BellFromFocusedPane = s.AttentionBellFromFocusedPane,
        BellDebounce = TimeSpan.FromSeconds(double.IsFinite(s.AttentionBellDebounceSeconds) ? Math.Clamp(s.AttentionBellDebounceSeconds, 0, 60) : 2),
        NotificationsMeanAttention = s.AttentionFromNotifications,
        TeamsQuestionsMeanAttention = s.AttentionFromTeamsQuestions,
    };
}

/// <summary>Where a "needs you" signal came from (each source can be turned off in Settings).</summary>
public enum AttentionSource
{
    /// <summary>OSC 9/99/777, <c>sterm notify</c>/<c>ask</c>, a hook's notification.</summary>
    Notification,
    /// <summary>A question sent to Teams.</summary>
    TeamsQuestion,
}

/// <summary>Published state of one pane.</summary>
public readonly record struct PaneActivityInfo(PaneActivity State, bool Acknowledged)
{
    /// <summary>Needs the user and the user hasn't looked at it yet (drives the workspace flash).</summary>
    public bool NeedsAttention => State == PaneActivity.NeedsInput && !Acknowledged;
}

/// <summary>
/// Per-pane agent activity state machine (Working / Idle / NeedsInput) behind the pane, tab and
/// workspace status colors. Pure and clock-injectable so every transition is testable.
/// <para>
/// Inputs are cheap, thread-safe field updates (output arrives per ConPTY chunk on the read thread,
/// so <see cref="OnOutput"/> must stay O(1) and never touches the UI). States are only recomputed
/// and published by <see cref="Tick"/>, which the app calls on the UI thread from a timer and right
/// after UI-thread edge events; <see cref="StateChanged"/> is raised from inside Tick, on the caller's
/// thread, outside the lock, and only for panes whose state actually changed.
/// </para>
/// Signals, strongest first: pending attention (notification / question / BEL / hook "needs-input",
/// cleared by local input, a delivered answer, a prompt marker or an explicit working/idle report) →
/// an explicit hook report (until the next report or <see cref="PaneActivityOptions.ExplicitTimeout"/>
/// without output) → OSC 9;4 progress → recent output (not the echo of local typing) in an agent pane
/// → Idle in an agent pane → None. A prompt marker (OSC 133;A / 9;9 …) means the agent exited.
/// </summary>
public sealed class PaneActivityTracker
{
    private readonly object _lock = new();
    private readonly Dictionary<string, PaneData> _panes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PaneActivityInfo> _published = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<PaneActivityOptions> _options;
    private string? _focusedPaneId;
    private bool _appActive = true;

    public PaneActivityTracker(Func<DateTimeOffset>? utcNow = null, Func<PaneActivityOptions>? options = null)
    {
        _now = utcNow ?? (() => DateTimeOffset.UtcNow);
        var defaults = new PaneActivityOptions();
        _options = options ?? (() => defaults);
    }

    /// <summary>A pane's published state changed (raised by <see cref="Tick"/>, outside the lock).</summary>
    public event Action<string, PaneActivityInfo>? StateChanged;

    private sealed class PaneData
    {
        public DateTimeOffset? LastOutput;
        public DateTimeOffset EchoUntil;
        public long EchoBudget;
        public bool Attention;
        public bool Acknowledged;
        public PaneActivity? Explicit;
        public DateTimeOffset ExplicitAt;
        public bool ProgressActive;
        public DateTimeOffset ProgressAt;
        public bool AgentSigns;
        public bool AgentDetected;
        public bool HasChild;
        public DateTimeOffset? LastBell;
    }

    private PaneData Get(string paneId)
    {
        if (!_panes.TryGetValue(paneId, out var data))
            _panes[paneId] = data = new PaneData();
        return data;
    }

    private void Update(string? paneId, Action<PaneData, DateTimeOffset> change)
    {
        if (string.IsNullOrEmpty(paneId))
            return;
        var now = _now();
        lock (_lock)
            change(Get(paneId), now);
    }

    // ── Inputs ──────────────────────────────────────────────────

    /// <summary>The pane printed <paramref name="bytes"/> bytes (any thread, per chunk; O(1), no allocation).</summary>
    public void OnOutput(string paneId, int bytes)
    {
        if (string.IsNullOrEmpty(paneId) || bytes <= 0)
            return;
        var now = _now();
        lock (_lock)
        {
            var p = Get(paneId);
            // The echo of what the user just typed (and the agent's input box redrawing) isn't work.
            if (now <= p.EchoUntil && bytes <= p.EchoBudget)
            {
                p.EchoBudget -= bytes;
                return;
            }
            p.EchoBudget = 0;
            p.LastOutput = now;
        }
    }

    /// <summary>
    /// The user typed or pasted into the pane in Shepherd Term: answers whatever it was waiting for, and
    /// opens a short window in which output of similar size counts as echo.
    /// </summary>
    public void OnLocalInput(string paneId, int inputs = 1) => Update(paneId, (p, now) =>
    {
        var options = _options();
        p.EchoBudget = (now <= p.EchoUntil ? p.EchoBudget : 0) + (long)Math.Max(1, inputs) * options.EchoBytesPerInput;
        p.EchoUntil = now + options.EchoWindow;
        p.Attention = false;
        if (p.Explicit == PaneActivity.NeedsInput)
            p.Explicit = null;
    });

    /// <summary>
    /// A notification or question was raised from the pane (OSC 9/99/777, sterm notify/ask, Teams
    /// question). Ignored when that source is turned off.
    /// </summary>
    public void OnAttention(string paneId, AttentionSource source = AttentionSource.Notification) => Update(paneId, (p, _) =>
    {
        var options = _options();
        var enabled = source switch
        {
            AttentionSource.TeamsQuestion => options.TeamsQuestionsMeanAttention,
            _ => options.NotificationsMeanAttention,
        };
        if (enabled)
            RaiseAttention(paneId, p);
    });

    private void RaiseAttention(string paneId, PaneData p)
    {
        p.Attention = true;
        p.AgentSigns = true;
        // Already looking at it: no need to flash the workspace.
        p.Acknowledged = _appActive && string.Equals(paneId, _focusedPaneId, StringComparison.Ordinal);
    }

    /// <summary>An answer from Teams was typed into the pane.</summary>
    public void OnAnswerDelivered(string paneId) => Update(paneId, (p, _) =>
    {
        p.Attention = false;
        if (p.Explicit == PaneActivity.NeedsInput)
            p.Explicit = null;
    });

    /// <summary>
    /// BEL (0x07) from the pane: attention when enabled and the pane isn't the one the user is looking
    /// at (unless <see cref="PaneActivityOptions.BellFromFocusedPane"/>). Agents may ring several times
    /// in a row: bells within <see cref="PaneActivityOptions.BellDebounce"/> of the last bell that
    /// counted are the same event, so a burst neither re-flashes after the user looked nor re-marks a
    /// pane the user just answered.
    /// </summary>
    public void OnBell(string paneId) => Update(paneId, (p, now) =>
    {
        var options = _options();
        if (!options.BellMeansAttention)
            return;
        if (!options.BellFromFocusedPane && _appActive && string.Equals(paneId, _focusedPaneId, StringComparison.Ordinal))
            return;
        if (p.LastBell is { } last && now - last < options.BellDebounce)
            return;
        p.LastBell = now;
        RaiseAttention(paneId, p);
    });

    /// <summary>
    /// The shell drew its prompt (OSC 133;A / 633;A / 9;12 / 9;9): the agent exited. Clears pending
    /// attention, progress and agent signs; an explicit "idle" report survives (it still wins over
    /// heuristics), anything else falls back to None.
    /// </summary>
    public void OnPromptDrawn(string paneId) => Update(paneId, (p, _) =>
    {
        p.Attention = false;
        p.ProgressActive = false;
        p.AgentSigns = false;
        p.LastOutput = null;
        if (p.Explicit != PaneActivity.Idle)
            p.Explicit = null;
    });

    /// <summary>OSC 9;4 progress (ConEmu / Windows Terminal): 1 normal, 2 error, 3 indeterminate = working; 0 (and 4 paused) = not.</summary>
    public void OnProgress(string paneId, int state) => Update(paneId, (p, now) =>
    {
        p.ProgressActive = state is >= 1 and <= 3;
        p.ProgressAt = now;
        if (p.ProgressActive)
            p.AgentSigns = true;
    });

    /// <summary>
    /// Explicit report from a hook (<c>sterm state …</c>). Working / Idle replace pending attention
    /// (the agent moved on); NeedsInput also raises attention so it outlives the explicit timeout;
    /// null ("clear") drops the report and falls back to heuristics.
    /// </summary>
    public void Report(string paneId, PaneActivity? state) => Update(paneId, (p, now) =>
    {
        if (state is null or PaneActivity.None)
        {
            p.Explicit = null;
            return;
        }
        p.Explicit = state;
        p.ExplicitAt = now;
        p.AgentSigns = true;
        if (state == PaneActivity.NeedsInput)
            RaiseAttention(paneId, p);
        else
            p.Attention = false;
    });

    /// <summary>Process-based hints, polled by the app: an agent process runs in the pane's shell / any child process runs.</summary>
    public void SetProcessHints(string paneId, bool agentDetected, bool hasChild) => Update(paneId, (p, _) =>
    {
        p.AgentDetected = agentDetected;
        p.HasChild = hasChild;
    });

    /// <summary>
    /// The pane the user is looking at (focused pane of the selected tab and workspace) and whether
    /// Shepherd Term is the active app. Focusing a pane that needs input acknowledges it (stops the workspace flash).
    /// </summary>
    public void SetFocus(string? paneId, bool appActive)
    {
        lock (_lock)
        {
            _focusedPaneId = paneId;
            _appActive = appActive;
            if (appActive && paneId != null && _panes.TryGetValue(paneId, out var p) && p.Attention)
                p.Acknowledged = true;
        }
    }

    /// <summary>The pane closed: forget it (a final None is published so aggregates update).</summary>
    public void RemovePane(string paneId)
    {
        PaneActivityInfo? previous = null;
        lock (_lock)
        {
            _panes.Remove(paneId);
            if (_published.Remove(paneId, out var info) && info != default)
                previous = info;
        }
        if (previous != null)
            StateChanged?.Invoke(paneId, default);
    }

    // ── State ───────────────────────────────────────────────────

    /// <summary>Last published state (as of the latest <see cref="Tick"/>); None for unknown panes.</summary>
    public PaneActivityInfo GetInfo(string paneId)
    {
        lock (_lock)
            return _published.GetValueOrDefault(paneId);
    }

    public PaneActivity GetState(string paneId) => GetInfo(paneId).State;

    /// <summary>Panes that currently have state (tests, diagnostics).</summary>
    public IReadOnlyCollection<string> KnownPanes
    {
        get { lock (_lock) return _panes.Keys.ToList(); }
    }

    /// <summary>
    /// Recomputes every pane and raises <see cref="StateChanged"/> for each one that changed.
    /// Cheap (O(panes)); call it from a 250–500 ms timer and after edge events.
    /// </summary>
    public void Tick()
    {
        List<(string Pane, PaneActivityInfo Info)>? changes = null;
        lock (_lock)
        {
            var now = _now();
            var options = _options();
            foreach (var (paneId, p) in _panes)
            {
                var info = new PaneActivityInfo(Compute(p, now, options), p.Acknowledged);
                if (info.State != PaneActivity.NeedsInput)
                    info = info with { Acknowledged = false };
                if (_published.GetValueOrDefault(paneId) == info)
                    continue;
                _published[paneId] = info;
                (changes ??= []).Add((paneId, info));
            }
        }

        if (changes == null)
            return;
        foreach (var (pane, info) in changes)
            StateChanged?.Invoke(pane, info);
    }

    private static PaneActivity Compute(PaneData p, DateTimeOffset now, PaneActivityOptions options)
    {
        if (p.Attention)
            return PaneActivity.NeedsInput;

        if (p.Explicit is { } reported)
        {
            var since = p.LastOutput is { } output && output > p.ExplicitAt ? output : p.ExplicitAt;
            if (now - since < options.ExplicitTimeout)
                return reported;
        }

        if (p.ProgressActive)
        {
            var since = p.LastOutput is { } output && output > p.ProgressAt ? output : p.ProgressAt;
            if (now - since < options.ExplicitTimeout)
                return PaneActivity.Working;
        }

        var isAgent = p.AgentSigns || p.AgentDetected;
        var recentOutput = p.LastOutput is { } last && now - last < options.WorkingWindow;
        // A child process with output is a weaker hint: it makes output count, but a pane without
        // agent signs never goes Idle (plain shells stay undecorated once quiet).
        if (recentOutput && (isAgent || p.HasChild))
            return PaneActivity.Working;
        return isAgent ? PaneActivity.Idle : PaneActivity.None;
    }

    /// <summary>Worst state wins: NeedsInput &gt; Working &gt; Idle &gt; None.</summary>
    public static PaneActivity Aggregate(IEnumerable<PaneActivity> states)
    {
        var worst = PaneActivity.None;
        foreach (var state in states)
        {
            if (state > worst)
                worst = state;
        }
        return worst;
    }

    /// <summary>"2 panes need you · 1 working · 1 idle" (empty when nothing has state).</summary>
    public static string Describe(int needsInput, int working, int idle)
    {
        var parts = new List<string>(3);
        if (needsInput > 0)
            parts.Add(needsInput == 1 ? "1 pane needs you" : $"{needsInput} panes need you");
        if (working > 0)
            parts.Add($"{working} working");
        if (idle > 0)
            parts.Add($"{idle} idle");
        return string.Join(" · ", parts);
    }

    /// <summary>Human name of a state (tooltips, screen readers).</summary>
    public static string Label(PaneActivity state) => state switch
    {
        PaneActivity.NeedsInput => "Needs you",
        PaneActivity.Working => "Working",
        PaneActivity.Idle => "Idle",
        _ => "",
    };

    // ── sterm state ──────────────────────────────────────────────

    /// <summary>
    /// Parses a <c>sterm state</c> value: working | idle | needs-input (needs_input, needsinput, input,
    /// attention) | clear (none, reset). <paramref name="state"/> is null for clear.
    /// </summary>
    public static bool TryParseReport(string? text, out PaneActivity? state)
    {
        state = null;
        switch (text?.Trim().ToLowerInvariant())
        {
            case "working" or "busy" or "running":
                state = PaneActivity.Working;
                return true;
            case "idle" or "done" or "stopped":
                state = PaneActivity.Idle;
                return true;
            case "needs-input" or "needs_input" or "needsinput" or "input" or "attention" or "waiting":
                state = PaneActivity.NeedsInput;
                return true;
            case "clear" or "none" or "reset":
                return true;
            default:
                return false;
        }
    }

    /// <summary>Canonical CLI spelling of a report.</summary>
    public static string ReportName(PaneActivity? state) => state switch
    {
        PaneActivity.Working => "working",
        PaneActivity.Idle => "idle",
        PaneActivity.NeedsInput => "needs-input",
        _ => "clear",
    };

    /// <summary>
    /// Pipe handler for <c>PANE.STATE</c> (<c>sterm state …</c>): args <c>state</c> and <c>paneId</c>
    /// (from STERM_PANE_ID). Records the report and publishes it right away. Returns the JSON reply.
    /// </summary>
    public string HandleStateCommand(IReadOnlyDictionary<string, string> args, Func<string, bool>? paneExists = null)
    {
        var raw = args.GetValueOrDefault("state");
        if (!TryParseReport(raw, out var state))
            return JsonSerializer.Serialize(new { error = $"Unknown state: {raw}. Use working, idle, needs-input or clear." });

        var paneId = args.GetValueOrDefault("paneId")?.Trim();
        if (string.IsNullOrEmpty(paneId))
            return JsonSerializer.Serialize(new { error = "No pane: run sterm state inside a Shepherd Term pane (STERM_PANE_ID)." });
        if (paneExists != null && !paneExists(paneId))
            return JsonSerializer.Serialize(new { error = $"Pane not found: {paneId}" });

        Report(paneId, state);
        Tick();
        return JsonSerializer.Serialize(new { ok = true, paneId, state = ReportName(state) });
    }
}
