using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// Colour picker (port of the WPF ColorPickerWindow): preview, R/G/B sliders, a hex box and a row of
/// swatches. The swatches are the Okabe–Ito palette, which stays distinguishable with red/green
/// colour blindness. <see cref="PickAsync"/> returns "#FFRRGGBB", or null when cancelled.
/// </summary>
public sealed class ColorPickerWindow : Window
{
    /// <summary>Okabe–Ito (colour-blind safe) plus neutrals.</summary>
    public static readonly string[] Swatches =
    [
        "#FF0072B2", "#FF56B4E9", "#FF009E73", "#FFF0E442", "#FFE69F00", "#FFD55E00", "#FFCC79A7",
        "#FF818CF8", "#FFFFFFFF", "#FF9CA3AF", "#FF374151", "#FF000000",
    ];

    private readonly Slider _r = NewSlider();
    private readonly Slider _g = NewSlider();
    private readonly Slider _b = NewSlider();
    private readonly TextBlock _rText = new() { Width = 32, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _gText = new() { Width = 32, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _bText = new() { Width = 32, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _hex = SettingsKit.Text(width: 140);
    private readonly Border _preview = new() { Height = 56, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
    private readonly TextBlock _previewText = new() { Text = "Preview", FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private bool _suppress;

    public string SelectedHex { get; private set; } = "#FF818CF8";

    public ColorPickerWindow() : this(null) { }

    public ColorPickerWindow(string? initialHex, string title = "Pick a color")
    {
        SettingsKit.StyleDialog(this, title, 420);
        CanResize = false;
        _preview.BorderBrush = SettingsKit.Border;
        _preview.Child = _previewText;

        _r.ValueChanged += (_, _) => FromSliders();
        _g.ValueChanged += (_, _) => FromSliders();
        _b.ValueChanged += (_, _) => FromSliders();
        _hex.TextChanged += (_, _) =>
        {
            if (!_suppress && SettingsKit.ParseColor(_hex.Text) is { } c)
                SetColor(c, updateHex: false);
        };
        global::Avalonia.Automation.AutomationProperties.SetName(_hex, "Hex color");

        var swatches = new WrapPanel { Margin = new Thickness(0, 4, 0, 10) };
        foreach (var hex in Swatches)
        {
            var color = SettingsKit.ParseColor(hex)!.Value;
            var swatch = new Button
            {
                Width = 26,
                Height = 26,
                Margin = new Thickness(0, 0, 6, 6),
                Padding = new Thickness(0),
                Background = new SolidColorBrush(color),
                BorderBrush = SettingsKit.Border,
                BorderThickness = new Thickness(1),
            };
            ToolTip.SetTip(swatch, hex);
            global::Avalonia.Automation.AutomationProperties.SetName(swatch, hex);
            swatch.Click += (_, _) => SetColor(color);
            swatches.Children.Add(swatch);
        }

        var apply = SettingsKit.Button("Apply", accent: true);
        apply.IsDefault = true;
        apply.Click += (_, _) => Close(SelectedHex);
        var cancel = SettingsKit.Button("Cancel");
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close(null);

        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 6,
            Children =
            {
                _preview,
                ChannelRow("R", _r, _rText),
                ChannelRow("G", _g, _gText),
                ChannelRow("B", _b, _bText),
                SettingsKit.Row("Hex", _hex, bottom: 4),
                SettingsKit.Label("Swatches (color-blind safe)"),
                swatches,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, apply } },
            },
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close(null);
        };

        SetColor(SettingsKit.ParseColor(initialHex) ?? Color.FromRgb(0x81, 0x8C, 0xF8));
    }

    /// <summary>Shows the picker; the chosen "#FFRRGGBB", or null when cancelled.</summary>
    public static Task<string?> PickAsync(Window owner, string? initialHex, string title = "Pick a color") =>
        new ColorPickerWindow(initialHex, title).ShowDialog<string?>(owner);

    internal void SetColor(Color color, bool updateHex = true)
    {
        _suppress = true;
        _r.Value = color.R;
        _g.Value = color.G;
        _b.Value = color.B;
        _rText.Text = color.R.ToString();
        _gText.Text = color.G.ToString();
        _bText.Text = color.B.ToString();
        SelectedHex = $"#FF{color.R:X2}{color.G:X2}{color.B:X2}";
        if (updateHex)
            _hex.Text = SelectedHex;
        _preview.Background = new SolidColorBrush(color);
        _previewText.Foreground = SettingsKit.ReadableOn(color);
        _suppress = false;
    }

    private void FromSliders()
    {
        if (_suppress)
            return;
        SetColor(Color.FromRgb((byte)_r.Value, (byte)_g.Value, (byte)_b.Value));
    }

    private static Slider NewSlider() => new() { Minimum = 0, Maximum = 255, TickFrequency = 1, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };

    private static Grid ChannelRow(string label, Slider slider, TextBlock value)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,40") };
        grid.Children.Add(SettingsKit.Label(label));
        Grid.SetColumn(slider, 1);
        grid.Children.Add(slider);
        Grid.SetColumn(value, 2);
        grid.Children.Add(value);
        global::Avalonia.Automation.AutomationProperties.SetName(slider, label);
        return grid;
    }
}
