namespace ShepherdTerm.Core.Config;

/// <summary>Agent status colors (#AARRGGBB).</summary>
public sealed record AgentStatusColorSet(string Working, string Idle, string NeedsInput);

/// <summary>
/// Status color presets. The default is what the user picked (working blue, idle black, needs-you
/// red); the color-blind friendly preset swaps red for yellow and black for grey, because red reads
/// as dark for protan/deutan users, close to the black idle. Colors are never the only cue: the
/// badges also carry a glyph and needs-you pulses in brightness.
/// </summary>
public static class AgentStatusColors
{
    public const string DefaultPreset = "Default";
    public const string ColorBlindPreset = "ColorBlind";
    public const string CustomPreset = "Custom";

    public static AgentStatusColorSet Default { get; } = new("#FF3B82F6", "#FF111827", "#FFEF4444");
    public static AgentStatusColorSet ColorBlind { get; } = new("#FF3B82F6", "#FF9CA3AF", "#FFFACC15");

    /// <summary>Outline around the idle dot so a black dot stays visible on the dark UI.</summary>
    public const string IdleOutline = "#FF374151";

    /// <summary>Preset names with their labels, in Settings order.</summary>
    public static IReadOnlyList<(string Name, string Label)> Presets { get; } =
    [
        (DefaultPreset, "Default (blue / black / red)"),
        (ColorBlindPreset, "Color-blind friendly (blue / grey / yellow)"),
        (CustomPreset, "Custom"),
    ];

    /// <summary>The colors of a preset; null for Custom / unknown names.</summary>
    public static AgentStatusColorSet? ForPreset(string? name) => name switch
    {
        DefaultPreset => Default,
        ColorBlindPreset => ColorBlind,
        _ => null,
    };

    /// <summary>The effective colors: the preset's, or the individual colors for Custom.</summary>
    public static AgentStatusColorSet Resolve(ShepherdSettings settings) =>
        ForPreset(settings.AgentStatusPreset)
        ?? new AgentStatusColorSet(
            Valid(settings.AgentStatusWorkingColor) ?? Default.Working,
            Valid(settings.AgentStatusIdleColor) ?? Default.Idle,
            Valid(settings.AgentStatusNeedsInputColor) ?? Default.NeedsInput);

    private static string? Valid(string? hex) =>
        hex != null && TerminalThemes.TryParseHexColor(hex.Length == 7 ? "#FF" + hex[1..] : hex, out _)
            ? (hex.Length == 7 ? "#FF" + hex[1..] : hex)
            : null;
}
