namespace Cmux.Core.Config;

// ── Layout presets ──────────────────────────────────────────────
public partial class CmuxSettings
{
    /// <summary>
    /// Name of the layout preset new workspaces start from ("" = a single pane, the default).
    /// Presets live in <c>%LOCALAPPDATA%\cmux\layouts</c> (see <c>LayoutPresetStore</c>).
    /// </summary>
    public string DefaultLayoutPreset { get; set; } = "";
}
