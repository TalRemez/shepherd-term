namespace ShepherdTerm.Core.Config;

/// <summary>
/// A user-defined highlight rule (Settings → Highlighting), stored in settings.json under
/// <c>customHighlightRules</c>. Compiled by <see cref="Terminal.HighlightRules.Build"/>; rules whose
/// pattern or color is invalid are skipped there (the Settings window rejects them on save).
/// </summary>
public class CustomHighlightRule
{
    /// <summary>.NET regular expression matched against each visible row.</summary>
    public string Pattern { get; set; } = "";
    /// <summary>Foreground color as <c>#RRGGBB</c>.</summary>
    public string Color { get; set; } = "#F472B6";
    public bool Bold { get; set; }
    public bool Enabled { get; set; } = true;
}
