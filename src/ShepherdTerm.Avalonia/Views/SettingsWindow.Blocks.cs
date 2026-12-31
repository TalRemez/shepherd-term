using Avalonia.Controls;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>The "Command blocks &amp; file links" card at the end of Terminal (port of the WPF partial).</summary>
public sealed partial class SettingsWindow
{
    internal readonly CheckBox BlocksEnabledCheck = SettingsKit.Check("Show command blocks");
    internal readonly CheckBox BlocksGutterCheck = SettingsKit.Check("✓ / ✗ marks left of each command");
    internal readonly CheckBox BlocksStickyCheck = SettingsKit.Check("Pin the command at the top while scrolled into its output");
    internal readonly CheckBox BlocksCollapseCheck = SettingsKit.Check("Allow collapsing a command's output");
    internal readonly CheckBox FileLinksCheck = SettingsKit.Check($"{(Shortcuts.IsMac ? "⌘" : "Ctrl")}+hover / {(Shortcuts.IsMac ? "⌘" : "Ctrl")}+click file paths");
    internal readonly ComboBox FileOpenerCombo = new() { Width = 320, ItemsSource = FileOpenerModes.All.Select(m => m.Label).ToList() };
    internal readonly TextBox FileOpenerCustomBox = SettingsKit.Text();

    private Border BuildBlockSettingsCard()
    {
        BlocksEnabledCheck.IsCheckedChanged += (_, _) => UpdateBlockSettingsEnabledState();
        FileOpenerCombo.SelectionChanged += (_, _) => UpdateBlockSettingsEnabledState();
        ToolTip.SetTip(FileOpenerCustomBox,
            "Executable and arguments; {file}, {line} and {col} are replaced. Quote paths with spaces. The path is passed as one argument (no shell).");
        var key = Shortcuts.IsMac ? "⌘" : "Ctrl";
        return SettingsKit.Card("Command blocks & file links",
            "With shell integration (OSC 133, e.g. oh-my-posh), each command becomes a block: ✓ / ✗ + exit code in the gutter, a toolbar on hover " +
            $"(copy command / output, collapse, re-run), {key}+Shift+Up/Down to jump between commands. Collapse hides output already scrolled into history " +
            $"(display only). {key}+click opens file paths.",
            SettingsKit.Row("Blocks", BlocksEnabledCheck),
            SettingsKit.Row("Gutter", BlocksGutterCheck),
            SettingsKit.Row("Sticky header", BlocksStickyCheck),
            SettingsKit.Row("Collapse", BlocksCollapseCheck),
            SettingsKit.Row("File links", FileLinksCheck),
            SettingsKit.Row("Open files with", FileOpenerCombo),
            SettingsKit.Row("Custom command", FileOpenerCustomBox, bottom: 0));
    }

    private void UpdateBlockSettingsEnabledState()
    {
        bool on = BlocksEnabledCheck.IsChecked == true;
        foreach (var dependent in new[] { BlocksGutterCheck, BlocksStickyCheck, BlocksCollapseCheck })
        {
            dependent.IsEnabled = on;
            dependent.Opacity = on ? 1.0 : 0.5;
        }
        FileOpenerCustomBox.IsEnabled = FileOpenerCombo.SelectedIndex >= 0
            && FileOpenerModes.All[FileOpenerCombo.SelectedIndex].Mode == FileOpenerModes.Custom;
    }

    private void LoadBlockSettings(ShepherdSettings s)
    {
        BlocksEnabledCheck.IsChecked = s.CommandBlocksEnabled;
        BlocksGutterCheck.IsChecked = s.CommandBlockGutter;
        BlocksStickyCheck.IsChecked = s.CommandBlockStickyHeader;
        BlocksCollapseCheck.IsChecked = s.CommandBlockCollapse;
        FileLinksCheck.IsChecked = s.FileLinksEnabled;
        int index = FileOpenerModes.All.Select(m => m.Mode).ToList().IndexOf(s.FileLinkOpener ?? FileOpenerModes.Auto);
        FileOpenerCombo.SelectedIndex = index >= 0 ? index : 0;
        FileOpenerCustomBox.Text = s.FileLinkCustomCommand ?? "";
        UpdateBlockSettingsEnabledState();
    }

    private void SaveBlockSettings(ShepherdSettings s)
    {
        s.CommandBlocksEnabled = BlocksEnabledCheck.IsChecked == true;
        s.CommandBlockGutter = BlocksGutterCheck.IsChecked == true;
        s.CommandBlockStickyHeader = BlocksStickyCheck.IsChecked == true;
        s.CommandBlockCollapse = BlocksCollapseCheck.IsChecked == true;
        s.FileLinksEnabled = FileLinksCheck.IsChecked == true;
        int index = FileOpenerCombo.SelectedIndex;
        s.FileLinkOpener = index >= 0 && index < FileOpenerModes.All.Count ? FileOpenerModes.All[index].Mode : FileOpenerModes.Auto;
        s.FileLinkCustomCommand = FileOpenerCustomBox.Text?.Trim() ?? "";
    }
}
