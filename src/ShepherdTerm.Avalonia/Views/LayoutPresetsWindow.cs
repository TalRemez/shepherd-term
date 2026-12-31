using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Layouts;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// Lists layout presets (user + built-in) of a <see cref="LayoutPresetStore"/>: open one as a new
/// workspace, rename, delete, or set it as the default for new workspaces (port of the WPF window).
/// <c>ShowDialog&lt;LayoutPreset?&gt;</c> returns the preset to open, or null.
/// </summary>
public sealed class LayoutPresetsWindow : Window
{
    private readonly LayoutPresetStore _store;
    private readonly TextBlock _errors;

    internal ListBox List { get; }
    internal Button RenameButton { get; }
    internal Button DeleteButton { get; }
    internal Button DefaultButton { get; }

    public LayoutPresetsWindow() : this(ViewModels.MainViewModel.LayoutPresets) { }

    public LayoutPresetsWindow(LayoutPresetStore store)
    {
        _store = store;
        SettingsKit.StyleDialog(this, "Layout presets", 600, 480);

        var intro = SettingsKit.Hint($"Presets are stored in {Display(store.Directory)}. Open one to create a new workspace with its panes.");
        _errors = SettingsKit.Hint("");
        _errors.Foreground = SettingsKit.Warning;

        RenameButton = SettingsKit.Button("Rename…");
        RenameButton.Click += async (_, _) => await RenameSelectedAsync();
        DeleteButton = SettingsKit.Button("Delete");
        DeleteButton.Click += async (_, _) => await DeleteSelectedAsync();
        DefaultButton = SettingsKit.Button("Set as default");
        DefaultButton.Click += (_, _) => ToggleDefault();
        var close = SettingsKit.Button("Close");
        close.IsCancel = true;
        close.Click += (_, _) => Close(null);
        var open = SettingsKit.Button("Open as new workspace", accent: true);
        open.IsDefault = true;
        open.Margin = new Thickness(0);
        open.Click += (_, _) => OpenSelected();
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var b in new[] { RenameButton, DeleteButton, DefaultButton, close, open })
            buttons.Children.Add(b);

        List = new ListBox { Margin = new Thickness(0, 4, 0, 0), Background = SettingsKit.Brush("SurfaceBrush", Color.FromRgb(0x14, 0x14, 0x20)) };
        List.SelectionChanged += (_, _) => UpdateButtons();
        List.DoubleTapped += (_, _) => OpenSelected();
        global::Avalonia.Automation.AutomationProperties.SetName(List, "Layout presets");

        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(intro, Dock.Top);
        root.Children.Add(intro);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        DockPanel.SetDock(_errors, Dock.Bottom);
        root.Children.Add(_errors);
        root.Children.Add(List);
        Content = root;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close(null);
        };
        Reload();
    }

    private static string Display(string path)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return profile.Length > 0 && path.StartsWith(profile, StringComparison.OrdinalIgnoreCase) ? "~" + path[profile.Length..] : path;
    }

    internal LayoutPreset? Current => (List.SelectedItem as ListBoxItem)?.Tag as LayoutPreset;

    internal void Reload(string? select = null)
    {
        var presets = _store.All();
        var defaultName = SettingsService.Current.DefaultLayoutPreset;
        var items = new List<ListBoxItem>();
        ListBoxItem? selected = null;
        foreach (var preset in presets)
        {
            var tags = new List<string> { $"{preset.PaneCount} pane{(preset.PaneCount == 1 ? "" : "s")}" };
            if (preset.Surfaces.Count > 1) tags.Add($"{preset.Surfaces.Count} tabs");
            if (preset.IsBuiltIn) tags.Add("built-in");
            if (string.Equals(preset.Name, defaultName, StringComparison.OrdinalIgnoreCase)) tags.Add("default");
            var text = new TextBlock { Foreground = SettingsKit.Foreground };
            text.Inlines!.Add(new Run(preset.Name) { FontWeight = FontWeight.SemiBold });
            text.Inlines.Add(new Run("   " + string.Join(" · ", tags)) { Foreground = SettingsKit.ForegroundDim });
            var item = new ListBoxItem { Tag = preset, Padding = new Thickness(8, 5), Content = text };
            if (!string.IsNullOrEmpty(preset.Description))
                ToolTip.SetTip(item, preset.Description);
            global::Avalonia.Automation.AutomationProperties.SetName(item, preset.Name);
            items.Add(item);
            if (select != null && string.Equals(preset.Name, select, StringComparison.OrdinalIgnoreCase))
                selected = item;
        }
        List.ItemsSource = items;
        List.SelectedItem = selected ?? items.FirstOrDefault();
        _errors.Text = _store.LastErrors.Count == 0 ? "" : "⚠ Skipped invalid preset files:\n" + string.Join("\n", _store.LastErrors);
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var preset = Current;
        RenameButton.IsEnabled = DeleteButton.IsEnabled = preset is { IsBuiltIn: false };
        DefaultButton.IsEnabled = preset != null;
        DefaultButton.Content = preset != null && string.Equals(preset.Name, SettingsService.Current.DefaultLayoutPreset, StringComparison.OrdinalIgnoreCase)
            ? "Clear default"
            : "Set as default";
    }

    private void OpenSelected()
    {
        if (Current is { } preset)
            Close(preset);
    }

    private async Task RenameSelectedAsync()
    {
        if (Current is not { IsBuiltIn: false } preset)
            return;
        if (await TextPrompt.ShowAsync(this, "Rename preset", "New name for the layout preset:", preset.Name) is not { Length: > 0 } newName)
            return;
        if (Rename(preset.Name, newName) is { } error)
            await SettingsKit.ShowMessageAsync(this, Title ?? "Layout presets", error);
        Reload(newName);
    }

    /// <summary>Renames a user preset (and the default setting with it); an error message or null.</summary>
    internal string? Rename(string oldName, string newName)
    {
        try
        {
            _store.Rename(oldName, newName);
            var settings = SettingsService.Current;
            if (string.Equals(settings.DefaultLayoutPreset, oldName, StringComparison.OrdinalIgnoreCase))
            {
                settings.DefaultLayoutPreset = newName;
                SettingsService.Save(settings);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ex.Message;
        }
    }

    private async Task DeleteSelectedAsync()
    {
        if (Current is not { IsBuiltIn: false } preset)
            return;
        if (!await SettingsKit.ConfirmAsync(this, Title ?? "Layout presets", $"Delete the layout preset \"{preset.Name}\"?"))
            return;
        try
        {
            _store.Delete(preset.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await SettingsKit.ShowMessageAsync(this, Title ?? "Layout presets", ex.Message);
        }
        Reload();
    }

    /// <summary>Makes the selected preset the default for new workspaces, or clears it if it already is.</summary>
    internal void ToggleDefault()
    {
        if (Current is not { } preset)
            return;
        var settings = SettingsService.Current;
        settings.DefaultLayoutPreset = string.Equals(settings.DefaultLayoutPreset, preset.Name, StringComparison.OrdinalIgnoreCase) ? "" : preset.Name;
        SettingsService.Save(settings);
        Reload(preset.Name);
    }
}
