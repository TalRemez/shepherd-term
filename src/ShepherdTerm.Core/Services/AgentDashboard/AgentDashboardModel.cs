using System.Globalization;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services;

/// <summary>Everything the dashboard shows about one pane (gathered by the app from existing state).</summary>
public sealed record AgentDashboardPane
{
    public string PaneId { get; init; } = "";
    public string WorkspaceId { get; init; } = "";
    public string SurfaceId { get; init; } = "";
    public string WorkspaceName { get; init; } = "";
    public string PaneName { get; init; } = "";
    public PaneActivity State { get; init; }
    /// <summary>When the pane entered <see cref="State"/> (null = unknown, e.g. before the first change).</summary>
    public DateTimeOffset? StateSince { get; init; }
    /// <summary>"claude" / "codex" when known.</summary>
    public string? Agent { get; init; }
    public string? SessionId { get; init; }
    public string? Folder { get; init; }
    public string? GitBranch { get; init; }
    /// <summary>Last notification / question text (already cleaned and truncated).</summary>
    public string? LastMessage { get; init; }
    public bool TeamsQuestionPending { get; init; }
    /// <summary>The pane had an agent earlier (it may have exited since).</summary>
    public bool HadAgent { get; init; }
    /// <summary>Layout order (workspace, tab, pane), the last tie-breaker.</summary>
    public int Order { get; init; }
}

/// <summary>One dashboard row: the pane plus its display texts.</summary>
public sealed record AgentDashboardRow(
    AgentDashboardPane Pane,
    string Location,
    string AgentText,
    string DurationText,
    string? Details,
    string? LastMessage)
{
    public PaneActivity State => Pane.State;
    public string PaneId => Pane.PaneId;
    public bool TeamsQuestionPending => Pane.TeamsQuestionPending;
    public string StatusLabel => Pane.State == PaneActivity.None ? "No agent" : PaneActivityTracker.Label(Pane.State);
}

