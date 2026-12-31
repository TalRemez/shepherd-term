using Avalonia.Input;
using ShepherdTerm.Avalonia.ViewModels;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// The one place the feature partials (MainWindow.Dashboard/Notifications/Updates/…) are wired into
/// the window's lifecycle, shortcuts and menus. A partial method can only have one implementation,
/// so features expose Init*/…OnOpened/…Shortcut members and this file calls them in order.
/// </summary>
public partial class MainWindow
{
    partial void InitializeFeatures()
    {
        InitPalette();      // first: the others add palette sources
        InitLayouts();
        InitSettings();
        InitWindows();
        InitDashboard();
        InitAgentChat();
        InitNotifications();
        InitSearch();
        InitMacMenu();      // macOS menu bar (no-op elsewhere)
        InitTabs();
        AddPaletteSource(FeaturePaletteItems);
    }

    partial void FeaturesOnOpened()
    {
        UpdatesOnOpened();
    }

    partial void FeatureShortcut(Key key, bool primary, bool shift, bool alt, ref bool handled)
    {
        if (!handled) handled = PaletteShortcut(key, primary, shift, alt);
        if (!handled) handled = SettingsShortcut(key, primary, shift, alt);
        if (!handled) handled = WindowsShortcut(key, primary, shift, alt);
        if (!handled) handled = DashboardShortcut(key, primary, shift, alt);
        if (!handled) handled = AgentChatShortcut(key, primary, shift, alt);
        if (!handled) handled = SearchShortcut(key, primary, shift, alt);
    }

    partial void ExtendWorkspaceMenu(WorkspaceViewModel workspace, List<object> items)
    {
        ExtendSidebarWorkspaceMenu(workspace, items);
        ExtendLayoutsWorkspaceMenu(workspace, items);
    }

    /// <summary>Command palette entries contributed by the features.</summary>
    private IEnumerable<PaletteEntry> FeaturePaletteItems() =>
        DashboardPaletteItems().Concat(AgentChatPaletteItems()).Concat(QuickKeyPaletteItems()).Concat(UpdatePaletteItems())
            .Concat(SearchPaletteEntries()).Concat(BlocksPaletteEntries());
}
