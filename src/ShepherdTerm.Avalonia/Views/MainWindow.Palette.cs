using Avalonia.Input;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Avalonia.Views;

// Command palette (Ctrl/Cmd+Shift+P): the overlay, the entry registry other features add to, and the
// core entries (same labels as the WPF palette, so `sterm palette run "<label>"` scripts keep working).
public partial class MainWindow
{
    private readonly PaletteRegistry _palette = new();
    private CommandPalette? _paletteControl;

    /// <summary>Adds palette entries (evaluated each time the palette opens or the CLI lists/runs entries).</summary>
    public void AddPaletteSource(Func<IEnumerable<PaletteEntry>> source) => _palette.Add(source);

    /// <summary>Every palette entry, first source first; duplicate labels keep the first.</summary>
    public IReadOnlyList<PaletteEntry> BuildPaletteItems() => _palette.Build();

    internal CommandPalette Palette => _paletteControl ??= CreatePalette();

    /// <summary>Wire-up (coordinator: call from InitializeFeatures).</summary>
    private void InitPalette()
    {
        AddPaletteSource(CorePaletteEntries);
        ViewModel.PaletteItemsProvider = BuildPaletteItems;
        _ = Palette;
    }

    private CommandPalette CreatePalette()
    {
        var palette = new CommandPalette();
        palette.Closed += FocusCurrentTerminal;
        OverlayHost.Children.Add(palette);
        return palette;
    }

    public void TogglePalette()
    {
        if (Palette.IsOpen)
            Palette.Hide();
        else
            Palette.Show(BuildPaletteItems());
    }

    /// <summary>Ctrl/Cmd+Shift+P (coordinator: call from FeatureShortcut).</summary>
    private bool PaletteShortcut(Key key, bool primary, bool shift, bool alt)
    {
        if (primary && shift && !alt && key == Key.P)
        {
            TogglePalette();
            return true;
        }
        if (key == Key.Escape && _paletteControl is { IsOpen: true })
        {
            _paletteControl.Hide();
            return true;
        }
        return false;
    }

    /// <summary>Gives the keyboard back to the focused pane's terminal (after the palette or an overlay closes).</summary>
    internal void FocusCurrentTerminal()
    {
        var surface = ViewModel.SelectedWorkspace?.SelectedSurface;
        if (surface?.FocusedPaneId is { } paneId && SplitHost.TerminalFor(paneId) is { } terminal)
            Dispatcher.UIThread.Post(() => terminal.Focus(), DispatcherPriority.Input);
    }

    private IEnumerable<PaletteEntry> CorePaletteEntries()
    {
        static string L(string key, bool shift = false, bool alt = false) => Shortcuts.Label(key, shift, alt);
        var vm = ViewModel;
        SurfaceViewModel? Surface() => vm.SelectedWorkspace?.SelectedSurface;
        return
        [
            new("New Workspace", "Workspace", L("N"), vm.CreateNewWorkspace),
            new("Close Workspace", "Workspace", L("W", shift: true), () => vm.CloseWorkspace(vm.SelectedWorkspace)),
            new("Rename Workspace", "Workspace", L("R", shift: true), () => _ = RenameWorkspaceAsync()),
            new("Next Workspace", "Workspace", null, vm.NextWorkspace),
            new("Previous Workspace", "Workspace", null, vm.PreviousWorkspace),
            new("New Surface", "Surface", L("T"), () => vm.SelectedWorkspace?.CreateNewSurface()),
            new("Close Surface", "Surface", null, () => { if (Surface() is { } s) vm.SelectedWorkspace?.CloseSurface(s); }),
            new("Rename Surface", "Surface", null, () => _ = RenameSurfaceAsync()),
            new("Next Surface", "Surface", L("Tab"), () => vm.SelectedWorkspace?.NextSurface()),
            new("Previous Surface", "Surface", L("Tab", shift: true), () => vm.SelectedWorkspace?.PreviousSurface()),
            new("Split Right", "Pane", L("D"), () => Surface()?.SplitRight()),
            new("Split Down", "Pane", L("D", shift: true), () => Surface()?.SplitDown()),
            new("Close Pane", "Pane", L("W"), () => Surface()?.ClosePane()),
            new("Zoom Pane", "Pane", L("Z", shift: true), () => Surface()?.ToggleZoom()),
            new("Focus Next Pane", "Pane", Shortcuts.IsMac ? "⌥⌘→" : "Ctrl+Alt+Right", () => Surface()?.FocusNextPane()),
            new("Focus Previous Pane", "Pane", Shortcuts.IsMac ? "⌥⌘←" : "Ctrl+Alt+Left", () => Surface()?.FocusPreviousPane()),
            new("Equalize Panes", "Pane", null, () => Surface()?.EqualizePanes()),
            new("Layout: 2 Columns", "Layout", null, () => ApplyLayout(SplitNode.CreateColumns(2))),
            new("Layout: 3 Columns", "Layout", null, () => ApplyLayout(SplitNode.CreateColumns(3))),
            new("Layout: Grid 2x2", "Layout", null, () => ApplyLayout(SplitNode.CreateGrid())),
            new("Layout: Main + Stack", "Layout", null, () => ApplyLayout(SplitNode.CreateMainStack())),
            new("Toggle Sidebar", "View", L("B"), vm.ToggleSidebar),
            new("Notifications", "View", L("I"), vm.ToggleNotificationPanel),
            new("Jump to Latest Unread", "View", L("U", shift: true), vm.JumpToLatestUnread),
            new("Mark All Notifications Read", "View", null, vm.MarkAllNotificationsRead),
            new("Test Notification", "View", null, ShowTestNotification),
            new("Settings", "App", L(","), () => _ = OpenSettingsAsync()),
            new("Keyboard Shortcuts", "App", null, OpenShortcutsWindow),
            new("About Shepherd Term", "App", null, OpenAboutWindow),
            new("Open Command Logs", "Logs", L("L", shift: true), OpenLogsWindow),
            new("Open Session Vault", "Logs", L("V", shift: true), OpenSessionVault),
            new("Open Command History", "History", L("H", alt: true), OpenCommandHistoryPicker),
            new("Insert Last Command", "History", L("H", shift: true), InsertLastCommandFromHistory),
            new("Snippets", "History", null, ToggleSnippetPicker),
        ];
    }

    private async Task RenameSurfaceAsync()
    {
        if (ViewModel.SelectedWorkspace?.SelectedSurface is { } surface
            && await TextPrompt.ShowAsync(this, "Rename Tab", "Tab name:", surface.Name) is { Length: > 0 } name)
            surface.Name = name;
    }

    private void ShowTestNotification()
    {
        var workspace = ViewModel.SelectedWorkspace;
        var surface = workspace?.SelectedSurface;
        ViewModel.Notifications.AddNotification(
            workspace?.Workspace.Id ?? "",
            surface?.Surface.Id ?? "",
            surface?.FocusedPaneId,
            "Shepherd Term test",
            "Notification check",
            "If you see this in the panel, notifications are working.",
            NotificationSource.Cli);
    }
}
