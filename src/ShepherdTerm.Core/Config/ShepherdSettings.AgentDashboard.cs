namespace ShepherdTerm.Core.Config;

/// <summary>Agent dashboard and per-pane agent timeline settings (on by default; missing keys keep these).</summary>
public partial class ShepherdSettings
{
    /// <summary>Show the agent dashboard button in the toolbar (the shortcut and command palette always work).</summary>
    public bool AgentDashboardButton { get; set; } = true;
    /// <summary>Append timeline events to <c>%LOCALAPPDATA%\ShepherdTerm\logs\agent-timeline\&lt;date&gt;.jsonl</c>.</summary>
    public bool AgentTimelinePersist { get; set; } = true;
    /// <summary>Days of timeline files to keep (0 = keep forever).</summary>
    public int AgentTimelineRetentionDays { get; set; } = 14;
}
