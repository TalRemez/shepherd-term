using Avalonia.Controls;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>The macOS "Option key" card in Keyboard (shown on macOS only; tests can force it).</summary>
public sealed partial class SettingsWindow
{
    internal readonly CheckBox OptionAsMetaCheck = SettingsKit.Check("Use Option as Meta key");

    /// <summary>Whether the macOS keyboard card is in the window.</summary>
    internal bool ShowsMacKeyboardCard => _options.MacKeyboard ?? OperatingSystem.IsMacOS();

    private Border BuildMacKeyboardCard() => SettingsKit.Card("Option key (macOS)",
        "On: Option+key sends Esc and the key (Option+B / Option+F move by word in the shell, Option+Backspace deletes a word). " +
        "Off: Option types characters (Option+F = ƒ) and accent keys (Option+E, then E = é).",
        SettingsKit.Row("Option as Meta", OptionAsMetaCheck, bottom: 0));

    private void LoadMacKeyboardSettings(ShepherdSettings s) => OptionAsMetaCheck.IsChecked = s.OptionAsMeta;

    private void SaveMacKeyboardSettings(ShepherdSettings s)
    {
        if (ShowsMacKeyboardCard)
            s.OptionAsMeta = OptionAsMetaCheck.IsChecked == true;
    }
}
