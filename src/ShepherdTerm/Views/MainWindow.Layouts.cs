using System.Windows;
using ShepherdTerm.Controls;
using ShepherdTerm.ViewModels;

namespace ShepherdTerm.Views;

// Layout presets (save / new workspace from preset / manage) and the palette entries of the
// session features (search all panes, presets).
public partial class MainWindow
{
    private static string Glyph(int code) => ((char)code).ToString();

    private List<PaletteItem> SessionFeaturePaletteItems() =>
    [
        new() { Id = "search-all-panes", Label = "Search all panes", Icon = Glyph(0xE721), Shortcut = "Ctrl+Alt+F", Category = "View", Execute = ToggleSearchAll },
        new() { Id = "layout-save-preset", Label = "Save layout as preset…", Icon = Glyph(0xE74E), Category = "Layout", Execute = () => SaveLayoutAsPreset(ViewModel.SelectedWorkspace) },
        new() { Id = "layout-new-from-preset", Label = "New workspace from preset…", Icon = Glyph(0xE710), Category = "Layout", Execute = NewWorkspaceFromPreset },
        new() { Id = "layout-manage-presets", Label = "Manage layout presets…", Icon = Glyph(0xE8FD), Category = "Layout", Execute = NewWorkspaceFromPreset },
    ];

    /// <summary>"Save layout as preset…" for a workspace (sidebar context menu, palette).</summary>
    internal void SaveLayoutAsPreset(WorkspaceViewModel? workspace)
    {
        if (workspace == null)
            return;

        var preset = MainViewModel.CapturePreset(workspace, workspace.Name);
        var existing = MainViewModel.LayoutPresets.LoadUserPresets().Select(p => p.Name);
        var dialog = new SaveLayoutPresetWindow(preset, existing) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            MainViewModel.LayoutPresets.Save(preset);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, "Couldn't save the preset: " + ex.Message, "Layout presets", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>"New workspace from preset…" / "Manage layout presets…": pick, rename, delete, set default.</summary>
    internal void NewWorkspaceFromPreset()
    {
        var dialog = new LayoutPresetsWindow(MainViewModel.LayoutPresets) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.SelectedPreset is { } preset)
            ViewModel.CreateWorkspaceFromPreset(preset);
    }
}
