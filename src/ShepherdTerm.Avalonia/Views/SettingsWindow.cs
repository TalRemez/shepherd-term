using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Layouts;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>Seams for tests (temp agent config files, a temp preset store, a fixed font list).</summary>
public sealed class SettingsWindowOptions
{
    /// <summary>Claude Code's settings.json (default <c>~/.claude/settings.json</c>; tests pass a temp file).</summary>
    public string? ClaudeSettingsPath { get; init; }
    /// <summary>Codex's config.toml (default <c>~/.codex/config.toml</c>; tests pass a temp file).</summary>
    public string? CodexConfigPath { get; init; }
    /// <summary>Finds sterm.exe for the hook command (default <see cref="Core.Services.Integration.StermExeLocator.Find(string?, Func{string, string?}?, Func{string, bool}?)"/>).</summary>
    public Func<string?>? LocateStermExe { get; init; }
    /// <summary>Installed font families (default: Avalonia's system font collection).</summary>
    public Func<IEnumerable<string>>? Fonts { get; init; }
    /// <summary>The layout presets offered as the default for new workspaces.</summary>
    public LayoutPresetStore? Presets { get; init; }
    /// <summary>Whether updates install in-app (default: Windows only; elsewhere the notice links the download).</summary>
    public bool? UpdatesSupported { get; init; }
    /// <summary>This computer's release RID (default <see cref="Core.Services.Updates.UpdatePlatform.CurrentRid"/>; null result = no package, the card only says so).</summary>
    public Func<string?>? UpdateRid { get; init; }
    /// <summary>Whether the macOS Option-key card is shown (default: macOS only).</summary>
    public bool? MacKeyboard { get; init; }
    /// <summary>Asks before Reset to Defaults (default: a Yes/No box; tests answer directly).</summary>
    public Func<Task<bool>>? ConfirmReset { get; init; }
}

/// <summary>
/// Settings (port of the WPF SettingsWindow): every value is read from and written to
/// <see cref="SettingsService.Current"/> with the WPF window's keys, defaults, clamps and validation.
/// Only the keys shown here are written, so keys this window doesn't show keep
/// their values. <c>ShowDialog&lt;bool&gt;</c> returns true after a successful Save.
/// </summary>
public sealed partial class SettingsWindow : Window
{
    public static readonly string[] Sections = ["Appearance", "Terminal", "Behavior", "Keyboard", "Agent", "Notifications", "Highlighting", "About"];
    private static readonly int[] ScrollSpeedChoices = [1, 2, 3, 5];
    private static readonly string[] CursorStyles = ["bar", "block", "underline"];

    private readonly SettingsWindowOptions _options;
    private readonly Dictionary<string, StackPanel> _sections = [];
    private readonly Dictionary<string, Button> _nav = [];
    private string _currentSection = "Appearance";
    private bool _suppressThemeSync;

