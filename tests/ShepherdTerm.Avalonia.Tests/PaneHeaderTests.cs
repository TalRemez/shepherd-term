using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using FluentAssertions;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Views;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Layouts;
using ShepherdTerm.Core.Terminal;
using ShepherdTerm.Rendering;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>
/// Settings → Appearance → Pane header (port of the WPF feature): the header strip takes the
/// user's background, the title gets black or white for contrast, the default keeps the theme
/// brushes, the status accent (header bottom border) is never touched, and the sticky command
/// header uses the same colors.
/// </summary>
public class PaneHeaderTests
{
    private static readonly Color DarkText = Color.FromRgb(0x11, 0x18, 0x27);
    private static readonly IBrush ThemeHeader = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x30));
    private static readonly IBrush ThemeTitle = new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0));
    private static readonly IBrush ThemeDim = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));

    private static (Border Header, TextBlock Title, Button Close) NewHeader()
    {
        var title = new TextBlock { Text = "claude: refactor parser", Foreground = ThemeTitle };
        var close = new Button { Content = "✕", Foreground = ThemeDim };
        var header = new Border { Background = ThemeHeader, Child = new StackPanel { Children = { title, close } } };
        return (header, title, close);
    }

    private static Color ColorOf(IBrush? brush) => ((ISolidColorBrush)brush!).Color;

    private static PaneHeaderColors Background(byte r, byte g, byte b) => new(new TerminalColor(r, g, b), null);

    [AvaloniaFact]
    public void Default_KeepsTheThemeBrushes()
    {
        var (header, title, close) = NewHeader();
        new PaneHeaderStyle(header, title, close).Apply(PaneHeaderColors.FromSettings(new ShepherdSettings()));

        header.Background.Should().BeSameAs(ThemeHeader);
        title.Foreground.Should().BeSameAs(ThemeTitle);
        close.Foreground.Should().BeSameAs(ThemeDim);
    }

    [AvaloniaTheory]
    [InlineData(0x1E, 0x3A, 0x8A, false)] // dark blue → white title
    [InlineData(0xFD, 0xE6, 0x8A, true)]  // light yellow → dark title
    public void BackgroundOnly_PicksAContrastingTitle(byte r, byte g, byte b, bool darkText)
    {
        var (header, title, close) = NewHeader();
        new PaneHeaderStyle(header, title, close).Apply(Background(r, g, b));

        ColorOf(header.Background).Should().Be(Color.FromRgb(r, g, b));
        ColorOf(title.Foreground).Should().Be(darkText ? DarkText : Colors.White);
        ColorOf(close.Foreground).Should().Be(darkText ? DarkText : Colors.White, "the close button follows the title");
    }

    [AvaloniaFact]
    public void ExplicitForeground_Wins_AndResetRestoresTheTheme()
    {
        var (header, title, close) = NewHeader();
        var style = new PaneHeaderStyle(header, title, close);
        style.Apply(new PaneHeaderColors(new TerminalColor(0x1E, 0x3A, 0x8A), new TerminalColor(0xFD, 0xE6, 0x8A)));
        ColorOf(title.Foreground).Should().Be(Color.FromRgb(0xFD, 0xE6, 0x8A));

        style.Apply(PaneHeaderColors.Default);
        header.Background.Should().BeSameAs(ThemeHeader);
        title.Foreground.Should().BeSameAs(ThemeTitle);
        close.Foreground.Should().BeSameAs(ThemeDim);
    }

    [AvaloniaFact]
    public void HeaderColor_LeavesTheStatusAccentAlone()
    {
        var (header, title, close) = NewHeader();
        var frame = new Border();
        var chrome = new PaneActivityChrome(header, frame, new ActivityBadge(), Brushes.Gray);
        chrome.Apply(ShepherdTerm.Core.Services.PaneActivity.NeedsInput, acknowledged: true);
        var accent = header.BorderBrush;

        new PaneHeaderStyle(header, title, close).Apply(Background(0xFD, 0xE6, 0x8A));

        header.BorderBrush.Should().BeSameAs(accent, "the status line under the header is owned by PaneActivityChrome");
        chrome.Badge.State.Should().Be(ShepherdTerm.Core.Services.PaneActivity.NeedsInput);
    }

    [AvaloniaFact]
    public void Settings_Set_RaisesChangedOnlyOnARealChange()
    {
        var before = PaneHeaderSettings.Current;
        int raised = 0;
        void Count() => raised++;
        PaneHeaderSettings.Changed += Count;
        try
        {
            PaneHeaderSettings.Set(Background(1, 2, 3));
            PaneHeaderSettings.Set(Background(1, 2, 3));
            raised.Should().Be(1);
        }
        finally
        {
            PaneHeaderSettings.Changed -= Count;
            PaneHeaderSettings.Set(before);
        }
    }

    [AvaloniaFact]
    public void StickyHeader_FollowsThePaneHeaderColor()
    {
        using var h = new ViewHarness(BlockOptions.AllOn);
        h.Feed(ViewHarness.HideCursor + ViewHarness.Run("build", string.Concat(Enumerable.Range(1, 40).Select(i => $"step {i}\r\n")), 0) + ViewHarness.Prompt);
        h.Frame();
        h.View.ScrollByLines(-15);

        var themed = h.Frame();
        h.View.StickyHeaderBlock.Should().NotBeNull();
        var themedBg = StickyBackground(themed);
        var bg = h.View.ThemeBackgroundColor;
        themedBg.Should().Be(Argb.FromRgb((byte)(bg.R + 18), (byte)(bg.G + 18), (byte)(bg.B + 22)), "default: derived from the terminal background as before");

        h.View.StickyHeaderColors = Background(0xFD, 0xE6, 0x8A);
        var colored = h.Frame();
        StickyBackground(colored).Should().Be(Argb.FromRgb(0xFD, 0xE6, 0x8A));
        TopGlyphColors(colored).Should().Contain(Argb.FromRgb(0x11, 0x18, 0x27), "light background → dark command text");
    }

    private static uint StickyBackground(TerminalFrame frame)
    {
        for (int i = 0; i < frame.DecorationCount; i++)
            if (frame.Decorations[i] is { Row: 0, Kind: RectKind.Cell } d)
                return d.Argb;
        throw new InvalidOperationException("no sticky header background");
    }

    private static List<uint> TopGlyphColors(TerminalFrame frame) =>
        Enumerable.Range(0, frame.TopGlyphCount).Select(i => frame.TopGlyphs[i]).Where(g => g.CodePoint != '✓' && g.Col >= 0).Select(g => g.Argb).ToList();

    [AvaloniaFact]
    public void SettingsWindow_LoadsAndSavesThePaneHeaderColors()
    {
        SettingsService.Reset();
        var dir = Path.Combine(Path.GetTempPath(), "sterm-paneheader-" + Guid.NewGuid().ToString("N"));
        try
        {
            SettingsService.Current.PaneHeaderBackground = "1E3A8A";
            var window = new SettingsWindow("Appearance", new SettingsWindowOptions
            {
                ClaudeSettingsPath = Path.Combine(dir, "claude.json"),
                CodexConfigPath = Path.Combine(dir, "config.toml"),
                LocateStermExe = () => null,
                Fonts = () => ["Consolas"],
                Presets = new LayoutPresetStore(Path.Combine(dir, "layouts")),
            });

            window.PaneHeaderBackgroundBox.Text.Should().Be("#FF1E3A8A");
            window.PaneHeaderForegroundBox.Text.Should().BeEmpty();
            ColorOf(window.PaneHeaderPreview.Background).Should().Be(Color.FromRgb(0x1E, 0x3A, 0x8A));
            ColorOf(window.PaneHeaderPreviewText.Foreground).Should().Be(Colors.White, "dark background → white title");

            window.PaneHeaderForegroundBox.Text = "#FDE68A";
            window.Save().Should().BeNull();
            SettingsService.Current.PaneHeaderForeground.Should().Be("#FFFDE68A");

            window.ResetPaneHeaderColors();
            window.Save().Should().BeNull();
            SettingsService.Current.PaneHeaderBackground.Should().BeEmpty("empty = the theme look");
            SettingsService.Current.PaneHeaderForeground.Should().BeEmpty();
        }
        finally
        {
            SettingsService.Reset();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
