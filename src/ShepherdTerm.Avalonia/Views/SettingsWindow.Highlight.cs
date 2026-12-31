using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.Views;

// Settings → Highlighting: master switch, built-in rule toggles, custom rules (regex validated with
// HighlightRules.TryValidatePattern, which compiles it with a match timeout).
public sealed partial class SettingsWindow
{
    private readonly List<CustomHighlightRule> _highlightDraft = [];
    private readonly Dictionary<string, CheckBox> _highlightBuiltInChecks = [];

    internal readonly CheckBox HighlightEnabledCheck = SettingsKit.Check("Highlight agent output");
    private readonly StackPanel _highlightBuiltInPanel = new() { Margin = new Thickness(0, 0, 0, 16) };
    internal readonly ListBox HighlightCustomList = SettingsKit.Compact(new ListBox { Height = 110, Margin = new Thickness(0, 0, 0, 8) }, vertical: 3);
    internal readonly TextBox HighlightPatternBox = SettingsKit.Text();
    internal readonly TextBox HighlightColorBox = SettingsKit.Text(width: 110);
    private readonly Border _highlightColorPreview = new() { Width = 24, Height = 24, Margin = new Thickness(8, 0, 0, 0), CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1) };
    internal readonly CheckBox HighlightBoldCheck = SettingsKit.Check("Bold");
    internal readonly TextBlock HighlightErrorText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, IsVisible = false };

    internal IReadOnlyList<CustomHighlightRule> HighlightDraft => _highlightDraft;

    private void BuildHighlightingSection()
    {
        var s = Section("Highlighting");
        s.Children.Add(SettingsKit.Hint("Colors agent output (Claude Code, Codex, shells) while drawing. Only text in the default color is recolored; " +
            "colors chosen by the program are never changed. Copy, search and transcripts are unaffected. The built-in palette avoids red-vs-green."));
        HighlightEnabledCheck.Margin = new Thickness(0, 0, 0, 14);
        HighlightEnabledCheck.IsCheckedChanged += (_, _) => UpdateHighlightEnabledState();
        s.Children.Add(HighlightEnabledCheck);

        s.Children.Add(SettingsKit.Title("Built-in rules", 13));
        foreach (var info in HighlightRules.BuiltIns)
        {
            var color = Color.FromRgb((byte)(info.SampleColor >> 16), (byte)(info.SampleColor >> 8), (byte)info.SampleColor);
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = SettingsKit.Foreground };
            text.Inlines!.Add(new Run(info.Name) { FontWeight = FontWeight.SemiBold });
            text.Inlines.Add(new Run("  " + info.Description) { Foreground = SettingsKit.ForegroundDim, FontSize = 12 });
            var content = new DockPanel();
            var swatch = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(swatch, Dock.Left);
            content.Children.Add(swatch);
            content.Children.Add(text);
            var check = new CheckBox { Content = content, Margin = new Thickness(0, 0, 0, 4), Tag = info.Id };
            global::Avalonia.Automation.AutomationProperties.SetName(check, info.Name);
            _highlightBuiltInChecks[info.Id] = check;
            _highlightBuiltInPanel.Children.Add(check);
        }
        s.Children.Add(_highlightBuiltInPanel);

        s.Children.Add(SettingsKit.Title("Custom rules", 13));
        s.Children.Add(SettingsKit.Hint("A .NET regular expression and a color (#RRGGBB). Custom rules win over the built-ins."));
        HighlightCustomList.SelectionChanged += (_, _) => OnHighlightSelectionChanged();
        s.Children.Add(HighlightCustomList);
        HighlightPatternBox.FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");
        s.Children.Add(SettingsKit.Row("Pattern", HighlightPatternBox, bottom: 6));
        _highlightColorPreview.BorderBrush = SettingsKit.Border;
        HighlightColorBox.TextChanged += (_, _) => _highlightColorPreview.Background =
            HighlightRules.TryParseColor(HighlightColorBox.Text, out var c) ? new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)) : Brushes.Transparent;
        var pick = SettingsKit.Button("Pick");
        pick.Margin = new Thickness(8, 0, 0, 0);
        pick.Click += async (_, _) =>
        {
            if (SettingsKit.NormalizeHexColor(await PickColorAsync(HighlightColorBox.Text)) is { } hex)
                HighlightColorBox.Text = "#" + hex[3..];
        };
        HighlightBoldCheck.Margin = new Thickness(16, 0, 0, 0);
        s.Children.Add(SettingsKit.Row("Color", SettingsKit.Horizontal(HighlightColorBox, _highlightColorPreview, pick, HighlightBoldCheck), bottom: 6));
        var add = SettingsKit.Button("Add / Update");
        add.Click += (_, _) => AddOrUpdateHighlightRule();
        var remove = SettingsKit.Button("Remove Selected");
        remove.Click += (_, _) => RemoveHighlightRule();
        s.Children.Add(SettingsKit.Horizontal(add, remove));
        HighlightErrorText.Foreground = SettingsKit.Warning;
        HighlightErrorText.Margin = new Thickness(0, 6, 0, 0);
        s.Children.Add(HighlightErrorText);
    }

    private void LoadHighlightSettings(ShepherdSettings s)
    {
        HighlightEnabledCheck.IsChecked = s.HighlightRulesEnabled;
        var disabled = new HashSet<string>(s.DisabledBuiltInRules ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var (id, check) in _highlightBuiltInChecks)
            check.IsChecked = !disabled.Contains(id);
        _highlightDraft.Clear();
        _highlightDraft.AddRange((s.CustomHighlightRules ?? []).Where(r => r != null).Select(CloneHighlightRule));
        RefreshHighlightCustomList();
        HighlightPatternBox.Text = "";
        HighlightColorBox.Text = "#F472B6";
        HighlightBoldCheck.IsChecked = false;
        ShowHighlightError(null);
        UpdateHighlightEnabledState();
    }

    private void SaveHighlightSettings(ShepherdSettings s)
    {
        s.HighlightRulesEnabled = HighlightEnabledCheck.IsChecked == true;
        s.DisabledBuiltInRules = _highlightBuiltInChecks.Where(kv => kv.Value.IsChecked != true).Select(kv => kv.Key).ToList();
        s.CustomHighlightRules = _highlightDraft.Select(CloneHighlightRule).ToList();
    }

    private static CustomHighlightRule CloneHighlightRule(CustomHighlightRule r) => new()
    {
        Pattern = r.Pattern,
        Color = r.Color,
        Bold = r.Bold,
        Enabled = r.Enabled,
    };

    private void RefreshHighlightCustomList() =>
        HighlightCustomList.ItemsSource = _highlightDraft.Select(r => $"{r.Color}{(r.Bold ? " bold" : "")}   {r.Pattern}").ToList();

    private void UpdateHighlightEnabledState()
    {
        bool on = HighlightEnabledCheck.IsChecked == true;
        _highlightBuiltInPanel.IsEnabled = on;
        _highlightBuiltInPanel.Opacity = on ? 1.0 : 0.5;
    }

    private void ShowHighlightError(string? message)
    {
        HighlightErrorText.Text = message == null ? "" : "⚠ " + message;
        HighlightErrorText.IsVisible = message != null;
    }

    private void OnHighlightSelectionChanged()
    {
        int i = HighlightCustomList.SelectedIndex;
        if (i < 0 || i >= _highlightDraft.Count)
            return;
        var rule = _highlightDraft[i];
        HighlightPatternBox.Text = rule.Pattern;
        HighlightColorBox.Text = rule.Color;
        HighlightBoldCheck.IsChecked = rule.Bold;
        ShowHighlightError(null);
    }

    /// <summary>Adds the rule in the editor (or replaces the selected one); false with an error shown when invalid.</summary>
    internal bool AddOrUpdateHighlightRule()
    {
        var pattern = HighlightPatternBox.Text;
        if (!HighlightRules.TryValidatePattern(pattern, out var error))
        {
            ShowHighlightError(error);
            return false;
        }
        if (!HighlightRules.TryParseColor(HighlightColorBox.Text, out var color))
        {
            ShowHighlightError("The color must be #RRGGBB, e.g. #F472B6.");
            return false;
        }
        var rule = new CustomHighlightRule
        {
            Pattern = pattern!,
            Color = $"#{color.R:X2}{color.G:X2}{color.B:X2}",
            Bold = HighlightBoldCheck.IsChecked == true,
        };
        int i = HighlightCustomList.SelectedIndex;
        if (i >= 0 && i < _highlightDraft.Count)
            _highlightDraft[i] = rule;
        else
            _highlightDraft.Add(rule);
        ShowHighlightError(null);
        RefreshHighlightCustomList();
        HighlightCustomList.SelectedIndex = -1;
        HighlightPatternBox.Text = "";
        return true;
    }

    private void RemoveHighlightRule()
    {
        int i = HighlightCustomList.SelectedIndex;
        if (i < 0 || i >= _highlightDraft.Count)
            return;
        _highlightDraft.RemoveAt(i);
        RefreshHighlightCustomList();
        HighlightPatternBox.Text = "";
        ShowHighlightError(null);
    }
}
