using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Config;

/// <summary>
/// One button of the agent quick-key bar: a label, a key sequence in the whitelisted notation of
/// <see cref="Services.AgentQuickKeyParser"/> (<c>Ctrl+B</c>, <c>Ctrl+X Ctrl+S</c>, <c>Esc</c>,
/// <c>Shift+Tab</c>, <c>text:/compact Enter</c>) and an optional tooltip.
/// </summary>
public sealed class AgentQuickKey
{
    public string Label { get; set; } = "";
    public string Keys { get; set; } = "";
    /// <summary>What the key does in the agent (tooltip); empty = "Sends …".</summary>
    public string Description { get; set; } = "";

    public AgentQuickKey() { }

    public AgentQuickKey(string label, string keys, string description = "")
    {
        Label = label;
        Keys = keys;
        Description = description;
    }

    public AgentQuickKey Copy() => new(Label, Keys, Description);
}

// ── Agent quick keys ─────────────────────────────────────────
// On by default; missing keys in an older settings.json keep these defaults.
public partial class ShepherdSettings
{
    /// <summary>A slim button bar at the bottom of agent panes (Claude Code, Codex) that sends key chords.</summary>
    public bool AgentQuickKeysEnabled { get; set; } = true;

    /// <summary>Buttons for panes running Claude Code.</summary>
    public List<AgentQuickKey> ClaudeQuickKeys { get; set; } = DefaultClaudeQuickKeys();

    /// <summary>Buttons for panes running Codex (none by default: no bar).</summary>
    public List<AgentQuickKey> CodexQuickKeys { get; set; } = [];

    /// <summary>Claude Code's most useful keys that are awkward to reach (or eaten) elsewhere.</summary>
    public static List<AgentQuickKey> DefaultClaudeQuickKeys() =>
    [
        new("Ctrl+B", "Ctrl+B", "Move the running command or agent to the background"),
        new("Ctrl+X Ctrl+S", "Ctrl+X Ctrl+S", "Send now: send the queued messages and the draft without waiting for Claude to finish"),
        new("Esc", "Esc", "Interrupt Claude"),
        new("Shift+Tab", "Shift+Tab", "Cycle permission modes (default / accept edits / plan)"),
    ];

    /// <summary>The configured buttons for an agent ("claude", "codex"); empty for other agents.</summary>
    public IReadOnlyList<AgentQuickKey> QuickKeysFor(string? agent) => agent?.Trim().ToLowerInvariant() switch
    {
        AgentSessionInfo.Claude => ClaudeQuickKeys ?? [],
        AgentSessionInfo.Codex => CodexQuickKeys ?? [],
        _ => [],
    };
}
