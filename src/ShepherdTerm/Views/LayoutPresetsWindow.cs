using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Layouts;

namespace ShepherdTerm.Views;

/// <summary>
/// Lists layout presets (user + built-in): open one as a new workspace, rename, delete, or set it
/// as the default for new workspaces. <see cref="SelectedPreset"/> is set when the user opens one.
/// </summary>
public sealed class LayoutPresetsWindow : Window
{
    private readonly LayoutPresetStore _store;
    private readonly ListBox _list;
    private readonly TextBlock _errors;
    private readonly Button _rename;
    private readonly Button _delete;
    private readonly Button _default;

    public LayoutPreset? SelectedPreset { get; private set; }

    public LayoutPresetsWindow(LayoutPresetStore store)
    {
        _store = store;
        Title = "Layout presets";
        Width = 560;
        Height = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = DialogUi.Brush(this, "BackgroundBrush", Color.FromRgb(0x18, 0x18, 0x18));
        WindowAppearance.Apply(this);

        var root = new DockPanel { Margin = new Thickness(16) };
        var intro = DialogUi.Hint(this, $"Presets are stored in {store.Directory}. Open one to create a new workspace with its panes.");
        DockPanel.SetDock(intro, Dock.Top);
        root.Children.Add(intro);

        _errors = DialogUi.Hint(this, "");
        _errors.Foreground = DialogUi.Brush(this, "WarningBrush", Colors.Orange);
        DockPanel.SetDock(_errors, Dock.Bottom);

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        _rename = DialogUi.Button(this, "Rename…", accent: false);
        _rename.Click += (_, _) => RenameSelected();
        _delete = DialogUi.Button(this, "Delete", accent: false);
        _delete.Click += (_, _) => DeleteSelected();
        _default = DialogUi.Button(this, "Set as default", accent: false);
        _default.Click += (_, _) => ToggleDefault();
        var close = DialogUi.Button(this, "Close", accent: false);
        close.IsCancel = true;
        close.Click += (_, _) => DialogResult = false;
        var open = DialogUi.Button(this, "Open as new workspace", accent: true);
        open.IsDefault = true;
        open.Click += (_, _) => OpenSelected();
        foreach (var b in new[] { _rename, _delete, _default, close, open })
            buttons.Children.Add(b);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(_errors);

        _list = new ListBox
        {
            Background = DialogUi.Brush(this, "SurfaceBrush", Color.FromRgb(0x20, 0x20, 0x20)),
            Foreground = DialogUi.Brush(this, "ForegroundBrush", Colors.WhiteSmoke),
            BorderBrush = DialogUi.Brush(this, "BorderBrush", Color.FromRgb(0x33, 0x33, 0x33)),
            Margin = new Thickness(0, 8, 0, 0),
        };
        _list.SelectionChanged += (_, _) => UpdateButtons();
        _list.MouseDoubleClick += (_, _) => OpenSelected();
        root.Children.Add(_list);

        Content = root;
        Reload();
    }

    private LayoutPreset? Current => (_list.SelectedItem as ListBoxItem)?.Tag as LayoutPreset;

    private void Reload(string? select = null)
    {
        var presets = _store.All();
        var defaultName = SettingsService.Current.DefaultLayoutPreset;
        _list.Items.Clear();
        foreach (var preset in presets)
        {
            var tags = new List<string> { $"{preset.PaneCount} pane{(preset.PaneCount == 1 ? "" : "s")}" };
            if (preset.Surfaces.Count > 1) tags.Add($"{preset.Surfaces.Count} tabs");
            if (preset.IsBuiltIn) tags.Add("built-in");
            if (string.Equals(preset.Name, defaultName, StringComparison.OrdinalIgnoreCase)) tags.Add("default");
            var item = new ListBoxItem
            {
                Tag = preset,
                Padding = new Thickness(6, 4, 6, 4),
                Content = new TextBlock
                {
                    Inlines =
                    {
                        new System.Windows.Documents.Run(preset.Name) { FontWeight = FontWeights.SemiBold },
                        new System.Windows.Documents.Run("   " + string.Join(" · ", tags)) { Foreground = DialogUi.Brush(this, "ForegroundDimBrush", Colors.Gray) },
                    },
                    ToolTip = preset.Description,
                },
            };
            _list.Items.Add(item);
            if (select != null && string.Equals(preset.Name, select, StringComparison.OrdinalIgnoreCase))
                _list.SelectedItem = item;
        }
        if (_list.SelectedItem == null && _list.Items.Count > 0)
            _list.SelectedIndex = 0;

        _errors.Text = _store.LastErrors.Count == 0 ? "" : "Skipped invalid preset files:\n" + string.Join("\n", _store.LastErrors);
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var preset = Current;
        _rename.IsEnabled = _delete.IsEnabled = preset is { IsBuiltIn: false };
        _default.IsEnabled = preset != null;
        _default.Content = preset != null && string.Equals(preset.Name, SettingsService.Current.DefaultLayoutPreset, StringComparison.OrdinalIgnoreCase)
            ? "Clear default"
            : "Set as default";
    }

    private void OpenSelected()
    {
        if (Current is not { } preset)
            return;
        SelectedPreset = preset;
        DialogResult = true;
    }

    private void RenameSelected()
    {
        if (Current is not { IsBuiltIn: false } preset)
            return;
        var prompt = new TextPromptWindow("Rename preset", "New name for the layout preset:", preset.Name) { Owner = this };
        if (prompt.ShowDialog() != true || string.IsNullOrWhiteSpace(prompt.ResponseText))
            return;
        var newName = prompt.ResponseText.Trim();
        try
        {
            _store.Rename(preset.Name, newName);
            var settings = SettingsService.Current;
            if (string.Equals(settings.DefaultLayoutPreset, preset.Name, StringComparison.OrdinalIgnoreCase))
            {
                settings.DefaultLayoutPreset = newName;
                SettingsService.Save(settings);
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Reload(newName);
    }

    private void DeleteSelected()
    {
        if (Current is not { IsBuiltIn: false } preset)
            return;
        if (MessageBox.Show(this, $"Delete the layout preset \"{preset.Name}\"?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try
        {
            _store.Delete(preset.Name);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Reload();
    }

    private void ToggleDefault()
    {
        if (Current is not { } preset)
            return;
        var settings = SettingsService.Current;
        settings.DefaultLayoutPreset = string.Equals(settings.DefaultLayoutPreset, preset.Name, StringComparison.OrdinalIgnoreCase)
            ? ""
            : preset.Name;
        SettingsService.Save(settings);
        Reload(preset.Name);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
    }
}