/// <summary>
/// The agent dashboard's pure logic: which panes are listed, their order (needs you first, the
/// longest waiting on top; then working; then idle; then panes whose agent exited), the duration
/// texts and the header counts. Clock and time zone are parameters so it is testable.
/// </summary>
public static class AgentDashboard
{
    /// <summary>Rows for every pane that has or had an agent, ordered.</summary>
    public static IReadOnlyList<AgentDashboardRow> Build(IEnumerable<AgentDashboardPane> panes, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        Order(panes.Where(IsAgentPane))
            .Select(p => ToRow(p, now, zone))
            .ToList();

    public static bool IsAgentPane(AgentDashboardPane pane) =>
        pane.State != PaneActivity.None || pane.HadAgent || !string.IsNullOrEmpty(pane.Agent);

    private static int Rank(PaneActivity state) => state switch
    {
        PaneActivity.NeedsInput => 0,
        PaneActivity.Working => 1,
        PaneActivity.Idle => 2,
        _ => 3,
    };

    /// <summary>
    /// Needs you (longest waiting first) → working (longest running first) → idle (most recent
    /// first) → no agent; unknown start times after known ones; then layout order.
    /// </summary>
    public static IEnumerable<AgentDashboardPane> Order(IEnumerable<AgentDashboardPane> panes) =>
        panes.OrderBy(p => Rank(p.State))
            .ThenBy(p => p.StateSince == null ? 1 : 0)
            .ThenBy(p => p.State is PaneActivity.NeedsInput or PaneActivity.Working
                ? p.StateSince?.UtcTicks ?? 0
                : -(p.StateSince?.UtcTicks ?? 0))
            .ThenBy(p => p.Order);

    public static AgentDashboardRow ToRow(AgentDashboardPane p, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        var location = string.IsNullOrWhiteSpace(p.WorkspaceName) ? p.PaneName : $"{p.WorkspaceName} / {p.PaneName}";
        var agent = string.IsNullOrEmpty(p.Agent) ? "Agent" : AgentTimelineText.RestoreBannerAgent(p.Agent);
        var session = AgentTimelineText.SessionPrefix(p.SessionId);
        var agentText = session == null ? agent : $"{agent} · {session}";
        var details = new[] { ShortFolder(p.Folder), string.IsNullOrWhiteSpace(p.GitBranch) ? null : "⎇ " + p.GitBranch }
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();
        return new AgentDashboardRow(p, location, agentText, DurationText(p.State, p.StateSince, now, zone),
            details.Count == 0 ? null : string.Join("  ", details), p.LastMessage);
    }

    /// <summary>"waiting for 3 min" / "working for 12 min" / "idle since 14:02" / "agent exited 14:30".</summary>
    public static string DurationText(PaneActivity state, DateTimeOffset? since, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        if (since is not { } start)
        {
            return state switch
            {
                PaneActivity.NeedsInput => "waiting",
                PaneActivity.Working => "working",
                PaneActivity.Idle => "idle",
                _ => "no agent running",
            };
        }
        var elapsed = now - start;
        var clock = TimeZoneInfo.ConvertTime(start, zone ?? TimeZoneInfo.Local);
        var at = clock.ToString(elapsed >= TimeSpan.FromDays(1) ? "MMM d HH:mm" : "HH:mm", CultureInfo.InvariantCulture);
        return state switch
        {
            PaneActivity.NeedsInput => "waiting for " + FormatDuration(elapsed),
            PaneActivity.Working => "working for " + FormatDuration(elapsed),
            PaneActivity.Idle => "idle since " + at,
            _ => "agent exited " + at,
        };
    }

    /// <summary>"&lt;1 min", "3 min", "1 h 5 min", "2 h", "1 d 4 h".</summary>
    public static string FormatDuration(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1))
            return "<1 min";
        if (span < TimeSpan.FromHours(1))
            return $"{(int)span.TotalMinutes} min";
        if (span < TimeSpan.FromDays(1))
            return span.Minutes == 0 ? $"{(int)span.TotalHours} h" : $"{(int)span.TotalHours} h {span.Minutes} min";
        return span.Hours == 0 ? $"{(int)span.TotalDays} d" : $"{(int)span.TotalDays} d {span.Hours} h";
    }

    /// <summary>"2 need you · 3 working · 1 idle" ("No agents" when nothing is running or waiting).</summary>
    public static string HeaderText(IEnumerable<AgentDashboardRow> rows)
    {
        int needs = 0, working = 0, idle = 0;
        foreach (var row in rows)
        {
            switch (row.State)
            {
                case PaneActivity.NeedsInput: needs++; break;
                case PaneActivity.Working: working++; break;
                case PaneActivity.Idle: idle++; break;
            }
        }
        var parts = new List<string>(3);
        if (needs > 0) parts.Add($"{needs} need you");
        if (working > 0) parts.Add($"{working} working");
        if (idle > 0) parts.Add($"{idle} idle");
        return parts.Count == 0 ? "No agents running" : string.Join(" · ", parts);
    }

    /// <summary>The last two segments of a folder ("…\src\ShepherdTerm").</summary>
    public static string? ShortFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return null;
        var trimmed = folder.Trim().TrimEnd('\\', '/');
        var parts = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 2 ? trimmed : "…\\" + string.Join("\\", parts[^2..]);
    }

    /// <summary>Same folder, ignoring case and trailing separators (for the workspace's git branch).</summary>
    public static bool SameFolder(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && string.Equals(a.Trim().TrimEnd('\\', '/'), b.Trim().TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The agent session to show for a pane: "claude"/"codex" and its id (null when unknown).</summary>
    public static (string? Agent, string? SessionId) AgentOf(AgentSessionInfo? info) =>
        info == null || string.IsNullOrEmpty(info.Agent) ? (null, null) : (info.Agent, info.SessionId);
}
