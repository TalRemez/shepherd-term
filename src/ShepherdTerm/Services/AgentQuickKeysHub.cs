using System.Windows;
using System.Windows.Threading;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Services;

/// <summary>
/// App glue for the agent quick-key bar: which agent runs in each pane (<see cref="PaneAgentPresence"/>,
/// fed by <see cref="PaneActivityHub"/> and <see cref="PaneResume"/>), the panes where the user hid the
/// bar ("Show Quick Keys"), and the parsed buttons per agent from Settings. <see cref="PaneChanged"/>
/// fires on the UI thread.
/// </summary>
public static class AgentQuickKeysHub
{
    private static readonly HashSet<string> HiddenPanes = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, IReadOnlyList<AgentQuickKeyButton>> ButtonCache = new(StringComparer.OrdinalIgnoreCase);
    private static bool _settingsHooked;

    public static PaneAgentPresence Presence { get; } = CreatePresence();

    /// <summary>A pane's bar may have to change (UI thread). Empty pane id = every pane (settings changed).</summary>
    public static event Action<string>? PaneChanged;

    private static PaneAgentPresence CreatePresence()
    {
        var presence = new PaneAgentPresence();
        // Raised on read threads (prompt marker), the pipe handler and scan threads.
        presence.Changed += (pane, _) => Post(() => PaneChanged?.Invoke(pane));
        return presence;
    }

    private static void Post(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
            return;
        if (dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(DispatcherPriority.Background, action);
    }

    private static void EnsureSettingsHook()
    {
        if (_settingsHooked)
            return;
        _settingsHooked = true;
        SettingsService.SettingsChanged += () => Post(() =>
        {
            ButtonCache.Clear();
            PaneChanged?.Invoke("");
        });
    }

    /// <summary>The agent running in the pane ("claude", "codex"), or null.</summary>
    public static string? AgentFor(string paneId) => Presence.Get(paneId);

    /// <summary>The bar's buttons for the pane: none when the feature is off, the user hid it, or no agent with keys runs. UI thread.</summary>
    public static IReadOnlyList<AgentQuickKeyButton> ButtonsFor(string paneId)
    {
        EnsureSettingsHook();
        var settings = SettingsService.Current;
        if (!settings.AgentQuickKeysEnabled || HiddenPanes.Contains(paneId) || AgentFor(paneId) is not { } agent)
            return [];
        if (!ButtonCache.TryGetValue(agent, out var buttons))
            ButtonCache[agent] = buttons = AgentQuickKeyParser.BuildButtons(settings.QuickKeysFor(agent));
        return buttons;
    }

    /// <summary>"Claude" / "Codex" for the bar's label.</summary>
    public static string? AgentLabel(string paneId) => AgentFor(paneId) switch
    {
        null => null,
        "claude" => "Claude",
        "codex" => "Codex",
        var other => char.ToUpperInvariant(other[0]) + other[1..],
    };

    /// <summary>
    /// The pane menu / palette item state: null = no item (feature off or no agent with keys),
    /// else whether the bar is shown for the pane. UI thread.
    /// </summary>
    public static bool? MenuState(string paneId)
    {
        var settings = SettingsService.Current;
        if (!settings.AgentQuickKeysEnabled || AgentFor(paneId) is not { } agent || settings.QuickKeysFor(agent).Count == 0)
            return null;
        return !HiddenPanes.Contains(paneId);
    }

    public static bool IsHidden(string paneId) => HiddenPanes.Contains(paneId);

    /// <summary>"Show Quick Keys" for one pane (pane menu, palette). UI thread.</summary>
    public static void Toggle(string paneId)
    {
        if (!HiddenPanes.Remove(paneId))
            HiddenPanes.Add(paneId);
        PaneChanged?.Invoke(paneId);
    }

    // ── Signals (any thread) ─────────────────────────────────────

    /// <summary>A <c>PANE.HOOK</c> call for a pane of this Shepherd Term.</summary>
    public static void OnHook(IReadOnlyDictionary<string, string> args)
    {
        var pane = args.GetValueOrDefault("paneId")?.Trim();
        if (string.IsNullOrEmpty(pane))
            return;
        Presence.OnHook(pane, args.GetValueOrDefault("agent"), args.GetValueOrDefault("event"));
    }

    public static void OnPaneClosed(string paneId)
    {
        Presence.Remove(paneId);
        Post(() => HiddenPanes.Remove(paneId));
    }
}
