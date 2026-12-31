namespace ShepherdTerm.Core.Config;

// ── macOS keyboard (Avalonia app) ───────────────────────────────
public partial class ShepherdSettings
{
    /// <summary>
    /// macOS: the Option key works as Meta (Option+key sends ESC and the key's own character, as
    /// xterm's metaSendsEscape / Terminal.app's "Use Option as Meta key"), so shell and editor
    /// bindings like Option+B / Option+F work. Off: Option types characters (Option+F = ƒ, dead
    /// keys such as Option+E then E = é). Ignored on Windows/Linux and by the WPF app.
    /// </summary>
    public bool OptionAsMeta { get; set; } = true;
}
