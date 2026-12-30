using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ShepherdTerm.Core.Services.Layouts;

namespace ShepherdTerm.Views;

/// <summary>
/// "Save layout as preset…": the preset name, and per pane its name, the startup command
/// (prefilled with the detected agent) and "run on open". Edits the preset passed in.
/// </summary>
public sealed class SaveLayoutPresetWindow : Window
{
    private readonly LayoutPreset _preset;
    private readonly TextBox _name;
    private readonly List<(LayoutPresetPane Pane, TextBox Name, TextBox Command, CheckBox Run)> _rows = [];

    public SaveLayoutPresetWindow(LayoutPreset preset, IEnumerable<string> existingNames)
    {
        _preset = preset;
        Title = "Save layout as preset";
        Width = 720;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        ShowInTaskbar = false;
        Background = DialogUi.Brush(this, "BackgroundBrush", Color.FromRgb(0x18, 0x18, 0x18));
        WindowAppearance.Apply(this);

        var root = new DockPanel { Margin = new Thickness(16) };

        var top = new StackPanel();
        top.Children.Add(DialogUi.Label(this, "Preset name"));
        _name = DialogUi.TextBox(this, preset.Name);
        top.Children.Add(_name);
        var taken = existingNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var overwrite = DialogUi.Hint(this, "");
        _name.TextChanged += (_, _) => overwrite.Text = taken.Contains(_name.Text.Trim()) ? "A preset with this name exists and will be replaced." : "";
        top.Children.Add(overwrite);
        top.Children.Add(DialogUi.Hint(this,
            "Startup commands are typed into each new pane once its shell is ready. Without \"Run on open\" they are only pre-typed: you press Enter."));
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = DialogUi.Button(this, "Cancel", accent: false);
        cancel.IsCancel = true;
        cancel.Click += (_, _) => DialogResult = false;
        var save = DialogUi.Button(this, "Save", accent: true);
        save.IsDefault = true;
        save.Click += (_, _) => Save();
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        var panes = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var surface in preset.Surfaces)
        {
            panes.Children.Add(DialogUi.Label(this, $"{surface.Name}", bold: true));
            int paneIndex = 0;
            foreach (var leaf in surface.Root?.Leaves() ?? [])
            {
                paneIndex++;
                var pane = leaf.Pane!;
                panes.Children.Add(PaneRow(pane, paneIndex));
            }
        }
        root.Children.Add(new ScrollViewer { Content = panes, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 480 });

        Content = root;
        Loaded += (_, _) => { _name.Focus(); _name.SelectAll(); };
    }

    private FrameworkElement PaneRow(LayoutPresetPane pane, int index)
    {
        var grid = new Grid { Margin = new Thickness(8, 4, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition());

        var name = DialogUi.TextBox(this, pane.Name ?? "");
        name.ToolTip = "Pane name (optional)";
        name.Margin = new Thickness(0, 0, 8, 0);
        System.Windows.Automation.AutomationProperties.SetName(name, $"Pane {index} name");
        Grid.SetColumn(name, 0);

        var command = DialogUi.TextBox(this, pane.StartupCommand ?? "");
        command.ToolTip = "Startup command (empty = none)";
        command.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        System.Windows.Automation.AutomationProperties.SetName(command, $"Pane {index} startup command");
        Grid.SetColumn(command, 1);

        var run = new CheckBox
        {
            Content = "Run on open",
            IsChecked = pane.RunOnOpen,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = DialogUi.Brush(this, "ForegroundBrush", Colors.WhiteSmoke),
            ToolTip = "Press Enter after typing the command when the preset is opened",
        };
        Grid.SetColumn(run, 2);

        var details = DialogUi.Hint(this, Describe(pane));
        Grid.SetRow(details, 1);
        Grid.SetColumnSpan(details, 3);

        grid.Children.Add(name);
        grid.Children.Add(command);
        grid.Children.Add(run);
        grid.Children.Add(details);
        _rows.Add((pane, name, command, run));
        return grid;
    }

    private static string Describe(LayoutPresetPane pane)
    {
        var parts = new List<string>();
        parts.Add(string.IsNullOrWhiteSpace(pane.WorkingDirectory) ? "default directory" : pane.WorkingDirectory!);
        parts.Add(string.IsNullOrWhiteSpace(pane.Shell) ? "default shell" : pane.Shell!);
        return string.Join("  ·  ", parts);
    }

    private void Save()
    {
        var name = _name.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "Give the preset a name.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _preset.Name = name;
        foreach (var (pane, paneName, command, run) in _rows)
        {
            pane.Name = string.IsNullOrWhiteSpace(paneName.Text) ? null : paneName.Text.Trim();
            pane.StartupCommand = string.IsNullOrWhiteSpace(command.Text) ? null : command.Text.Trim();
            pane.RunOnOpen = run.IsChecked == true && pane.StartupCommand != null;
        }
        DialogResult = true;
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

/// <summary>Small helpers for the code-only layout dialogs (theme resources when available).</summary>
internal static class DialogUi
{
    public static Brush Brush(FrameworkElement owner, string key, Color fallback) =>
        owner.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    public static TextBlock Label(FrameworkElement owner, string text, bool bold = false) => new()
    {
        Text = text,
        Margin = new Thickness(0, 6, 0, 4),
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        Foreground = Brush(owner, "ForegroundBrush", Colors.WhiteSmoke),
    };

    public static TextBlock Hint(FrameworkElement owner, string text) => new()
    {
        Text = text,
        Margin = new Thickness(0, 4, 0, 4),
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Foreground = Brush(owner, "ForegroundDimBrush", Colors.Gray),
    };

    public static TextBox TextBox(FrameworkElement owner, string text)
    {
        var box = new TextBox { Text = text, Padding = new Thickness(6, 4, 6, 4) };
        if (owner.TryFindResource("ShepherdTextBox") is Style style)
            box.Style = style;
        return box;
    }

    public static Button Button(FrameworkElement owner, string text, bool accent)
    {
        var button = new Button { Content = text, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(8, 0, 0, 0), MinWidth = 80 };
        if (owner.TryFindResource(accent ? "AccentButton" : "ShepherdButton") is Style style)
            button.Style = style;
        return button;
    }
}
