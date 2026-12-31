using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Avalonia.ViewModels;

namespace ShepherdTerm.Avalonia.Views;

// Command-palette actions for command blocks (port of the WPF MainWindow.Blocks; the terminal side
// is TerminalView.Blocks.cs).
public partial class MainWindow
{
    /// <summary>Command palette entries for command blocks (the palette owner adds them to its list).</summary>
    private IEnumerable<PaletteEntry> BlocksPaletteEntries() =>
    [
        new PaletteEntry("Copy Last Command Output", "Terminal", null, CopyLastCommandOutput),
        new PaletteEntry("Previous Command Block", "Terminal", Shortcuts.Label("Up", shift: true), () => FocusedTerminal()?.NavigateBlocks(-1)),
        new PaletteEntry("Next Command Block", "Terminal", Shortcuts.Label("Down", shift: true), () => FocusedTerminal()?.NavigateBlocks(1)),
    ];

    /// <summary>Copies the output of the focused pane's most recent finished command.</summary>
    private void CopyLastCommandOutput() => FocusedTerminal()?.CopyLastCommandOutput();
}
