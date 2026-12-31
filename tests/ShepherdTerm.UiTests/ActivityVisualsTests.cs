using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using ShepherdTerm.ViewModels;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace ShepherdTerm.UiTests;

/// <summary>
/// Agent status visuals: pane accent brushes, badge glyphs (the non-color cues), the workspace
/// flash storyboard and its static fallback. The options are a process-wide static, so every test
/// that changes them lives in this class (xUnit runs a class's tests one at a time).
/// </summary>
public class ActivityVisualsTests(ITestOutputHelper output)
{
    private static readonly Color Blue = Color.FromRgb(0x3B, 0x82, 0xF6);
    private static readonly Color Black = Color.FromRgb(0x11, 0x18, 0x27);
    private static readonly Color Red = Color.FromRgb(0xEF, 0x44, 0x44);
    private static readonly Color Yellow = Color.FromRgb(0xFA, 0xCC, 0x15);

    private static void WithOptions(ActivityVisualOptions options, Action body) => Sta.Run(() =>
    {
        ActivityVisualSettings.Set(options);
        try { body(); }
        finally { ActivityVisualSettings.Set(new ActivityVisualOptions()); }
    });

    private static Color ColorOf(Brush brush) => ((SolidColorBrush)brush).Color;

    private static PaneActivityChrome NewPane(out Border header, out Border frame)
    {
        header = new Border();
        frame = new Border { BorderBrush = Brushes.Gray };
        return new PaneActivityChrome(header, frame, new ActivityBadge(), Brushes.Gray);
    }

    [Fact]
    public void Pane_NeedsInputAcknowledged_StaysMarkedButStopsPulsing() => WithOptions(new ActivityVisualOptions(), () =>
    {
        var chrome = NewPane(out _, out var frame);

        chrome.Apply(PaneActivity.NeedsInput);
        chrome.IsPulsing.Should().BeTrue();
        chrome.Badge.IsPulsing.Should().BeTrue();

        // Clicking/focusing the pane acknowledges it: still red with "!", no pulse.
        chrome.Apply(PaneActivity.NeedsInput, acknowledged: true);
        chrome.IsPulsing.Should().BeFalse();
        chrome.Badge.IsPulsing.Should().BeFalse();
        chrome.Badge.GlyphText.Should().Be("!");
        frame.BorderBrush.Should().NotBe(Brushes.Gray);
    });

    [Fact]
    public void PaneHeader_GetsTheBrushOfEachState() => WithOptions(new ActivityVisualOptions(), () =>
    {
        var chrome = NewPane(out _, out var frame);

        chrome.Apply(PaneActivity.Working);
        ColorOf(chrome.HeaderAccent).Should().Be(Blue);
        ColorOf(frame.BorderBrush).Should().Be(Blue);

        chrome.Apply(PaneActivity.NeedsInput);
        ColorOf(chrome.HeaderAccent).Should().Be(Red);
        ColorOf(frame.BorderBrush).Should().Be(Red);
        chrome.IsPulsing.Should().BeTrue();

        chrome.Apply(PaneActivity.Idle);
        ColorOf(chrome.HeaderAccent).Should().Be(Black, "idle is dark and neutral");
        frame.BorderBrush.Should().BeSameAs(Brushes.Gray, "no colored frame when idle");

        chrome.Apply(PaneActivity.None);
        chrome.HeaderAccent.Should().BeSameAs(Brushes.Transparent);
        frame.BorderBrush.Should().BeSameAs(Brushes.Gray, "plain shells keep today's look");
    });

    [Fact]
    public void PaneHeader_NeedsInput_PulsesBrightness() => WithOptions(new ActivityVisualOptions(), () =>
    {
        var chrome = NewPane(out _, out _);
        chrome.Apply(PaneActivity.NeedsInput);
        var brush = (SolidColorBrush)chrome.HeaderAccent;
        brush.HasAnimatedProperties.Should().BeTrue("the pulse animates opacity (40% → 100%), not only hue");
    });

