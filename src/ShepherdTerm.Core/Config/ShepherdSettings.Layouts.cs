namespace ShepherdTerm.Core.Config;

// ── Layout presets ──────────────────────────────────────────────
public partial class ShepherdSettings
{
    /// <summary>
    /// Name of the layout preset new workspaces start from ("" = a single pane, the default).
    /// Presets live in <c>%LOCALAPPDATA%\ShepherdTerm\layouts</c> (see <c>LayoutPresetStore</c>).
    /// </summary>
    public string DefaultLayoutPreset { get; set; } = "";
}
