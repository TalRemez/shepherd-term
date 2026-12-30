using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Core.Config;

// ── Command blocks & file links ──────────────────────────────
// Everything is on by default; missing keys in an older settings.json keep these defaults.
public partial class ShepherdSettings
{
    /// <summary>Warp-style command blocks from shell-integration marks (OSC 133): gutter, hover toolbar, Ctrl+Shift+Up/Down.</summary>
    public bool CommandBlocksEnabled { get; set; } = true;
    /// <summary>Left gutter with ✓ / ✗ + exit code per command.</summary>
    public bool CommandBlockGutter { get; set; } = true;
    /// <summary>While scrolled back into a command's output, pin its command line at the top of the pane.</summary>
    public bool CommandBlockStickyHeader { get; set; } = true;
    /// <summary>Allow collapsing a command's output (render-only, for commands already scrolled into history).</summary>
    public bool CommandBlockCollapse { get; set; } = true;

    /// <summary>Ctrl+hover / Ctrl+click on file paths (C:\…, /c/…, src/foo.cs:12:5, Foo.cs(12,5)).</summary>
    public bool FileLinksEnabled { get; set; } = true;
    /// <summary>Opener for file links: Auto, VSCode, Cursor, System or Custom (see <see cref="FileOpenerModes"/>).</summary>
    public string FileLinkOpener { get; set; } = FileOpenerModes.Auto;
    /// <summary>Custom opener: an executable plus arguments with {file} {line} {col}, e.g. <c>notepad++.exe -n{line} {file}</c>.</summary>
    public string FileLinkCustomCommand { get; set; } = "";
}
