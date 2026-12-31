using Avalonia.Input;

namespace ShepherdTerm.Avalonia.Views;

// SCRATCH (reverted before finishing): wires brief-B features so the app can be checked by hand.
public partial class MainWindow
{
    partial void InitializeFeatures() => InitSearch();

    partial void FeatureShortcut(Key key, bool primary, bool shift, bool alt, ref bool handled)
    {
        if (SearchShortcut(key, primary, shift, alt))
            handled = true;
        _ = SearchPaletteEntries();
        _ = BlocksPaletteEntries();
    }
}