    // Appearance
    internal readonly AutoCompleteBox FontFamilyBox = new() { Width = 320, HorizontalAlignment = HorizontalAlignment.Left, FilterMode = AutoCompleteFilterMode.ContainsOrdinal, MinimumPrefixLength = 0 };
    internal readonly Slider FontSizeSlider = new() { Minimum = 9, Maximum = 28, TickFrequency = 1, IsSnapToTickEnabled = true, Width = 220 };
    private readonly TextBlock _fontSizeText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), FontSize = 12 };
    internal readonly ComboBox ThemeCombo = new() { Width = 220 };
    private readonly Border _themePreview = new() { Width = 60, Height = 30, Margin = new Thickness(12, 0, 0, 0), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) };
    private readonly TextBlock _themePreviewText = new() { Text = "Aa", FontSize = 13, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    internal readonly Slider OpacitySlider = new() { Minimum = 0.5, Maximum = 1.0, TickFrequency = 0.01, IsSnapToTickEnabled = true, Width = 200 };
    private readonly TextBlock _opacityText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), FontSize = 12 };
    internal readonly ComboBox CursorStyleCombo = new() { Width = 140, ItemsSource = CursorStyles };
    internal readonly CheckBox CursorBlinkCheck = SettingsKit.Check("Blink the cursor");

    // Terminal
    internal readonly ComboBox TerminalThemePresetCombo = new() { Width = 220 };
    internal readonly CheckBox UseCustomColorsCheck = SettingsKit.Check("Override preset colors");
    internal readonly ColorField BackgroundColor = new("Background");
    internal readonly ColorField ForegroundColor = new("Foreground");
    internal readonly ColorField CursorColor = new("Cursor");
    internal readonly ColorField SelectionColor = new("Selection");
    internal readonly ComboBox ShellCombo = new() { Width = 320 };
    internal readonly TextBox ShellArgsBox = SettingsKit.Text();
    internal readonly TextBox ScrollbackBox = SettingsKit.Text(width: 120);
    internal readonly ComboBox ScrollSpeedCombo = new() { Width = 220 };
    internal readonly CheckBox VisualBellCheck = SettingsKit.Check("Flash the pane on BEL");
    internal readonly CheckBox BracketedPasteCheck = SettingsKit.Check("Wrap pasted text in bracketed-paste markers");
    private List<ShellInfo> _shells = [];

    // Behavior
    internal readonly CheckBox RestoreSessionCheck = SettingsKit.Check("Restore previous session on startup");
    internal readonly CheckBox ConfirmCloseCheck = SettingsKit.Check("Ask before closing window");
    internal readonly CheckBox AutoCopyCheck = SettingsKit.Check("Copy to clipboard on text selection");
    internal readonly CheckBox CtrlClickUrlCheck = SettingsKit.Check($"Open URLs with {(Shortcuts.IsMac ? "⌘" : "Ctrl")}+Click");
    internal readonly TextBox AutoSaveBox = SettingsKit.Text(width: 120);
    internal readonly ComboBox DefaultPresetCombo = new() { Width = 320 };
    internal readonly TextBox LogRetentionDaysBox = SettingsKit.Text(width: 120);
    internal readonly CheckBox CaptureOnCloseCheck = SettingsKit.Check("Save terminal transcript when pane/surface/workspace/app closes");
    internal readonly CheckBox CaptureOnClearCheck = SettingsKit.Check("Save terminal transcript before Clear Terminal");
    internal readonly TextBox TranscriptRetentionDaysBox = SettingsKit.Text(width: 120);

    public SettingsWindow() : this("Appearance", null) { }

    public SettingsWindow(string initialSection = "Appearance", SettingsWindowOptions? options = null)
    {
        _options = options ?? new SettingsWindowOptions();
        SettingsKit.StyleDialog(this, "Settings", 780, 640);
        MinWidth = 640;
        MinHeight = 420;

        BuildAppearanceSection();
        BuildTerminalSection();
        BuildBehaviorSection();
        BuildKeyboardSection();
        BuildAgentSection();
        BuildAgentChatSection();
        BuildNotificationsSection();
        BuildHighlightingSection();
        BuildAboutSection();
        Content = BuildShell();

        LoadSettingsFrom(SettingsService.Current);
        ShowSection(Sections.Contains(initialSection) ? initialSection : "Appearance");

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close(false);
                e.Handled = true;
            }
        };
    }

    /// <summary>The section currently shown.</summary>
    public string CurrentSection => _currentSection;

    // ── Shell (nav | sections | buttons) ─────────────────────────

    private Control BuildShell()
    {
        var nav = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var name in Sections)
        {
            var button = new Button
            {
                Content = name,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(14, 9),
                Margin = new Thickness(4, 1),
                FontSize = 13,
            };
            button.Click += (_, _) => ShowSection(name);
            _nav[name] = button;
            nav.Children.Add(button);
        }

        var sectionsHost = new Panel();
        foreach (var section in _sections.Values)
            sectionsHost.Children.Add(section);
        var scroll = new ScrollViewer
        {
            Content = sectionsHost,
            Padding = new Thickness(24, 16),
            VerticalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };

        var main = new Grid { ColumnDefinitions = new ColumnDefinitions("160,1,*") };
        main.Children.Add(nav);
        var divider = new Border { Background = SettingsKit.Border };
        Grid.SetColumn(divider, 1);
        main.Children.Add(divider);
        Grid.SetColumn(scroll, 2);
        main.Children.Add(scroll);

        var reset = SettingsKit.Button("Reset to Defaults");
        ToolTip.SetTip(reset, "Reset every setting to its default (asks first; saved and applied right away)");
        reset.Click += async (_, _) => await ResetToDefaultsAsync();
        var cancel = SettingsKit.Button("Cancel");
        cancel.Click += (_, _) => Close(false);
        var save = SettingsKit.Button("Save", accent: true);
        save.Margin = new Thickness(0);
        save.Click += async (_, _) =>
        {
            if (Save() is { } error)
                await SettingsKit.ShowMessageAsync(this, "Settings", error);
            else
                Close(true);
        };
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        bar.Children.Add(reset);
        var right = SettingsKit.Horizontal(cancel, save);
        Grid.SetColumn(right, 1);
        bar.Children.Add(right);
        var bottom = new Border
        {
            BorderBrush = SettingsKit.Border,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 10),
            Child = bar,
        };

        var root = new DockPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        root.Children.Add(main);
        return root;
    }

    public void ShowSection(string section)
    {
        _currentSection = section;
        foreach (var (name, panel) in _sections)
            panel.IsVisible = name == section;
        foreach (var (name, button) in _nav)
        {
            bool active = name == section;
            button.Background = active ? SettingsKit.Brush("SidebarItemSelectedBrush", Color.FromRgb(0x25, 0x25, 0x47)) : Brushes.Transparent;
            button.Foreground = active ? SettingsKit.Foreground : SettingsKit.ForegroundDim;
            button.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
        }
    }

    private StackPanel Section(string name)
    {
        var panel = new StackPanel { IsVisible = false };
        panel.Children.Add(SettingsKit.Title(name == "Keyboard" ? "Keyboard Shortcuts" : name));
        _sections[name] = panel;
        return panel;
    }

    // ── Appearance ───────────────────────────────────────────────

    private void BuildAppearanceSection()
    {
        var s = Section("Appearance");
        FontFamilyBox.ItemsSource = InstalledFonts();
        s.Children.Add(SettingsKit.Row("Font Family", FontFamilyBox, bottom: 2));
        s.Children.Add(Indented(SettingsKit.Hint(
            "Windows Terminal's short Nerd Font names work too: \"CaskaydiaCove NF\" = Nerd Font, \"NFM\" = Nerd Font Mono, \"NFP\" = Nerd Font Propo. " +
            "Without the font, a monospace fallback is used and icons come from any installed Nerd Font.", 11.5)));

        FontSizeSlider.ValueChanged += (_, _) => _fontSizeText.Text = $"{(int)Math.Round(FontSizeSlider.Value)} px";
        s.Children.Add(SettingsKit.Row("Font Size", SettingsKit.Horizontal(FontSizeSlider, _fontSizeText)));

        ThemeCombo.ItemsSource = TerminalThemes.Names;
        ThemeCombo.SelectionChanged += (_, _) => OnThemeChanged(ThemeCombo, TerminalThemePresetCombo);
        _themePreview.BorderBrush = SettingsKit.Border;
        _themePreview.Child = _themePreviewText;
        s.Children.Add(SettingsKit.Row("Theme", SettingsKit.Horizontal(ThemeCombo, _themePreview)));
        s.Children.Add(BuildPaneHeaderRow());

        OpacitySlider.ValueChanged += (_, _) => _opacityText.Text = $"{OpacitySlider.Value:P0}";
        s.Children.Add(SettingsKit.Row("Opacity", SettingsKit.Horizontal(OpacitySlider, _opacityText)));
        s.Children.Add(SettingsKit.Row("Cursor Style", CursorStyleCombo));
        s.Children.Add(SettingsKit.Row("Cursor Blink", CursorBlinkCheck));

        var variant = global::Avalonia.Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant;
        s.Children.Add(SettingsKit.Row("System Theme", new TextBlock
        {
            Text = (variant == PlatformThemeVariant.Light ? "Light" : "Dark") + " (detected)",
            Foreground = SettingsKit.Foreground,
            VerticalAlignment = VerticalAlignment.Center,
        }));
    }

    private IReadOnlyList<string> InstalledFonts()
    {
        try
        {
            var names = _options.Fonts?.Invoke() ?? FontManager.Current.SystemFonts.Select(f => f.Name);
            return names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            return [];
        }
    }

    private static Control Indented(Control control)
    {
        control.Margin = new Thickness(SettingsKit.LabelWidth, control.Margin.Top, 0, control.Margin.Bottom);
        return control;
    }

    private void OnThemeChanged(ComboBox source, ComboBox mirror)
    {
        if (!_suppressThemeSync)
        {
            _suppressThemeSync = true;
            mirror.SelectedItem = source.SelectedItem;
            _suppressThemeSync = false;
        }
        UpdateThemePreview();
        RefreshCustomColorsFromPresetIfNeeded();
    }

    private string? SelectedThemeName => TerminalThemePresetCombo.SelectedItem as string ?? ThemeCombo.SelectedItem as string;

    private void UpdateThemePreview()
    {
        if (SelectedThemeName is not { } name)
            return;
        var theme = TerminalThemes.Get(name);
        _themePreview.Background = new SolidColorBrush(Color.FromRgb(theme.Background.R, theme.Background.G, theme.Background.B));
        _themePreviewText.Foreground = new SolidColorBrush(Color.FromRgb(theme.Foreground.R, theme.Foreground.G, theme.Foreground.B));
    }

    // ── Terminal ─────────────────────────────────────────────────

    private void BuildTerminalSection()
    {
        var s = Section("Terminal");
        TerminalThemePresetCombo.ItemsSource = TerminalThemes.Names;
        TerminalThemePresetCombo.SelectionChanged += (_, _) => OnThemeChanged(TerminalThemePresetCombo, ThemeCombo);
        s.Children.Add(SettingsKit.Row("Color Preset", TerminalThemePresetCombo));
        UseCustomColorsCheck.IsCheckedChanged += (_, _) =>
        {
            UpdateTerminalColorEditorsEnabledState();
            RefreshCustomColorsFromPresetIfNeeded();
        };
        s.Children.Add(SettingsKit.Row("Custom Colors", UseCustomColorsCheck));
        foreach (var field in TerminalColorFields)
        {
            field.Picked += async () => field.SetHex(await PickColorAsync(field.Hex));
            s.Children.Add(SettingsKit.Row(field.Name, field.Panel, bottom: 6));
        }
        var resetColors = SettingsKit.Button("Reset to preset");
        resetColors.Click += (_, _) => FillColorsFromPreset();
        s.Children.Add(Indented(SettingsKit.Horizontal(resetColors)));
        s.Children[^1].Margin = new Thickness(SettingsKit.LabelWidth, 0, 0, 14);

        _shells = SafeDetectShells();
        ShellCombo.ItemsSource = _shells.Select(sh => $"{sh.Name}  ({sh.Path})").ToList();
        s.Children.Add(SettingsKit.Row("Default Shell", ShellCombo));
        s.Children.Add(SettingsKit.Row("Shell Arguments", ShellArgsBox));
        s.Children.Add(SettingsKit.Row("Scrollback Lines", ScrollbackBox));
        // 0 = the Windows "lines per notch" setting (as in WPF); macOS/Linux have none, so 0 is 3 lines there.
        ScrollSpeedCombo.ItemsSource = new[] { ScrollSpeedDefaultLabel(Services.WheelScroll.SystemLinesPerNotch()) }
            .Concat(ScrollSpeedChoices.Select(n => n == 1 ? "1 line per notch" : $"{n} lines per notch"))
            .ToList();
        s.Children.Add(SettingsKit.Row("Scroll speed", ScrollSpeedCombo));
        s.Children.Add(SettingsKit.Row("Visual Bell", VisualBellCheck));
        s.Children.Add(SettingsKit.Row("Bracketed Paste", BracketedPasteCheck));
        s.Children.Add(BuildBlockSettingsCard());
    }

    internal static string ScrollSpeedDefaultLabel(int? systemLines) => systemLines is { } n
        ? $"Windows setting ({n} {(n == 1 ? "line" : "lines")})"
        : $"Default ({Services.WheelScroll.DefaultLinesPerNotch} lines per notch)";

    private ColorField[] TerminalColorFields => [BackgroundColor, ForegroundColor, CursorColor, SelectionColor];

    private static List<ShellInfo> SafeDetectShells()
    {
        try
        {
            return ShellDetector.DetectShells();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return [];
        }
    }

    private void UpdateTerminalColorEditorsEnabledState()
    {
        bool on = UseCustomColorsCheck.IsChecked == true;
        foreach (var field in TerminalColorFields)
            field.Panel.IsEnabled = on;
    }

    private void RefreshCustomColorsFromPresetIfNeeded()
    {
        if (UseCustomColorsCheck.IsChecked != true)
            FillColorsFromPreset();
    }

    private void FillColorsFromPreset()
    {
        if (TerminalThemePresetCombo.SelectedItem is not string presetName)
            return;
        var theme = TerminalThemes.Get(presetName);
        BackgroundColor.SetHex(TerminalThemes.ToHex(theme.Background));
        ForegroundColor.SetHex(TerminalThemes.ToHex(theme.Foreground));
        CursorColor.SetHex(TerminalThemes.ToHex(theme.CursorColor));
        SelectionColor.SetHex(TerminalThemes.ToHex(theme.SelectionBg));
    }

    internal async Task<string?> PickColorAsync(string? initial) =>
        IsVisible ? await ColorPickerWindow.PickAsync(this, initial) ?? initial : initial;

    // ── Behavior ─────────────────────────────────────────────────

    private void BuildBehaviorSection()
    {
        var s = Section("Behavior");
        s.Children.Add(SettingsKit.Row("Restore Session", RestoreSessionCheck));
        s.Children.Add(SettingsKit.Row("Confirm Close", ConfirmCloseCheck));
        s.Children.Add(SettingsKit.Row("Auto Copy", AutoCopyCheck));
        s.Children.Add(SettingsKit.Row(Shortcuts.IsMac ? "⌘+Click URLs" : "Ctrl+Click URLs", CtrlClickUrlCheck));
        s.Children.Add(SettingsKit.Row("Auto Save (sec)", AutoSaveBox));
        ToolTip.SetTip(DefaultPresetCombo, "New workspaces (Ctrl+N, +) start from this layout preset");
        s.Children.Add(SettingsKit.Card("Default layout", "New workspaces start from this layout preset. Manage presets with \"New workspace from preset…\" in the command palette or the workspace menu.",
            SettingsKit.Row("New workspaces", DefaultPresetCombo, bottom: 0)));
        s.Children.Add(BuildResumeCard());
        s.Children.Add(BuildUpdatesCard());
        s.Children.Add(SettingsKit.Row("Log Retention (days)", LogRetentionDaysBox));
        s.Children.Add(SettingsKit.Row("Capture On Close", CaptureOnCloseCheck));
        s.Children.Add(SettingsKit.Row("Capture On Clear", CaptureOnClearCheck));
        s.Children.Add(SettingsKit.Row("Capture Retention", TranscriptRetentionDaysBox));
    }

    private const string NoDefaultPreset = "(none: a single terminal)";

    private void LoadDefaultPreset(ShepherdSettings s)
    {
        var store = _options.Presets ?? ViewModels.MainViewModel.LayoutPresets;
        List<string> names;
        try
        {
            names = store.All().Select(p => p.Name).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            names = [];
        }
        var items = new List<string> { NoDefaultPreset };
        items.AddRange(names);
        // A default whose preset file is gone still shows (and stays) until the user picks another.
        if (!string.IsNullOrWhiteSpace(s.DefaultLayoutPreset) && !names.Contains(s.DefaultLayoutPreset, StringComparer.OrdinalIgnoreCase))
            items.Add(s.DefaultLayoutPreset);
        DefaultPresetCombo.ItemsSource = items;
        DefaultPresetCombo.SelectedItem = string.IsNullOrWhiteSpace(s.DefaultLayoutPreset)
            ? NoDefaultPreset
            : items.FirstOrDefault(n => string.Equals(n, s.DefaultLayoutPreset, StringComparison.OrdinalIgnoreCase));
    }

    // ── Keyboard / About ─────────────────────────────────────────

    private void BuildKeyboardSection()
    {
        var s = Section("Keyboard");
        if (ShowsMacKeyboardCard)
            s.Children.Add(BuildMacKeyboardCard());
        s.Children.Add(SettingsKit.Hint("Read-only list. Terminal keys that aren't listed go to the shell" + (Shortcuts.IsMac ? " (on macOS app shortcuts use ⌘, so every Ctrl key reaches the shell)." : ".")));
        s.Children.Add(ShortcutsWindow.BuildTable());
    }

    private void BuildAboutSection()
    {
        var s = Section("About");
        s.Children.Add(AboutWindow.BuildCard());
    }

    // ── Load / save ──────────────────────────────────────────────

    /// <summary>Fills the form from <paramref name="s"/> (Reset uses fresh defaults).</summary>
    internal void LoadSettingsFrom(ShepherdSettings s)
    {
        FontFamilyBox.Text = s.FontFamily;
        FontSizeSlider.Value = Math.Clamp(s.FontSize, 9, 28);
        _fontSizeText.Text = $"{(int)Math.Round(FontSizeSlider.Value)} px";

        _suppressThemeSync = true;
        var theme = TerminalThemes.Names.FirstOrDefault(n => string.Equals(n, s.ThemeName, StringComparison.OrdinalIgnoreCase));
        ThemeCombo.SelectedItem = theme;
        TerminalThemePresetCombo.SelectedItem = theme;
        _suppressThemeSync = false;

        OpacitySlider.Value = Math.Clamp(s.Opacity, 0.5, 1.0);
        _opacityText.Text = $"{OpacitySlider.Value:P0}";
        CursorStyleCombo.SelectedItem = CursorStyles.FirstOrDefault(c => string.Equals(c, s.CursorStyle, StringComparison.OrdinalIgnoreCase)) ?? "bar";
        CursorBlinkCheck.IsChecked = s.CursorBlink;
        LoadPaneHeaderSettings(s);

        var shellIndex = _shells.FindIndex(sh => string.Equals(sh.Path, s.DefaultShell, StringComparison.OrdinalIgnoreCase));
        ShellCombo.SelectedIndex = shellIndex >= 0 ? shellIndex : _shells.Count > 0 ? 0 : -1;
        ShellArgsBox.Text = s.DefaultShellArgs;
        ScrollbackBox.Text = s.ScrollbackLines.ToString();
        int speedIndex = Array.IndexOf(ScrollSpeedChoices, s.ScrollLinesPerNotch);
        ScrollSpeedCombo.SelectedIndex = s.ScrollLinesPerNotch <= 0 ? 0 : speedIndex >= 0 ? speedIndex + 1 : 0;
        VisualBellCheck.IsChecked = s.VisualBell;
        BracketedPasteCheck.IsChecked = s.BracketedPaste;

        RestoreSessionCheck.IsChecked = s.RestoreSessionOnStartup;
        ConfirmCloseCheck.IsChecked = s.ConfirmOnClose;
        AutoCopyCheck.IsChecked = s.AutoCopyOnSelect;
        CtrlClickUrlCheck.IsChecked = s.CtrlClickOpensUrls;
        AutoSaveBox.Text = s.AutoSaveIntervalSeconds.ToString();
        LoadDefaultPreset(s);
        LoadResumeSettings(s);
        LoadUpdateSettings(s);
        LogRetentionDaysBox.Text = Math.Clamp(s.CommandLogRetentionDays, 0, 3650).ToString();
        CaptureOnCloseCheck.IsChecked = s.CaptureTranscriptsOnClose;
        CaptureOnClearCheck.IsChecked = s.CaptureTranscriptsOnClear;
        TranscriptRetentionDaysBox.Text = Math.Clamp(s.TranscriptRetentionDays, 0, 3650).ToString();

        LoadAgentDashboardSettings(s);
        LoadAgentChatSettings(s);
        LoadQuickKeySettings(s);
        LoadBlockSettings(s);
        LoadAgentStatusSettings(s);
        LoadIntegrationSettings();
        LoadHighlightSettings(s);
        LoadMacKeyboardSettings(s);

        UseCustomColorsCheck.IsChecked = s.UseCustomTerminalColors;
        var preset = TerminalThemes.Get(s.ThemeName);
        BackgroundColor.SetHex(SettingsKit.NormalizeHexColor(s.CustomTerminalBackground) ?? TerminalThemes.ToHex(preset.Background));
        ForegroundColor.SetHex(SettingsKit.NormalizeHexColor(s.CustomTerminalForeground) ?? TerminalThemes.ToHex(preset.Foreground));
        CursorColor.SetHex(SettingsKit.NormalizeHexColor(s.CustomTerminalCursor) ?? TerminalThemes.ToHex(preset.CursorColor));
        SelectionColor.SetHex(SettingsKit.NormalizeHexColor(s.CustomTerminalSelection) ?? TerminalThemes.ToHex(preset.SelectionBg));
        UpdateTerminalColorEditorsEnabledState();
        UpdateThemePreview();
    }

    /// <summary>True once this window wrote settings outside Save (Reset to Defaults): the owner re-applies them even after Cancel.</summary>
    public bool SettingsWritten { get; private set; }

    /// <summary>
    /// Reset to Defaults, as in WPF: after a confirmation every setting goes back to its default and
    /// is written and applied at once (<see cref="SettingsService.Reset"/>), then the form shows it.
    /// Returns false when the user said no (nothing changes).
    /// </summary>
    internal async Task<bool> ResetToDefaultsAsync()
    {
        var confirm = _options.ConfirmReset ?? (() => SettingsKit.ConfirmAsync(this, "Reset to Defaults",
            "Reset every setting to its default? This is saved and applied right away.", "Reset", "Cancel"));
        if (!await confirm())
            return false;
        SettingsService.Reset();
        LoadSettingsFrom(SettingsService.Current);
        SettingsWritten = true;
        SettingsService.NotifyChanged();
        return true;
    }

    /// <summary>
    /// Validates the form and writes it into <see cref="SettingsService.Current"/>, saves the file and
    /// raises <see cref="SettingsService.SettingsChanged"/>. Returns an error message (and changes
    /// nothing) when a value is invalid, else null.
    /// </summary>
    internal string? Save()
    {
        // Validate first: an invalid key sequence or colour saves nothing.
        if (!TryReadQuickKeySettings(out var quickKeys, out var quickKeyError))
        {
            ShowSection("Agent");
            return quickKeyError;
        }
        if (!TryReadAgentChatSettings(out var agentChat, out var agentChatError))
        {
            ShowSection("Agent");
            return agentChatError;
        }

        var s = SettingsService.Current;
        var font = FontFamilyBox.Text?.Trim();
        if (!string.IsNullOrEmpty(font))
            s.FontFamily = font;
        s.FontSize = (int)Math.Round(FontSizeSlider.Value);
        s.ThemeName = SelectedThemeName ?? "Default Dark";
        s.Opacity = OpacitySlider.Value;
        s.CursorStyle = CursorStyleCombo.SelectedItem as string ?? "bar";
        s.CursorBlink = CursorBlinkCheck.IsChecked == true;
        SavePaneHeaderSettings(s);

        s.DefaultShell = ShellCombo.SelectedIndex >= 0 && ShellCombo.SelectedIndex < _shells.Count ? _shells[ShellCombo.SelectedIndex].Path : s.DefaultShell;
        s.DefaultShellArgs = ShellArgsBox.Text ?? "";
        if (int.TryParse(ScrollbackBox.Text, out int sb))
            s.ScrollbackLines = sb;
        s.ScrollLinesPerNotch = ScrollSpeedCombo.SelectedIndex > 0 ? ScrollSpeedChoices[ScrollSpeedCombo.SelectedIndex - 1] : 0;
        s.VisualBell = VisualBellCheck.IsChecked == true;
        s.BracketedPaste = BracketedPasteCheck.IsChecked == true;

        s.RestoreSessionOnStartup = RestoreSessionCheck.IsChecked == true;
        s.ConfirmOnClose = ConfirmCloseCheck.IsChecked == true;
        s.AutoCopyOnSelect = AutoCopyCheck.IsChecked == true;
        s.CtrlClickOpensUrls = CtrlClickUrlCheck.IsChecked == true;
        if (int.TryParse(AutoSaveBox.Text, out int asv))
            s.AutoSaveIntervalSeconds = asv;
        s.DefaultLayoutPreset = DefaultPresetCombo.SelectedItem is string preset && preset != NoDefaultPreset ? preset : "";
        SaveResumeSettings(s);
        SaveAgentDashboardSettings(s);
        SaveAgentChatSettings(s, agentChat);
        ApplyQuickKeySettings(s, quickKeys);
        SaveBlockSettings(s);
        SaveUpdateSettings(s);
        if (int.TryParse(LogRetentionDaysBox.Text, out int retentionDays))
            s.CommandLogRetentionDays = Math.Clamp(retentionDays, 0, 3650);
        s.CaptureTranscriptsOnClose = CaptureOnCloseCheck.IsChecked == true;
        s.CaptureTranscriptsOnClear = CaptureOnClearCheck.IsChecked == true;
        if (int.TryParse(TranscriptRetentionDaysBox.Text, out int transcriptRetention))
            s.TranscriptRetentionDays = Math.Clamp(transcriptRetention, 0, 3650);

        s.UseCustomTerminalColors = UseCustomColorsCheck.IsChecked == true;
        s.CustomTerminalBackground = SettingsKit.NormalizeHexColor(BackgroundColor.Hex) ?? "";
        s.CustomTerminalForeground = SettingsKit.NormalizeHexColor(ForegroundColor.Hex) ?? "";
        s.CustomTerminalCursor = SettingsKit.NormalizeHexColor(CursorColor.Hex) ?? "";
        s.CustomTerminalSelection = SettingsKit.NormalizeHexColor(SelectionColor.Hex) ?? "";

        SaveAgentStatusSettings(s);
        SaveHighlightSettings(s);
        SaveMacKeyboardSettings(s);

        SettingsService.Save();
        SettingsService.NotifyChanged();
        return null;
    }

    /// <summary>A colour row: swatch, hex box (normalized on save) and Pick.</summary>
    internal sealed class ColorField
    {
        private readonly Border _swatch = new() { Width = 30, Height = 22, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 8, 0) };
        private readonly TextBlock _glyph = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.Bold, FontSize = 12 };

        public ColorField(string name, string? glyph = null)
        {
            Name = name;
            Box = SettingsKit.Text(width: 120);
            Box.Margin = new Thickness(0, 0, 8, 0);
            global::Avalonia.Automation.AutomationProperties.SetName(Box, name + " color");
            _swatch.BorderBrush = SettingsKit.Border;
            _glyph.Text = glyph ?? "";
            _swatch.Child = _glyph;
            Pick = SettingsKit.Button("Pick");
            Pick.Click += (_, _) => Picked?.Invoke();
            Box.TextChanged += (_, _) =>
            {
                UpdateSwatch();
                // TextChanged can arrive after SetHex returned, so a flag around the assignment isn't
                // enough: only text that differs from what the code set counts as an edit.
                if (!string.Equals(Box.Text, _setByCode, StringComparison.Ordinal))
                    Edited?.Invoke();
            };
            Panel = SettingsKit.Horizontal(_swatch, Box, Pick);
        }

        public string Name { get; }
        public TextBox Box { get; }
        public Button Pick { get; }
        public StackPanel Panel { get; }
        public string? Hex => Box.Text;
        /// <summary>The non-colour cue drawn inside the swatch (agent status: ⟳, •, !).</summary>
        public string GlyphText => _glyph.Text ?? "";
        public IBrush? SwatchBrush => _swatch.Background;
        public event Action? Picked;
        /// <summary>Raised when the user (not <see cref="SetHex"/>) changed the hex text.</summary>
        public event Action? Edited;
        private string? _setByCode;

        public void SetHex(string? hex)
        {
            if (SettingsKit.NormalizeHexColor(hex) is not { } normalized || normalized == Box.Text)
                return;
            _setByCode = normalized;
            Box.Text = normalized;
            UpdateSwatch();
        }

        private void UpdateSwatch()
        {
            if (SettingsKit.ParseColor(Box.Text) is { } color)
            {
                _swatch.Background = new SolidColorBrush(color);
                _glyph.Foreground = SettingsKit.ReadableOn(color);
            }
        }
    }
}
