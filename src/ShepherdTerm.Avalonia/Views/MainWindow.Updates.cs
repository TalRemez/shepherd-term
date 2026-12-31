using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Avalonia.ViewModels;

namespace ShepherdTerm.Avalonia.Views;

// Update check: the banner in TopBannerHost and "Check for updates" (the WPF Help menu item; this
// window has no menu bar, so it's a palette entry).
public partial class MainWindow
{
    /// <summary>Starts the periodic update check once the window is open.</summary>
    private void UpdatesOnOpened() => UpdateHub.AttachWindow(this, TopBannerHost);

    internal IEnumerable<PaletteEntry> UpdatePaletteItems() =>
    [
        new("Check for updates", "Help", null, () => _ = UpdateHub.CheckNowAsync()),
    ];
}
