using Avalonia.Controls;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Services.Layouts;

namespace ShepherdTerm.Avalonia.Views;

// Layout presets: save a workspace as a preset, new workspace from a preset, manage presets
// (palette entries and the workspace context menu).
public partial class MainWindow
{
    /// <summary>Wire-up (coordinator: call from InitializeFeatures, after InitPalette).</summary>
    private void InitLayouts() => AddPaletteSource(LayoutPaletteEntries);

    private IEnumerable<PaletteEntry> LayoutPaletteEntries() =>
    [
        new("Save layout as preset…", "Layout", null, () => _ = SaveLayoutAsPresetAsync(ViewModel.SelectedWorkspace)),
        new("New workspace from preset…", "Layout", null, () => _ = NewWorkspaceFromPresetAsync()),
        new("Manage layout presets…", "Layout", null, () => _ = NewWorkspaceFromPresetAsync()),
    ];

    /// <summary>Workspace context menu entries (coordinator: call from ExtendWorkspaceMenu).</summary>
    private void ExtendLayoutsWorkspaceMenu(WorkspaceViewModel workspace, List<object> items)
    {
        var save = new MenuItem { Header = "Save Layout as Preset…" };
        save.Click += (_, _) => _ = SaveLayoutAsPresetAsync(workspace);

        var fromPreset = new MenuItem { Header = "New Workspace from Preset" };
        var children = new List<object>();
        try
        {
            foreach (var preset in MainViewModel.LayoutPresets.All())
            {
                var p = preset;
                var item = new MenuItem { Header = preset.IsBuiltIn ? $"{preset.Name}  (built-in)" : preset.Name };
                item.Click += (_, _) => ViewModel.CreateWorkspaceFromPreset(p);
                children.Add(item);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppServices.Log($"[Layouts] listing presets failed: {ex.GetType().Name}");
        }
        if (children.Count > 0)
            children.Add(new Separator());
        var manage = new MenuItem { Header = "Manage Presets…" };
        manage.Click += (_, _) => _ = NewWorkspaceFromPresetAsync();
        children.Add(manage);
        fromPreset.ItemsSource = children;

        items.Add(new Separator());
        items.Add(save);
        items.Add(fromPreset);
    }

    /// <summary>"Save layout as preset…" for a workspace (sidebar menu, palette).</summary>
    internal async Task SaveLayoutAsPresetAsync(WorkspaceViewModel? workspace)
    {
        if (workspace == null)
            return;
        var store = MainViewModel.LayoutPresets;
        var preset = MainViewModel.CapturePreset(workspace, workspace.Name);
        var existing = store.LoadUserPresets().Select(p => p.Name);
        if (!await new SaveLayoutPresetWindow(preset, existing).ShowDialog<bool>(this))
            return;
        try
        {
            store.Save(preset);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await SettingsKit.ShowMessageAsync(this, "Layout presets", "Couldn't save the preset: " + ex.Message);
        }
    }

    /// <summary>"New workspace from preset…" / "Manage layout presets…": pick, rename, delete, set default.</summary>
    internal async Task NewWorkspaceFromPresetAsync()
    {
        if (await new LayoutPresetsWindow(MainViewModel.LayoutPresets).ShowDialog<LayoutPreset?>(this) is { } preset)
            ViewModel.CreateWorkspaceFromPreset(preset);
    }
}
