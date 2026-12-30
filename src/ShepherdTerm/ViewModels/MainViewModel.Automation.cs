using ShepherdTerm.Controls;
using ShepherdTerm.Core.Services.Automation;

namespace ShepherdTerm.ViewModels;

// Automation commands (sterm workspace create --preset, palette, search-all, focus, send).
public partial class MainViewModel
{
    private AutomationCommandHandler? _automation;

    /// <summary>Pipe handlers for the automation CLI commands (created on first use).</summary>
    private AutomationCommandHandler Automation =>
        _automation ??= new AutomationCommandHandler(new ShepherdTerm.Services.AutomationHost(this), LayoutPresets);

    /// <summary>The command palette's entries; set by the main window (palette items live there).</summary>
    public Func<IReadOnlyList<PaletteItem>>? PaletteItemsProvider { get; set; }

    /// <summary>Opens the Search-all panel with a query; set by the main window. False = not available.</summary>
    public Func<string, bool>? SearchAllOpener { get; set; }
}
