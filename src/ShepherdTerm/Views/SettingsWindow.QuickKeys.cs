using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Views;

/// <summary>
/// The "Agent quick keys" card in the Agent section: on/off and the buttons per agent, one
/// <c>Label | Keys | Description</c> per line. Keys are validated with the whitelist parser
/// (<see cref="AgentQuickKeyParser"/>) before anything is saved. Built in code (no XAML edits).
/// </summary>
public partial class SettingsWindow
{
    private CheckBox? _quickKeysEnabledCheck;
    private TextBox? _claudeQuickKeysBox;
    private TextBox? _codexQuickKeysBox;

    private sealed record QuickKeyDraft(bool Enabled, List<AgentQuickKey> Claude, List<AgentQuickKey> Codex);

    private void EnsureQuickKeysCard()
    {
        if (_quickKeysEnabledCheck != null)
            return;

        _quickKeysEnabledCheck = new CheckBox
        {
            Content = "Show a key bar at the bottom of agent panes",
            Style = TryFindResource("SettingsCheck") as Style,
        };
        _claudeQuickKeysBox = KeysBox();
        _codexQuickKeysBox = KeysBox();

        var resetClaude = new Button
        {
            Content = "Reset Claude keys",
            Style = TryFindResource("SettingsButton") as Style,
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 0, 10),
        };
        resetClaude.Click += (_, _) => _claudeQuickKeysBox.Text = AgentQuickKeyParser.FormatList(ShepherdSettings.DefaultClaudeQuickKeys());

        var card = new StackPanel();
        card.Children.Add(new TextBlock
        {
            Text = "Agent quick keys",
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            Foreground = TryFindResource("ForegroundBrush") as Brush ?? Brushes.White,
            Margin = new Thickness(0, 0, 0, 4),
        });
        card.Children.Add(new TextBlock
        {
            Text = "While Claude Code (or Codex) runs in a pane, a slim bar of buttons at the bottom of the pane sends keys that are awkward to type: " +
                   "Ctrl+B (move the running command to the background), Ctrl+X Ctrl+S (send now), Esc (interrupt), Shift+Tab (permission modes). " +
                   "A click counts as typing. Hide it for one pane with \"Show Quick Keys\" in the pane's right-click menu or the command palette.",
            Foreground = TryFindResource("ForegroundDimBrush") as Brush ?? Brushes.Gray,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        });
        card.Children.Add(Row("Quick keys", _quickKeysEnabledCheck));
        card.Children.Add(Row("Claude Code", _claudeQuickKeysBox));
        card.Children.Add(Row("", resetClaude));
        card.Children.Add(Row("Codex", _codexQuickKeysBox));
        card.Children.Add(new TextBlock
        {
            Text = "One button per line: Label | Keys | Description (optional). Keys, separated by spaces, are pressed one after another: " +
                   "Ctrl+A…Ctrl+Z, Alt+<letter/digit>, Esc, Enter, Alt+Enter, Tab, Shift+Tab, Backspace, Space, Up, Down, Left, Right, Home, End, " +
                   "PageUp, PageDown, Insert, Delete, F1–F12, a single character, or text:/compact (text:\"two words\"). " +
                   "Example: Compact | text:/compact Enter. Raw escape sequences are not allowed.",
            Foreground = TryFindResource("ForegroundDimBrush") as Brush ?? Brushes.Gray,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(160, 0, 0, 4),
        });

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = card,
        };
        // Below the agent dashboard card (which sits right below the section title).
        AgentSection.Children.Insert(Math.Min(2, AgentSection.Children.Count), border);

        TextBox KeysBox() => new()
        {
            Style = TryFindResource("SettingsTextBox") as Style,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            MinHeight = 80,
            MaxHeight = 160,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
            VerticalContentAlignment = VerticalAlignment.Top,
        };

        Grid Row(string label, FrameworkElement control)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(new TextBlock { Text = label, Style = TryFindResource("SectionLabel") as Style });
            Grid.SetColumn(control, 1);
            grid.Children.Add(control);
            return grid;
        }
    }

    private void LoadQuickKeySettings(ShepherdSettings s)
    {
        EnsureQuickKeysCard();
        _quickKeysEnabledCheck!.IsChecked = s.AgentQuickKeysEnabled;
        _claudeQuickKeysBox!.Text = AgentQuickKeyParser.FormatList(s.ClaudeQuickKeys);
        _codexQuickKeysBox!.Text = AgentQuickKeyParser.FormatList(s.CodexQuickKeys);
    }

    /// <summary>Validates the key lists (nothing is saved when one is invalid).</summary>
    private bool TryReadQuickKeySettings(out QuickKeyDraft? draft)
    {
        draft = null;
        if (_quickKeysEnabledCheck == null)
            return true;
        if (!AgentQuickKeyParser.TryParseList(_claudeQuickKeysBox!.Text, out var claude, out var error))
        {
            MessageBox.Show($"Agent quick keys (Claude Code), {error}.", "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (!AgentQuickKeyParser.TryParseList(_codexQuickKeysBox!.Text, out var codex, out error))
        {
            MessageBox.Show($"Agent quick keys (Codex), {error}.", "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        draft = new QuickKeyDraft(_quickKeysEnabledCheck.IsChecked == true, claude, codex);
        return true;
    }

    private static void ApplyQuickKeySettings(ShepherdSettings s, QuickKeyDraft? draft)
    {
        if (draft == null)
            return;
        s.AgentQuickKeysEnabled = draft.Enabled;
        s.ClaudeQuickKeys = draft.Claude;
        s.CodexQuickKeys = draft.Codex;
    }
}
