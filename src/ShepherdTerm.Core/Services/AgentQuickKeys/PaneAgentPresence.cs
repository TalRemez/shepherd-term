using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// Which agent ("claude", "codex", …) runs in each pane right now, for the quick-key bar. Fed by the
/// signals the status tracker already uses: Claude Code / Codex hooks (<c>sterm hook</c>: any event
/// but SessionEnd = running), the two process scans (an agent process under the shell), and the
/// agent-gone signals (hook SessionEnd, a shell prompt marker, an idle shell). Thread-safe and
/// clock-injectable; <see cref="Changed"/> is raised outside the lock, on the caller's thread, only
/// when a pane's agent actually changes.
/// </summary>
public sealed class PaneAgentPresence
{
    private enum Source { Hook, Process }

    private sealed record Entry(string Agent, Source Source, DateTimeOffset At);

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _panes = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _now;

    public PaneAgentPresence(Func<DateTimeOffset>? utcNow = null) => _now = utcNow ?? (() => DateTimeOffset.UtcNow);

    /// <summary>A pane's agent changed: (paneId, agent or null when none).</summary>
    public event Action<string, string?>? Changed;

    /// <summary>The agent running in the pane, or null.</summary>
    public string? Get(string paneId)
    {
        lock (_lock)
            return _panes.TryGetValue(paneId, out var e) ? e.Agent : null;
    }

    /// <summary>
    /// A hook event from the pane (<c>PANE.HOOK</c>). SessionEnd means the agent exited; every other
    /// event means it runs.
    /// </summary>
    public void OnHook(string paneId, string? agent, string? eventName)
    {
        if (string.Equals(eventName?.Trim(), "SessionEnd", StringComparison.OrdinalIgnoreCase))
        {
            Clear(paneId, _ => true);
            return;
        }
        Set(paneId, Normalize(agent) ?? AgentSessionInfo.Claude, Source.Hook);
    }

    /// <summary>A process scan found <paramref name="agent"/> running under the pane's shell.</summary>
    public void OnAgentProcess(string paneId, string agent)
    {
        if (Normalize(agent) is { } name)
            Set(paneId, name, Source.Process);
    }

    /// <summary>
    /// A process scan found no child process under the shell: whatever ran has exited. Ignored when a
    /// newer positive signal arrived after the scan's snapshot (<paramref name="observedAt"/>).
    /// </summary>
    public void OnShellIdle(string paneId, DateTimeOffset observedAt) =>
        Clear(paneId, e => e.At <= observedAt);

    /// <summary>
    /// A process scan found other programs but no agent under the shell. Only drops an agent the
    /// scans found themselves: a hook-reported agent may run where the scan can't see it.
    /// </summary>
    public void OnNoAgentProcess(string paneId, DateTimeOffset observedAt) =>
        Clear(paneId, e => e.Source == Source.Process && e.At <= observedAt);

    /// <summary>The shell drew its prompt (OSC 133;A / 633;A / 9;12 / 9;9): the agent exited.</summary>
    public void OnPromptDrawn(string paneId) => Clear(paneId, _ => true);

    /// <summary>The pane closed.</summary>
    public void Remove(string paneId) => Clear(paneId, _ => true);

    private void Set(string paneId, string agent, Source source)
    {
        if (string.IsNullOrEmpty(paneId))
            return;
        bool changed;
        lock (_lock)
        {
            changed = !_panes.TryGetValue(paneId, out var existing) || existing.Agent != agent;
            _panes[paneId] = new Entry(agent, source, _now());
        }
        if (changed)
            Changed?.Invoke(paneId, agent);
    }

    private void Clear(string paneId, Func<Entry, bool> when)
    {
        if (string.IsNullOrEmpty(paneId))
            return;
        lock (_lock)
        {
            if (!_panes.TryGetValue(paneId, out var e) || !when(e))
                return;
            _panes.Remove(paneId);
        }
        Changed?.Invoke(paneId, null);
    }

    /// <summary>"Claude" → "claude"; empty → null.</summary>
    public static string? Normalize(string? agent)
    {
        var a = agent?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(a) ? null : a;
    }

    /// <summary>The agent name for a detected process type ("claude", "codex", …), or null for none.</summary>
    public static string? AgentName(AgentType type) => type switch
    {
        AgentType.None => null,
        AgentType.ClaudeCode => AgentSessionInfo.Claude,
        AgentType.Codex => AgentSessionInfo.Codex,
        _ => type.ToString().ToLowerInvariant(),
    };
}
