using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.ViewModels;

namespace ShepherdTerm.Avalonia.Views;

// SCRATCH (reverted before the branch is handed over): wires the feature partials and a
// --debug-open <settings[:Section]|palette|...> --debug-shot <png> switch for visual checks.
public partial class MainWindow
{
    partial void InitializeFeatures()
    {
        InitPalette();
        InitLayouts();
        InitSettings();
        InitWindows();
    }

    partial void FeaturesOnOpened()
    {
        var args = App.Args;
        int i = Array.IndexOf(args, "--debug-open");
        int j = Array.IndexOf(args, "--debug-shot");
        if (i < 0 || i + 1 >= args.Length || j < 0 || j + 1 >= args.Length)
            return;
        var what = args[i + 1];
        var shot = Path.GetFullPath(args[j + 1]);
        DispatcherTimer.RunOnce(async () =>
        {
            Window? dialog = null;
            if (what.StartsWith("settings", StringComparison.Ordinal))
                dialog = new SettingsWindow(what.Contains(':') ? what[(what.IndexOf(':') + 1)..] : "Appearance");
            else if (what == "presets") dialog = new LayoutPresetsWindow(MainViewModel.LayoutPresets);
            else if (what == "about") dialog = new AboutWindow();
            else if (what == "shortcuts") dialog = new ShortcutsWindow();
            else if (what == "logs") dialog = new LogsWindow(AppServices.CommandLog, ViewModel, SendToFocusedPane, null);
            else if (what == "vault") dialog = new SessionVaultWindow(AppServices.CommandLog, ViewModel);
            else if (what == "color") dialog = new ColorPickerWindow("#FF0072B2");
            else if (what == "history") dialog = new HistoryWindow(["git status", "dotnet build", "ls -la"], _ => { }, _ => { });
            else if (what == "savepreset" && ViewModel.SelectedWorkspace is { } ws) dialog = new SaveLayoutPresetWindow(MainViewModel.CapturePreset(ws, ws.Name), []);
            else if (what == "palette") { TogglePalette(); Palette.SearchBox.Text = what.Length > 7 ? what[8..] : ""; }
            else if (what.StartsWith("palette:", StringComparison.Ordinal)) { TogglePalette(); Palette.SearchBox.Text = what[8..]; }
            else if (what == "snippets") ToggleSnippetPicker();
            Window target = this;
            if (dialog != null)
            {
                _ = dialog.ShowDialog(this);
                target = dialog;
            }
            await Task.Delay(1500);
            var visual = ElementComposition.GetElementVisual(target);
            if (visual != null)
            {
                using var bmp = await visual.Compositor.CreateCompositionVisualSnapshot(visual, target.RenderScaling);
                bmp.Save(shot, new PngBitmapEncoderOptions());
            }
            dialog?.Close();
            Close();
        }, TimeSpan.FromSeconds(4));
    }

    partial void FeatureShortcut(Key key, bool primary, bool shift, bool alt, ref bool handled)
    {
        handled = PaletteShortcut(key, primary, shift, alt) || SettingsShortcut(key, primary, shift, alt) || WindowsShortcut(key, primary, shift, alt);
    }

    partial void ExtendWorkspaceMenu(WorkspaceViewModel workspace, List<object> items) => ExtendLayoutsWorkspaceMenu(workspace, items);
}
