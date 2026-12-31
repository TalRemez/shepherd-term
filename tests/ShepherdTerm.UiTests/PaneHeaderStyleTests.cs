using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FluentAssertions;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Config;
using Xunit;

namespace ShepherdTerm.UiTests;

/// <summary>
/// Settings → Appearance → Pane header: the strip at the top of each pane takes the user's
/// background, the title gets black or white for contrast, and the default keeps today's brushes.
/// (The status-accent checks live in <see cref="ActivityVisualsTests"/>, which owns the static
/// activity options.)
/// </summary>
public class PaneHeaderStyleTests
{
    private static readonly Color DarkText = Color.FromRgb(0x11, 0x18, 0x27);
    // Frozen: the tests run on different STA threads.
    private static readonly SolidColorBrush ThemeHeader = Frozen(Color.FromRgb(0x22, 0x22, 0x30));
    private static readonly SolidColorBrush ThemeTitle = Frozen(Color.FromRgb(0xE0, 0xE0, 0xE0));
    private static readonly SolidColorBrush ThemeDim = Frozen(Color.FromRgb(0x80, 0x80, 0x80));

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color ColorOf(Brush brush) => ((SolidColorBrush)brush).Color;

    /// <summary>A header shaped like SplitPaneContainer.BuildLeaf's (theme brushes as the defaults).</summary>
    internal static (Border Header, TextBlock Title, Button Close, ActivityBadge Badge) NewHeader()
    {
        var header = new Border { Background = ThemeHeader, Height = 22, Padding = new Thickness(8, 2, 8, 2) };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var focus = new Border { Width = 3, Height = 12, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 0, 6, 0), Background = Brushes.SlateBlue };
        var title = new TextBlock { Text = "claude: refactor parser", FontSize = 11, Foreground = ThemeTitle, VerticalAlignment = VerticalAlignment.Center };
        var badge = new ActivityBadge { Margin = new Thickness(6, 0, 4, 0) };
        var close = new Button { Content = "✕", FontSize = 10, Width = 18, Height = 18, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = ThemeDim };
        Grid.SetColumn(title, 1);
        Grid.SetColumn(badge, 2);
        Grid.SetColumn(close, 3);
        grid.Children.Add(focus);
        grid.Children.Add(title);
        grid.Children.Add(badge);
        grid.Children.Add(close);
        header.Child = grid;
        return (header, title, close, badge);
    }

    [Fact]
    public void Default_KeepsTheThemeBrushes() => Sta.Run(() =>
    {
        var (header, title, close, _) = NewHeader();
        new PaneHeaderStyle(header, title, close).Apply(PaneHeaderOptions.FromSettings(new ShepherdSettings()));

        header.Background.Should().BeSameAs(ThemeHeader, "an empty setting is today's look");
        title.Foreground.Should().BeSameAs(ThemeTitle);
        close.Foreground.Should().BeSameAs(ThemeDim);
    });

    [Fact]
    public void FromSettings_EmptyOrInvalid_IsDefault()
    {
        PaneHeaderOptions.FromSettings(new ShepherdSettings()).IsDefault.Should().BeTrue();
        PaneHeaderOptions.FromSettings(new ShepherdSettings { PaneHeaderBackground = "not a color" }).IsDefault.Should().BeTrue();
        PaneHeaderOptions.FromSettings(new ShepherdSettings { PaneHeaderBackground = "#FF1E3A8A" }).Background
            .Should().Be(Color.FromRgb(0x1E, 0x3A, 0x8A));
        PaneHeaderOptions.FromSettings(new ShepherdSettings { PaneHeaderBackground = "1E3A8A" }).Background
            .Should().Be(Color.FromRgb(0x1E, 0x3A, 0x8A), "hand-edited values without # still work");
    }

    [Fact]
    public void NewPane_GetsTheCustomBackground() => Sta.Run(() =>
    {
        var (header, title, close, _) = NewHeader();
        new PaneHeaderStyle(header, title, close).Apply(new PaneHeaderOptions { Background = Color.FromRgb(0x1E, 0x3A, 0x8A) });

        ColorOf(header.Background).Should().Be(Color.FromRgb(0x1E, 0x3A, 0x8A));
    });

    [Fact]
    public void ExistingPane_FollowsChangesAndReset() => Sta.Run(() =>
    {
        var (header, title, close, _) = NewHeader();
        var style = new PaneHeaderStyle(header, title, close);
        style.Apply(new PaneHeaderOptions());

        // Settings applied while the pane is open (SplitPaneContainer.RefreshHeaderStyles).
        style.Apply(new PaneHeaderOptions { Background = Color.FromRgb(0xFD, 0xE6, 0x8A) });
        ColorOf(header.Background).Should().Be(Color.FromRgb(0xFD, 0xE6, 0x8A));

        style.Apply(new PaneHeaderOptions());
        header.Background.Should().BeSameAs(ThemeHeader, "Reset restores the theme brush");
        title.Foreground.Should().BeSameAs(ThemeTitle);
        close.Foreground.Should().BeSameAs(ThemeDim);
    });

    [Fact]
    public void Settings_Set_RaisesChangedOnlyOnARealChange()
    {
        var before = PaneHeaderSettings.Current;
        int raised = 0;
        void Count() => raised++;
        PaneHeaderSettings.Changed += Count;
        try
        {
            var custom = new PaneHeaderOptions { Background = Color.FromRgb(1, 2, 3) };
            PaneHeaderSettings.Set(custom);
            PaneHeaderSettings.Set(custom with { });
            raised.Should().Be(1);
            PaneHeaderSettings.Current.Should().Be(custom);
        }
        finally
        {
            PaneHeaderSettings.Changed -= Count;
            PaneHeaderSettings.Set(before);
        }
    }

    [Theory]
    [InlineData(0x1E, 0x3A, 0x8A, false)] // dark blue → white title
    [InlineData(0x00, 0x00, 0x00, false)]
    [InlineData(0xFD, 0xE6, 0x8A, true)]  // light yellow → dark title
    [InlineData(0xFF, 0xFF, 0xFF, true)]
    public void BackgroundOnly_PicksAContrastingTitle(byte r, byte g, byte b, bool darkText) => Sta.Run(() =>
    {
        var (header, title, close, _) = NewHeader();
        new PaneHeaderStyle(header, title, close).Apply(new PaneHeaderOptions { Background = Color.FromRgb(r, g, b) });

        ColorOf(title.Foreground).Should().Be(darkText ? DarkText : Colors.White);
        ColorOf(close.Foreground).Should().Be(darkText ? DarkText : Colors.White, "the close button follows the title");
    });

    [Fact]
    public void ExplicitForeground_Wins() => Sta.Run(() =>
    {
        var (header, title, close, _) = NewHeader();
        new PaneHeaderStyle(header, title, close).Apply(new PaneHeaderOptions
        {
            Background = Color.FromRgb(0x1E, 0x3A, 0x8A),
            Foreground = Color.FromRgb(0xFD, 0xE6, 0x8A),
        });
        ColorOf(title.Foreground).Should().Be(Color.FromRgb(0xFD, 0xE6, 0x8A));
    });

    [Fact]
    public void ForegroundOnly_KeepsTheThemeBackground() => Sta.Run(() =>
    {
        var (header, title, close, _) = NewHeader();
        new PaneHeaderStyle(header, title, close).Apply(new PaneHeaderOptions { Foreground = Color.FromRgb(0xFD, 0xE6, 0x8A) });
        header.Background.Should().BeSameAs(ThemeHeader);
        ColorOf(title.Foreground).Should().Be(Color.FromRgb(0xFD, 0xE6, 0x8A));
    });
}