    [Fact]
    public void PaneHeader_UsesColorBlindPreset() => WithOptions(
        ActivityVisualOptions.FromSettings(new ShepherdSettings { AgentStatusPreset = AgentStatusColors.ColorBlindPreset }, animations: true), () =>
    {
        var chrome = NewPane(out _, out _);
        chrome.Apply(PaneActivity.NeedsInput);
        ColorOf(chrome.HeaderAccent).Should().Be(Yellow);
        chrome.Apply(PaneActivity.Idle);
        ColorOf(chrome.HeaderAccent).Should().Be(Color.FromRgb(0x9C, 0xA3, 0xAF));
    });

    [Fact]
    public void PaneHeader_StatusOff_LooksLikeToday() => WithOptions(new ActivityVisualOptions { Enabled = false }, () =>
    {
        var chrome = NewPane(out _, out var frame);
        chrome.Apply(PaneActivity.NeedsInput);
        chrome.HeaderAccent.Should().BeSameAs(Brushes.Transparent);
        frame.BorderBrush.Should().BeSameAs(Brushes.Gray);
        chrome.Badge.Visibility.Should().Be(Visibility.Collapsed);
    });

    [Fact]
    public void Badge_HasANonColorCuePerState() => WithOptions(new ActivityVisualOptions(), () =>
    {
        var badge = new ActivityBadge { State = PaneActivity.Working };
        badge.Visibility.Should().Be(Visibility.Visible);
        badge.GlyphText.Should().Be(ActivityVisualSettings.WorkingSpinner);
        badge.IsSpinning.Should().BeTrue();
        ColorOf(badge.DotFill).Should().Be(Blue);

        badge.State = PaneActivity.NeedsInput;
        badge.GlyphText.Should().Be("!");
        badge.IsPulsing.Should().BeTrue();
        badge.IsSpinning.Should().BeFalse();
        ColorOf(badge.DotFill).Should().Be(Red);

        badge.State = PaneActivity.Idle;
        badge.GlyphText.Should().BeEmpty();
        badge.IsPulsing.Should().BeFalse();
        ColorOf(badge.DotFill).Should().Be(Black);
        badge.Visibility.Should().Be(Visibility.Visible, "a dark dot with an outline");

        badge.State = PaneActivity.None;
        badge.Visibility.Should().Be(Visibility.Collapsed);
    });

    [Fact]
    public void Badge_AnimationsOff_StaticSpinnerGlyph_NoPulse() => WithOptions(new ActivityVisualOptions { Animations = false }, () =>
    {
        var badge = new ActivityBadge { State = PaneActivity.Working };
        badge.GlyphText.Should().Be(ActivityVisualSettings.WorkingStatic);
        badge.IsSpinning.Should().BeFalse();

        badge.State = PaneActivity.NeedsInput;
        badge.GlyphText.Should().Be("!", "the ! badge stays without motion");
        badge.IsPulsing.Should().BeFalse();
    });

    [Fact]
    public void Badge_GlyphsOff_ColorOnly() => WithOptions(new ActivityVisualOptions { Glyphs = false }, () =>
    {
        var badge = new ActivityBadge { State = PaneActivity.NeedsInput };
        badge.GlyphText.Should().BeEmpty();
        badge.IsPulsing.Should().BeTrue();
    });

    [Fact]
    public void Badge_TellsScreenReadersAndTooltips() => WithOptions(new ActivityVisualOptions(), () =>
    {
        var badge = new ActivityBadge { State = PaneActivity.NeedsInput };
        AutomationProperties.GetName(badge).Should().Be("Agent status: Needs you");
        badge.ToolTip.Should().Be("Agent status: Needs you");

        badge.Description = "2 panes need you · 1 working";
        AutomationProperties.GetName(badge).Should().Be("2 panes need you · 1 working");
        badge.ToolTip.Should().Be("2 panes need you · 1 working");
    });

    [Fact]
    public void TabBadge_HiddenWhenTabDotsOff() => WithOptions(new ActivityVisualOptions { TabDots = false }, () =>
    {
        new ActivityBadge { Kind = ActivityBadgeKind.Tab, State = PaneActivity.Working }.Visibility.Should().Be(Visibility.Collapsed);
        new ActivityBadge { Kind = ActivityBadgeKind.Workspace, State = PaneActivity.Working }.Visibility.Should().Be(Visibility.Visible);
    });

