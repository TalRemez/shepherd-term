using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Views;

/// <summary>
/// The "Command blocks &amp; file links" card at the end of Terminal. Built in code (no XAML edits)
/// and appended to <c>TerminalSection</c>.
/// </summary>
public partial class SettingsWindow
{
    private CheckBox? _blocksEnabledCheck;
    private CheckBox? _blocksGutterCheck;
    private CheckBox? _blocksStickyCheck;
    private CheckBox? _blocksCollapseCheck;
    private CheckBox? _fileLinksCheck;
    private ComboBox? _fileOpenerCombo;
    private TextBox? _fileOpenerCustomBox;

    private void BuildBlockSettingsCard()
    {
        if (_blocksEnabledCheck != null)
            return;

        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = "Command blocks & file links",
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            Foreground = (Brush)FindResource("ForegroundBrush"),
            Margin = new Thickness(0, 0, 0, 4),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "With shell integration (OSC 133, e.g. oh-my-posh), each command becomes a block: ✓ / ✗ + exit code in the gutter, " +
                   "a toolbar on hover (copy command / output, collapse, re-run), Ctrl+Shift+Up/Down to jump between commands. " +
                   "Collapse hides output already scrolled into history (display only). Ctrl+click opens file paths.",
            Foreground = (Brush)FindResource("ForegroundDimBrush"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        });

        _blocksEnabledCheck = AddBlockCheckRow(panel, "Blocks", "Show command blocks");
        _blocksGutterCheck = AddBlockCheckRow(panel, "Gutter", "✓ / ✗ marks left of each command");
        _blocksStickyCheck = AddBlockCheckRow(panel, "Sticky header", "Pin the command at the top while scrolled into its output");
        _blocksCollapseCheck = AddBlockCheckRow(panel, "Collapse", "Allow collapsing a command's output");
        _fileLinksCheck = AddBlockCheckRow(panel, "File links", "Ctrl+hover / Ctrl+click file paths");
        _blocksEnabledCheck.Checked += (_, _) => UpdateBlockSettingsEnabledState();
        _blocksEnabledCheck.Unchecked += (_, _) => UpdateBlockSettingsEnabledState();

        _fileOpenerCombo = new ComboBox
        {
            Style = (Style)FindResource("SettingsCombo"),
            ItemsSource = FileOpenerModes.All.Select(m => m.Label).ToList(),
            Width = 320,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _fileOpenerCombo.SelectionChanged += (_, _) => UpdateBlockSettingsEnabledState();
        AddBlockRow(panel, "Open files with", _fileOpenerCombo);

        _fileOpenerCustomBox = new TextBox
        {
            Style = (Style)FindResource("SettingsTextBox"),
            ToolTip = "Executable and arguments; {file}, {line} and {col} are replaced. Quote paths with spaces, e.g. \"C:\\Program Files\\Notepad++\\notepad++.exe\" -n{line} {file}. " +
                      "The path is passed as one argument (no shell).",
        };
        AddBlockRow(panel, "Custom command", _fileOpenerCustomBox);

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 6, 0, 10),
            Child = panel,
        };
        TerminalSection.Children.Add(card);
    }

    private CheckBox AddBlockCheckRow(Panel panel, string label, string content)
    {
        var check = new CheckBox { Style = (Style)FindResource("SettingsCheck"), Content = content };
        AddBlockRow(panel, label, check);
        return check;
    }

    private void AddBlockRow(Panel panel, string label, FrameworkElement control)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("SectionLabel") });
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        panel.Children.Add(grid);
    }

    private void UpdateBlockSettingsEnabledState()
    {
        if (_blocksEnabledCheck == null)
            return;
        bool on = _blocksEnabledCheck.IsChecked == true;
        foreach (var dependent in new[] { _blocksGutterCheck, _blocksStickyCheck, _blocksCollapseCheck })
        {
            if (dependent == null) continue;
            dependent.IsEnabled = on;
            dependent.Opacity = on ? 1.0 : 0.5;
        }
        if (_fileOpenerCustomBox != null && _fileOpenerCombo != null)
            _fileOpenerCustomBox.IsEnabled = _fileOpenerCombo.SelectedIndex >= 0
                && FileOpenerModes.All[_fileOpenerCombo.SelectedIndex].Mode == FileOpenerModes.Custom;
    }

    private void LoadBlockSettings(ShepherdSettings s)
    {
        BuildBlockSettingsCard();
        _blocksEnabledCheck!.IsChecked = s.CommandBlocksEnabled;
        _blocksGutterCheck!.IsChecked = s.CommandBlockGutter;
        _blocksStickyCheck!.IsChecked = s.CommandBlockStickyHeader;
        _blocksCollapseCheck!.IsChecked = s.CommandBlockCollapse;
        _fileLinksCheck!.IsChecked = s.FileLinksEnabled;
        int index = FileOpenerModes.All.Select(m => m.Mode).ToList().IndexOf(s.FileLinkOpener ?? FileOpenerModes.Auto);
        _fileOpenerCombo!.SelectedIndex = index >= 0 ? index : 0;
        _fileOpenerCustomBox!.Text = s.FileLinkCustomCommand ?? "";
        UpdateBlockSettingsEnabledState();
    }

    private void SaveBlockSettings(ShepherdSettings s)
    {
        if (_blocksEnabledCheck == null)
            return;
        s.CommandBlocksEnabled = _blocksEnabledCheck.IsChecked == true;
        s.CommandBlockGutter = _blocksGutterCheck!.IsChecked == true;
        s.CommandBlockStickyHeader = _blocksStickyCheck!.IsChecked == true;
        s.CommandBlockCollapse = _blocksCollapseCheck!.IsChecked == true;
        s.FileLinksEnabled = _fileLinksCheck!.IsChecked == true;
        int index = _fileOpenerCombo!.SelectedIndex;
        s.FileLinkOpener = index >= 0 && index < FileOpenerModes.All.Count ? FileOpenerModes.All[index].Mode : FileOpenerModes.Auto;
        s.FileLinkCustomCommand = _fileOpenerCustomBox!.Text?.Trim() ?? "";
    }
}
