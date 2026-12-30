using System.Collections.Concurrent;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services.Resume;

public enum PaneRestoreOutcome
{
    /// <summary>Not a pane restored from session.json (new split, duplicate, …): nothing to do.</summary>
    NotRestored,
    /// <summary>The daemon still had the pane's shell: reattached, nothing typed.</summary>
    Reattached,
    /// <summary>Fresh shell, agent known: banner + resume command pre-typed (or named in the banner).</summary>
    ResumePrepared,
    /// <summary>Fresh shell, no agent was running: banner only.</summary>
    ShellOnly,
}

/// <summary>
/// Restore after restart, per pane. Panes from session.json are registered with
/// <see cref="ExpectRestore"/>; when the pane's session comes up, <see cref="OnReattached"/> (the
/// daemon still had its shell) or <see cref="OnFreshShellAsync"/> (reboot / killed daemon: a new
/// shell in the saved folder) decides what happens, logs one line and, in resume mode, shows the
/// banner and pre-types the agent's resume command once the prompt is ready. Never presses Enter.
/// </summary>
public sealed class PaneRestoreService
{
    private sealed record Plan(string? WorkingDirectory, AgentSessionInfo? Agent);

    private readonly ConcurrentDictionary<string, Plan> _plans = new(StringComparer.Ordinal);
    private readonly RestoreLog _log;
    private readonly Func<ResumeOptions> _options;
    private readonly PaneAgentTracker _tracker;
    private readonly ResumeTimings _timings;

    public PaneRestoreService(RestoreLog log, Func<ResumeOptions> options, PaneAgentTracker tracker, ResumeTimings? timings = null)
    {
        _log = log;
        _options = options;
        _tracker = tracker;
        _timings = timings ?? new ResumeTimings();
    }

    public RestoreLog Log => _log;
    public PaneAgentTracker Tracker => _tracker;

    /// <summary>Resume mode was prepared for a pane (pane id, agent). Raised on the restore task's thread.</summary>
    public event Action<string, AgentSessionInfo>? ResumePrepared;

    /// <summary>The decision for one pane (pure).</summary>
    public static PaneRestoreOutcome Decide(bool restoredFromLayout, bool shellStillRunning, AgentSessionInfo? agent)
    {
        if (!restoredFromLayout) return PaneRestoreOutcome.NotRestored;
        if (shellStillRunning) return PaneRestoreOutcome.Reattached;
        return agent != null && ResumeCommandBuilder.Build(agent, new ResumeOptions()) != null
            ? PaneRestoreOutcome.ResumePrepared
            : PaneRestoreOutcome.ShellOnly;
    }

    /// <summary>Registers a pane restored from session.json, before its session is started.</summary>
    public void ExpectRestore(string paneId, PaneStateSnapshot? snapshot)
    {
        if (string.IsNullOrWhiteSpace(paneId)) return;
        var agent = snapshot?.AgentSession;
        if (agent != null && string.IsNullOrWhiteSpace(agent.Agent))
            agent = null;
        _plans[paneId] = new Plan(snapshot?.WorkingDirectory, agent?.Copy());
    }

    public bool IsExpected(string paneId) => _plans.ContainsKey(paneId);

    /// <summary>
    /// The saved agent of a pane whose session hasn't come up yet, so a save in that window keeps
    /// the record instead of dropping it.
    /// </summary>
    public AgentSessionInfo? PendingAgent(string paneId) =>
        _plans.TryGetValue(paneId, out var plan) ? plan.Agent?.Copy() : null;

    /// <summary>
    /// Where a restored pane's shell should start: the agent's folder when it still exists (Claude
    /// Code looks sessions up per project folder), else <paramref name="fallback"/>.
    /// </summary>
    public string? PreferredWorkingDirectory(string paneId, string? fallback)
    {
        if (_plans.TryGetValue(paneId, out var plan) && plan.Agent?.Cwd is { Length: > 0 } cwd)
        {
            try
            {
                if (Directory.Exists(cwd)) return cwd;
            }
            catch
            {
                // Fall back below.
            }
        }
        return fallback;
    }

    /// <summary>The daemon still had this pane's shell (agents keep running): nothing is typed.</summary>
    public PaneRestoreOutcome OnReattached(string paneId, bool shellRunning = true)
    {
        if (!_plans.TryRemove(paneId, out var plan))
            return PaneRestoreOutcome.NotRestored;
        // Same shell as before: a record that turns out idle means the agent has exited.
        _tracker.Seed(paneId, plan.Agent, sticky: false);
        _log.Reattached(paneId, shellRunning ? null : "shell=exited");
        return PaneRestoreOutcome.Reattached;
    }

    /// <summary>
    /// A new shell was started for <paramref name="pane"/>. For a restored pane, enters resume mode:
    /// logs the decision, then (in the background) waits for the prompt, shows the banner and
    /// pre-types the resume command.
    /// </summary>
    public async Task<PaneRestoreOutcome> OnFreshShellAsync(IResumePane pane, string? workingDirectory, long? promptBaseline = null, CancellationToken ct = default)
    {
        if (!_plans.TryRemove(pane.PaneId, out var plan))
            return PaneRestoreOutcome.NotRestored;

        try
        {
            var options = _options();
            var agent = plan.Agent;
            var command = ResumeCommandBuilder.Build(agent, options);
            var cwd = string.IsNullOrWhiteSpace(workingDirectory) ? plan.WorkingDirectory : workingDirectory;
            var outcome = agent != null && command != null ? PaneRestoreOutcome.ResumePrepared : PaneRestoreOutcome.ShellOnly;

            if (outcome == PaneRestoreOutcome.ResumePrepared)
            {
                // Keep offering it after another restart until it is resumed or the user moves on.
                _tracker.Seed(pane.PaneId, agent, sticky: true);
                _log.ResumePrepared(pane.PaneId, agent!.Agent, ResumeCommandBuilder.SafeSessionId(agent.SessionId),
                    ResumeCommandBuilder.WantsSkipPermissions(agent, options.SkipPermissions), options.PreTypeCommands);
                try { ResumePrepared?.Invoke(pane.PaneId, agent); } catch (Exception ex) { _log.Error(pane.PaneId, "resume event", ex); }
            }
            else
            {
                _log.ShellOnly(pane.PaneId);
            }

            bool preType = outcome == PaneRestoreOutcome.ResumePrepared && options.PreTypeCommands;
            var banner = options.ShowBanner ? RestoreBanner.Text(outcome == PaneRestoreOutcome.ResumePrepared ? agent : null, command, cwd, preType) : null;
            if (banner == null && !preType)
                return outcome;

            var result = await ResumeTyper.RunAsync(pane, preType ? command : null, banner, _timings, ct, promptBaseline).ConfigureAwait(false);
            if (result.Typed)
                _tracker.SetPromptBaseline(pane.PaneId, pane.PromptCount);
            if (result.Reason == PromptReadyReason.TimedOut)
                _log.Error(pane.PaneId, "resume", "shell prompt never became ready; nothing typed");
            return outcome;
        }
        catch (Exception ex)
        {
            _log.Error(pane.PaneId, "resume", ex);
            return PaneRestoreOutcome.ShellOnly;
        }
    }
}