    [Fact]
    public void Badge_ExclamationIsDarkOnYellow() => WithOptions(
        ActivityVisualOptions.FromSettings(new ShepherdSettings { AgentStatusPreset = AgentStatusColors.ColorBlindPreset }, animations: true), () =>
    {
        ActivityVisualSettings.ContrastOn(Yellow).Should().NotBe(Colors.White);
        ActivityVisualSettings.ContrastOn(Red).Should().Be(Colors.White);
    });

    [Fact]
    public void WorkspaceFlash_StartsAndStopsItsStoryboard() => WithOptions(new ActivityVisualOptions(), () =>
    {
        var flash = new AttentionFlash();
        flash.IsFlashing.Should().BeFalse();

        flash.NeedsAttention = true;
        flash.IsFlashing.Should().BeTrue();
        // The storyboard's clocks drive the highlight's brightness (offscreen there is no render
        // tick to advance them, so check that they are attached rather than their current value).
        flash.Background.HasAnimatedProperties.Should().BeTrue();
        flash.BorderBrush.HasAnimatedProperties.Should().BeTrue();
        ColorOf(flash.Background).Should().Be(Red);
        flash.IsStaticHighlight.Should().BeFalse();

        flash.NeedsAttention = false;
        flash.IsFlashing.Should().BeFalse();
        flash.FlashStoryboard.Should().BeNull();
        flash.Background.Should().BeSameAs(Brushes.Transparent);
    });

    [Fact]
    public void WorkspaceFlash_PeriodIsAboutOneSecond() => WithOptions(new ActivityVisualOptions(), () =>
    {
        var flash = new AttentionFlash { NeedsAttention = true };
        var animation = (DoubleAnimation)flash.FlashStoryboard!.Children[0];
        (animation.Duration.TimeSpan * (animation.AutoReverse ? 2 : 1)).Should().Be(TimeSpan.FromSeconds(1));
        animation.RepeatBehavior.Should().Be(RepeatBehavior.Forever);
    });

    [Fact]
    public void WorkspaceFlash_SettingOff_DoesNotFlash() => WithOptions(new ActivityVisualOptions { FlashWorkspaces = false }, () =>
    {
        var flash = new AttentionFlash { NeedsAttention = true };
        flash.IsFlashing.Should().BeFalse();
        flash.IsStaticHighlight.Should().BeFalse();
        flash.Background.Should().BeSameAs(Brushes.Transparent);
    });

    [Fact]
    public void WorkspaceFlash_SettingTurnedOffWhileFlashing_Stops() => WithOptions(new ActivityVisualOptions(), () =>
    {
        var flash = new AttentionFlash { NeedsAttention = true };
        flash.IsFlashing.Should().BeTrue();
        ActivityVisualSettings.Set(new ActivityVisualOptions { FlashWorkspaces = false });
        flash.Update(); // what the Changed subscription does once the item is loaded
        flash.IsFlashing.Should().BeFalse();
    });

    [Fact]
    public void WorkspaceFlash_AnimationsOff_StaticHighlight() => WithOptions(new ActivityVisualOptions { Animations = false }, () =>
    {
        var flash = new AttentionFlash { NeedsAttention = true };
        flash.IsFlashing.Should().BeFalse();
        flash.IsStaticHighlight.Should().BeTrue();
        var background = (SolidColorBrush)flash.Background;
        Color.FromRgb(background.Color.R, background.Color.G, background.Color.B).Should().Be(Red);
        ColorOf(flash.BorderBrush).Should().Be(Red);
    });

