using System.Collections.Concurrent;
using Cmux.Core.Models;

namespace Cmux.Core.Services.Resume;

/// <summary>Where the agent session running in a pane comes from (hook records, process detection).</summary>
public interface IPaneAgentSessionSource
{
    AgentSessionInfo? Get(string paneId);
}

/// <summary>
/// The agent each pane runs, as seen by periodic process detection (<see cref="Observe"/>), plus
/// records restored from session.json (<see cref="Seed"/>). Thread-safe.
/// <para>
/// A record seen live (detected, or seeded for a reattached pane whose shell is the same) is dropped
/// once the shell is idle again: the agent exited. A record restored into a fresh shell (resume
/// mode, <c>sticky</c>) survives idle shells, so an un-resumed agent is offered again after another
/// restart, until the agent is seen running or the user has run other commands in the pane
/// (two more prompts after the resume command was typed).
/// </para>
/// </summary>
public sealed class PaneAgentTracker : IPaneAgentSessionSource
{
    private sealed record Entry(AgentSessionInfo Info, bool Sticky, long? PromptBaseline);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _idleSince = new(StringComparer.Ordinal);

    /// <summary>Prompts drawn after the resume command was typed that mean "the user moved on".</summary>
    public const int PromptsToForgetSticky = 2;

    public AgentSessionInfo? Get(string paneId) =>
        _entries.TryGetValue(paneId, out var e) ? e.Info.Clone() : null;

    /// <summary>When detection last found the pane's shell idle (no agent), if it is idle now.</summary>
    public DateTimeOffset? IdleSince(string paneId) =>
        _idleSince.TryGetValue(paneId, out var t) ? t : null;

    /// <summary>Restores a persisted record. <paramref name="sticky"/>: the pane got a fresh shell (resume mode).</summary>
    public void Seed(string paneId, AgentSessionInfo? info, bool sticky)
    {
        if (info == null || string.IsNullOrWhiteSpace(info.Agent))
            return;
        _entries[paneId] = new Entry(info.Clone(), sticky, null);
    }

    /// <summary>The resume command was typed while the pane had drawn <paramref name="promptCount"/> prompts.</summary>
    public void SetPromptBaseline(string paneId, long promptCount)
    {
        if (_entries.TryGetValue(paneId, out var e) && e.Sticky)
            _entries[paneId] = e with { PromptBaseline = promptCount };
    }

    public void Remove(string paneId)
    {
        _entries.TryRemove(paneId, out _);
        _idleSince.TryRemove(paneId, out _);
    }

    /// <summary>Applies one detection result for a pane.</summary>
    public void Observe(string paneId, AgentDetection detection, string? shellCwd, long promptCount, DateTimeOffset now)
    {
        switch (detection.State)
        {
            case PaneProcessState.Agent when detection.Launch != null:
            {
                _idleSince.TryRemove(paneId, out _);
                _entries.TryGetValue(paneId, out var existing);
                var launch = detection.Launch;
                bool sameAgent = existing != null && existing.Info.Agent == launch.Agent;
                // A restored (sticky) id only carries over when the command line says so: plain
                // `claude` after a restart is a new conversation.
                var sessionId = launch.SessionId
                                ?? (sameAgent && !existing!.Sticky ? existing.Info.SessionId : null);
                var cwd = sameAgent && !existing!.Sticky ? existing.Info.Cwd ?? shellCwd : shellCwd;
                _entries[paneId] = new Entry(new AgentSessionInfo
                {
                    Agent = launch.Agent,
                    SessionId = sessionId,
                    Cwd = cwd,
                    UpdatedAt = now,
                    LaunchArgs = launch.LaunchArgs,
                }, Sticky: false, PromptBaseline: null);
                break;
            }
            case PaneProcessState.Idle:
            {
                _idleSince.TryAdd(paneId, now);
                if (!_entries.TryGetValue(paneId, out var e))
                    break;
                if (!e.Sticky)
                    _entries.TryRemove(paneId, out _);
                else if (e.PromptBaseline is long baseline && promptCount >= baseline + PromptsToForgetSticky)
                    _entries.TryRemove(paneId, out _);
                break;
            }
            case PaneProcessState.Other:
                _idleSince.TryRemove(paneId, out _);
                break;
        }
    }
}

/// <summary>
/// Combines a primary source (Claude Code hook records: exact session ids) with process detection
/// (agent kind, launch flags, "the agent exited"). Same agent: the hook record, completed with the
/// detected flags/cwd. Different agents: the newer one. A hook record older than the moment the
/// shell went idle is stale (the agent has exited) and is ignored.
/// </summary>
public sealed class CompositeAgentSessionSource(Func<IPaneAgentSessionSource?> primary, PaneAgentTracker tracker) : IPaneAgentSessionSource
{
    public AgentSessionInfo? Get(string paneId)
    {
        AgentSessionInfo? hook = null;
        try { hook = primary()?.Get(paneId); }
        catch { /* a broken hook store must not break persistence */ }
        var detected = tracker.Get(paneId);

        if (hook != null && string.IsNullOrWhiteSpace(hook.Agent))
            hook = null;
        if (hook != null && tracker.IdleSince(paneId) is { } idle && hook.UpdatedAt < idle)
            hook = null;

        if (hook == null) return detected;
        if (detected == null) return hook.Clone();

        if (string.Equals(hook.Agent, detected.Agent, StringComparison.OrdinalIgnoreCase))
        {
            var merged = hook.Clone();
            merged.SessionId ??= detected.SessionId;
            merged.Cwd ??= detected.Cwd;
            merged.LaunchArgs ??= detected.LaunchArgs;
            return merged;
        }

        return hook.UpdatedAt >= detected.UpdatedAt ? hook.Clone() : detected;
    }
}
