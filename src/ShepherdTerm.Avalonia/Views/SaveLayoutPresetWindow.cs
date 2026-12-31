using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Core.Services.Layouts;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// "Save layout as preset…" (port of the WPF window): the preset name, and per pane its name, the
/// startup command (prefilled with the detected agent) and "run on open". Edits the preset passed in;
/// <c>ShowDialog&lt;bool&gt;</c> returns true when the user saved. The commands are only stored here:
/// <see cref="LayoutStartupTyper"/> sanitizes them and presses Enter only for "run on open".
/// </summary>
public sealed class SaveLayoutPresetWindow : Window
{
    private readonly LayoutPreset _preset;
    private readonly HashSet<string> _taken;
    private readonly TextBlock _overwrite;
    private readonly TextBlock _error;

    internal TextBox NameBox { get; }
    internal List<PaneRow> Rows { get; } = [];

    internal sealed record PaneRow(LayoutPresetPane Pane, TextBox Name, TextBox Command, CheckBox Run);

    public SaveLayoutPresetWindow() : this(new LayoutPreset(), []) { }

    public SaveLayoutPresetWindow(LayoutPreset preset, IEnumerable<string> existingNames)
    {
        _preset = preset;
        _taken = existingNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        SettingsKit.StyleDialog(this, "Save layout as preset", 720);
        MaxHeight = 720;

        NameBox = SettingsKit.Text(preset.Name);
        global::Avalonia.Automation.AutomationProperties.SetName(NameBox, "Preset name");
        _overwrite = SettingsKit.Hint("");
        _overwrite.Foreground = SettingsKit.Warning;
        _error = SettingsKit.Hint("");
        _error.Foreground = SettingsKit.Warning;
        NameBox.TextChanged += (_, _) => _overwrite.Text = IsTaken(NameBox.Text) ? "⚠ A preset with this name exists and will be replaced." : "";

        var top = new StackPanel { Children = { SettingsKit.Label("Preset name"), NameBox, _overwrite } };
        top.Children[0].Margin = new Thickness(0, 0, 0, 4);
        top.Children.Add(SettingsKit.Hint("Startup commands are typed into each new pane once its shell is ready. Without \"Run on open\" they are only pre-typed: you press Enter."));

        var panes = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var surface in preset.Surfaces)
        {
            var title = SettingsKit.Title(surface.Name, 13);
            title.Margin = new Thickness(0, 6, 0, 4);
            panes.Children.Add(title);
            int index = 0;
            foreach (var leaf in surface.Root?.Leaves() ?? [])
                panes.Children.Add(BuildPaneRow(leaf.Pane!, ++index));
        }

        var cancel = SettingsKit.Button("Cancel");
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close(false);
        var save = SettingsKit.Button("Save", accent: true);
        save.IsDefault = true;
        save.Margin = new Thickness(0);
        save.Click += (_, _) =>
        {
            if (TryApply() is { } error)
                _error.Text = "⚠ " + error;
            else
                Close(true);
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Children = { cancel, save } };

        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        DockPanel.SetDock(_error, Dock.Bottom);
        root.Children.Add(_error);
        root.Children.Add(new ScrollViewer { Content = panes, MaxHeight = 480 });
        Content = root;

        Opened += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close(false);
        };
    }

    private bool IsTaken(string? name) => _taken.Contains(name?.Trim() ?? "");

    private Control BuildPaneRow(LayoutPresetPane pane, int index)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("160,*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto"), Margin = new Thickness(8, 4, 0, 8) };
        var name = SettingsKit.Text(pane.Name ?? "");
        name.PlaceholderText = $"Pane {index} name";
        name.Margin = new Thickness(0, 0, 8, 0);
        ToolTip.SetTip(name, "Pane name (optional)");
        global::Avalonia.Automation.AutomationProperties.SetName(name, $"Pane {index} name");

        var command = SettingsKit.Text(pane.StartupCommand ?? "");
        command.PlaceholderText = "Startup command (empty = none)";
        command.FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");
        global::Avalonia.Automation.AutomationProperties.SetName(command, $"Pane {index} startup command");
        Grid.SetColumn(command, 1);

        var run = SettingsKit.Check("Run on open");
        run.IsChecked = pane.RunOnOpen;
        run.Margin = new Thickness(8, 0, 0, 0);
        ToolTip.SetTip(run, "Press Enter after typing the command when the preset is opened");
        Grid.SetColumn(run, 2);

        var details = SettingsKit.Hint(Describe(pane), 11);
        details.Margin = new Thickness(0, 4, 0, 0);
        Grid.SetRow(details, 1);
        Grid.SetColumnSpan(details, 3);

        grid.Children.Add(name);
        grid.Children.Add(command);
        grid.Children.Add(run);
        grid.Children.Add(details);
        Rows.Add(new PaneRow(pane, name, command, run));
        return grid;
    }

    private static string Describe(LayoutPresetPane pane) => string.Join("  ·  ",
        string.IsNullOrWhiteSpace(pane.WorkingDirectory) ? "default directory" : pane.WorkingDirectory!,
        string.IsNullOrWhiteSpace(pane.Shell) ? "default shell" : pane.Shell!);

    /// <summary>Writes the form into the preset; an error message (nothing changed) when the name is empty.</summary>
    internal string? TryApply()
    {
        var name = NameBox.Text?.Trim() ?? "";
        if (name.Length == 0)
            return "Give the preset a name.";
        _preset.Name = name;
        foreach (var (pane, paneName, command, run) in Rows)
        {
            pane.Name = string.IsNullOrWhiteSpace(paneName.Text) ? null : paneName.Text.Trim();
            pane.StartupCommand = string.IsNullOrWhiteSpace(command.Text) ? null : command.Text.Trim();
            // "Run on open" without a command means nothing.
            pane.RunOnOpen = run.IsChecked == true && pane.StartupCommand != null;
        }
        return null;
    }
}