    [Fact]
    public void WorkspaceSidebarItem_HostsTheFlashAndBadge()
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        typeof(WorkspaceSidebarItem).GetField("AttentionHighlight", flags)!.FieldType.Should().Be(typeof(AttentionFlash));
        typeof(WorkspaceSidebarItem).GetField("ActivityIndicator", flags)!.FieldType.Should().Be(typeof(ActivityBadge));
    }

    [Fact]
    public void StatusBarText_Counts()
    {
        MainViewModel.StatusBarActivityText(2, 1).Should().Be("● 2 need you · 1 working");
        MainViewModel.StatusBarActivityText(1, 0).Should().Be("● 1 needs you");
        MainViewModel.StatusBarActivityText(0, 0).Should().BeEmpty();
    }

    [Fact]
    public void Options_FromDefaultSettings_AreAllOn()
    {
        var o = ActivityVisualOptions.FromSettings(new ShepherdSettings(), animations: true);
        (o.Enabled, o.Glyphs, o.Pulse, o.FlashWorkspaces, o.TabDots).Should().Be((true, true, true, true, true));
        (o.Working, o.Idle, o.NeedsInput).Should().Be((Blue, Black, Red));
    }

    // ── Custom pane header color (Settings → Appearance → Pane header) ──

    private static readonly Color CustomHeader = Color.FromRgb(0x1E, 0x3A, 0x8A);

    [Theory]
    [InlineData(0x1E, 0x3A, 0x8A)]
    [InlineData(0xEF, 0x44, 0x44)] // even the needs-you red itself
    public void PaneHeader_CustomColor_KeepsTheStatusAccentAndBadge(byte r, byte g, byte b) => WithOptions(new ActivityVisualOptions(), () =>
    {
        var (header, title, close, badge) = PaneHeaderStyleTests.NewHeader();
        var frame = new Border { BorderBrush = Brushes.Gray };
        var chrome = new PaneActivityChrome(header, frame, badge, Brushes.Gray);
        var style = new PaneHeaderStyle(header, title, close);
        style.Apply(new PaneHeaderOptions { Background = Color.FromRgb(r, g, b) });

        chrome.Apply(PaneActivity.NeedsInput);
        // A settings change re-applies the header colors while the pane needs the user.
        style.Apply(new PaneHeaderOptions { Background = Color.FromRgb(r, g, b) });

        header.BorderThickness.Should().Be(new Thickness(0, 0, 0, 2), "the 2 px accent line stays under the header");
        ColorOf(chrome.HeaderAccent).Should().Be(Red);
        ((SolidColorBrush)chrome.HeaderAccent).HasAnimatedProperties.Should().BeTrue("the pulse still runs");
        chrome.IsPulsing.Should().BeTrue();
        badge.GlyphText.Should().Be("!", "the non-color cue shows on any header color");
        badge.IsPulsing.Should().BeTrue();
        ColorOf(frame.BorderBrush).Should().Be(Red);

        chrome.Apply(PaneActivity.Working);
        ColorOf(chrome.HeaderAccent).Should().Be(Blue);
        ColorOf(header.Background).Should().Be(Color.FromRgb(r, g, b), "the status never recolors the header itself");
    });

    [Fact]
    public void PaneHeader_CustomColor_RendersWithAccentLine_Screenshot() => WithOptions(new ActivityVisualOptions(), () =>
    {
        const int W = 360, H = 24;
        var (header, title, close, badge) = PaneHeaderStyleTests.NewHeader();
        header.Height = H;
        var frame = new Border { BorderBrush = Brushes.Gray };
        var chrome = new PaneActivityChrome(header, frame, badge, Brushes.Gray);
        new PaneHeaderStyle(header, title, close).Apply(new PaneHeaderOptions { Background = CustomHeader });
        // Acknowledged = solid (not pulsing), so the pixels are deterministic.
        chrome.Apply(PaneActivity.NeedsInput, acknowledged: true);

        var host = new Border { Width = W, Height = H, Child = header, Background = Brushes.Black };
        host.Measure(new Size(W, H));
        host.Arrange(new Rect(0, 0, W, H));
        host.UpdateLayout();
        var rtb = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(host);
        var path = Path.Combine(Path.GetTempPath(), "sterm-pane-header-custom.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using (var file = File.Create(path))
            encoder.Save(file);
        output.WriteLine($"pane header screenshot: {path}");

        var data = new byte[W * H * 4];
        rtb.CopyPixels(data, W * 4, 0);
        var px = new Pixels(data, W, H);
        Pixels.Distance(px.At(250, 4), CustomHeader).Should().BeLessThan(6, "the strip is drawn in the chosen color");
        Pixels.Distance(px.At(250, H - 1), Red).Should().BeLessThan(6, "the needs-you accent line is drawn on top");
        px.CountNear(new Int32Rect(20, 3, 150, 15), Colors.White, 120).Should().BeGreaterThan(10, "white title on dark blue");
        px.CountNear(new Int32Rect(W - 60, 2, 40, 18), Red, 60).Should().BeGreaterThan(10, "the red badge with its \"!\"");
    });
}
