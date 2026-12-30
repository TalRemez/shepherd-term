using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Views;

// Settings → Highlighting: master switch, built-in rule toggles, custom rules.
public partial class SettingsWindow
{
    private readonly List<CustomHighlightRule> _highlightDraft = [];
    private readonly Dictionary<string, CheckBox> _highlightBuiltInChecks = [];

    private void LoadHighlightSettings(ShepherdSettings s)
    {
        HighlightEnabledCheck.IsChecked = s.HighlightRulesEnabled;

        if (_highlightBuiltInChecks.Count == 0)
            BuildHighlightBuiltInChecks();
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
        s.DisabledBuiltInRules = _highlightBuiltInChecks
            .Where(kv => kv.Value.IsChecked != true)
            .Select(kv => kv.Key)
            .ToList();
        s.CustomHighlightRules = _highlightDraft.Select(CloneHighlightRule).ToList();
    }

    private void BuildHighlightBuiltInChecks()
    {
        foreach (var info in HighlightRules.BuiltIns)
        {
            var swatch = new Border
            {
                Width = 12,
                Height = 12,
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromRgb((byte)(info.SampleColor >> 16), (byte)(info.SampleColor >> 8), (byte)info.SampleColor)),
            };
            var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            text.Inlines.Add(new System.Windows.Documents.Run(info.Name) { FontWeight = FontWeights.SemiBold });
            text.Inlines.Add(new System.Windows.Documents.Run("  " + info.Description)
            {
                Foreground = (Brush)FindResource("ForegroundDimBrush"),
                FontSize = 12,
            });
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(swatch);
            content.Children.Add(text);

            var check = new CheckBox
            {
                Content = content,
                Style = (Style)FindResource("SettingsCheck"),
                Margin = new Thickness(0, 0, 0, 6),
                Tag = info.Id,
            };
            _highlightBuiltInChecks[info.Id] = check;
            HighlightBuiltInPanel.Children.Add(check);
        }
    }

    private static CustomHighlightRule CloneHighlightRule(CustomHighlightRule r) => new()
    {
        Pattern = r.Pattern,
        Color = r.Color,
        Bold = r.Bold,
        Enabled = r.Enabled,
    };

    private void RefreshHighlightCustomList()
    {
        HighlightCustomList.ItemsSource = _highlightDraft
            .Select(r => $"{r.Color}{(r.Bold ? " bold" : "")}   {r.Pattern}")
            .ToList();
    }

    private void UpdateHighlightEnabledState()
    {
        bool on = HighlightEnabledCheck.IsChecked == true;
        HighlightBuiltInPanel.IsEnabled = on;
        HighlightBuiltInPanel.Opacity = on ? 1.0 : 0.5;
    }

    private void ShowHighlightError(string? message)
    {
        HighlightErrorText.Text = message ?? "";
        HighlightErrorText.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void HighlightEnabledCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (HighlightBuiltInPanel != null)
            UpdateHighlightEnabledState();
    }

    private void HighlightColorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (HighlightColorPreview == null)
            return;
        HighlightColorPreview.Background = HighlightRules.TryParseColor(HighlightColorBox.Text, out var c)
            ? new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B))
            : Brushes.Transparent;
    }

    private void HighlightCustomList_SelectionChanged(object sender, SelectionChangedEventArgs e)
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

    private void AddOrUpdateHighlightRule_Click(object sender, RoutedEventArgs e)
    {
        var pattern = HighlightPatternBox.Text;
        if (!HighlightRules.TryValidatePattern(pattern, out var error))
        {
            ShowHighlightError(error);
            return;
        }
        if (!HighlightRules.TryParseColor(HighlightColorBox.Text, out var color))
        {
            ShowHighlightError("The color must be #RRGGBB, e.g. #F472B6.");
            return;
        }

        var rule = new CustomHighlightRule
        {
            Pattern = pattern,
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
    }

    private void RemoveHighlightRule_Click(object sender, RoutedEventArgs e)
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
