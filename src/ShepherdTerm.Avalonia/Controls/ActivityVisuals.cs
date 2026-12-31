using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>How agent status is drawn: colors, glyphs, motion. Built from settings + the OS animations preference.</summary>
public sealed record ActivityVisualOptions
{
    public bool Enabled { get; init; } = true;
    public bool Glyphs { get; init; } = true;
    public bool Pulse { get; init; } = true;
    public bool FlashWorkspaces { get; init; } = true;
    public bool TabDots { get; init; } = true;
    /// <summary>OS animations preference (Windows "Show animations", macOS "Reduce motion" off).</summary>
    public bool Animations { get; init; } = true;
    public Color Working { get; init; } = Parse(AgentStatusColors.Default.Working);
    public Color Idle { get; init; } = Parse(AgentStatusColors.Default.Idle);
    public Color NeedsInput { get; init; } = Parse(AgentStatusColors.Default.NeedsInput);
    public Color IdleOutline { get; init; } = Parse(AgentStatusColors.IdleOutline);

    public static ActivityVisualOptions FromSettings(ShepherdSettings s, bool animations)
    {
        var colors = AgentStatusColors.Resolve(s);
        return new ActivityVisualOptions
        {
            Enabled = s.AgentStatusEnabled,
            Glyphs = s.AgentStatusGlyphs,
            Pulse = s.AgentStatusPulse,
            FlashWorkspaces = s.AgentStatusFlashWorkspaces,
            TabDots = s.AgentStatusTabDots,
            Animations = animations,
            Working = Parse(colors.Working),
            Idle = Parse(colors.Idle),
            NeedsInput = Parse(colors.NeedsInput),
        };
    }

    public Color ColorOf(PaneActivity state) => state switch
    {
        PaneActivity.NeedsInput => NeedsInput,
        PaneActivity.Working => Working,
        PaneActivity.Idle => Idle,
        _ => Colors.Transparent,
    };

    public static Color Parse(string hex) =>
        TerminalThemes.TryParseHexColor(hex, out var c) ? Color.FromRgb(c.R, c.G, c.B) : Colors.Transparent;
}

/// <summary>The current <see cref="ActivityVisualOptions"/> (UI thread). Controls re-render on <see cref="Changed"/>.</summary>
public static class ActivityVisualSettings
{
    public static ActivityVisualOptions Current { get; private set; } = new();

    public static event Action? Changed;

    public static void Set(ActivityVisualOptions options)
    {
        if (Current == options)
            return;
        Current = options;
        Changed?.Invoke();
    }

    /// <summary>Glyph per state (the non-color cue; the user is red/green color-blind): spinner, "!", none for idle.</summary>
    public static string GlyphFor(PaneActivity state, bool animated) => state switch
    {
        PaneActivity.Working => animated ? WorkingSpinner : WorkingStatic,
        PaneActivity.NeedsInput => "!",
        _ => "",
    };

    /// <summary>Dotted circle, rotated while working.</summary>
    public const string WorkingSpinner = "◌";
    /// <summary>Clockwise arrow, shown still when animations are off.</summary>
    public const string WorkingStatic = "⟳";

    public static string Describe(PaneActivity state) =>
        state == PaneActivity.None ? "" : $"Agent status: {PaneActivityTracker.Label(state)}";

    /// <summary>Opacity pulse for "needs you": 40 % → 100 %, 1 s period, until cancelled.</summary>
    public static CancellationTokenSource StartPulse(Animatable target, AvaloniaProperty opacity)
    {
        var cts = new CancellationTokenSource();
        new Animation
        {
            Duration = TimeSpan.FromMilliseconds(500),
            IterationCount = IterationCount.Infinite,
            PlaybackDirection = PlaybackDirection.Alternate,
            Easing = new SineEaseInOut(),
            Children =
            {
                new KeyFrame { Cue = new Cue(0), Setters = { new Setter(opacity, 0.4) } },
                new KeyFrame { Cue = new Cue(1), Setters = { new Setter(opacity, 1.0) } },
            },
        }.RunAsync(target, cts.Token);
        return cts;
    }

    /// <summary>Readable glyph color on a status color (dark on light colors such as yellow).</summary>
    public static Color ContrastOn(Color background)
    {
        var luminance = (0.299 * background.R + 0.587 * background.G + 0.114 * background.B) / 255.0;
        return luminance > 0.6 ? Color.FromRgb(0x11, 0x18, 0x27) : Colors.White;
    }
}

public enum ActivityBadgeKind { Pane, Tab, Workspace }

/// <summary>
/// A status dot with a non-color cue: a spinner next to it while working (a static ⟳ when
/// animations are off), a "!" inside it plus a brightness pulse when the agent needs the user, a
/// dark dot with an outline when idle. Hidden for <see cref="PaneActivity.None"/>. Sets a tooltip
/// and the automation name. Code-only (renders without the app's theme resources).
/// </summary>
public sealed class ActivityBadge : StackPanel
{
    public static readonly StyledProperty<PaneActivity> StateProperty =
        AvaloniaProperty.Register<ActivityBadge, PaneActivity>(nameof(State));
    public static readonly StyledProperty<ActivityBadgeKind> KindProperty =
        AvaloniaProperty.Register<ActivityBadge, ActivityBadgeKind>(nameof(Kind));
    /// <summary>Tooltip / screen reader text override (e.g. "2 panes need you · 1 working").</summary>
    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<ActivityBadge, string?>(nameof(Description));
    /// <summary>The user has seen this pane (clicked or focused it): needs-you stays visible but stops pulsing.</summary>
    public static readonly StyledProperty<bool> AcknowledgedProperty =
        AvaloniaProperty.Register<ActivityBadge, bool>(nameof(Acknowledged));

    private readonly Grid _dotHost = new() { Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Ellipse _dot = new() { Width = 10, Height = 10 };
    private readonly TextBlock _mark = new()
    {
        FontSize = 9,
        FontWeight = FontWeight.Bold,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, -1, 0, 0),
    };
    private readonly TextBlock _spinner = new()
    {
        FontSize = 11,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(3, -1, 0, 0),
        RenderTransformOrigin = new RelativePoint(0.5, 0.55, RelativeUnit.Relative),
    };
    private readonly RotateTransform _rotation = new();
    private CancellationTokenSource? _spin, _pulse;

    static ActivityBadge()
    {
        StateProperty.Changed.AddClassHandler<ActivityBadge>((b, _) => b.Render());
        KindProperty.Changed.AddClassHandler<ActivityBadge>((b, _) => b.Render());
        DescriptionProperty.Changed.AddClassHandler<ActivityBadge>((b, _) => b.Render());
        AcknowledgedProperty.Changed.AddClassHandler<ActivityBadge>((b, _) => b.Render());
    }

    public ActivityBadge()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        _dotHost.Children.Add(_dot);
        _dotHost.Children.Add(_mark);
        _spinner.RenderTransform = _rotation;
        Children.Add(_dotHost);
        Children.Add(_spinner);
        Render();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        IsAttached = true;
        ActivityVisualSettings.Changed -= Render;
        ActivityVisualSettings.Changed += Render;
        Render();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        IsAttached = false;
        ActivityVisualSettings.Changed -= Render;
        StopSpin();
        StopPulse();
    }

    public PaneActivity State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }
    public ActivityBadgeKind Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public string? Description { get => GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
    public bool Acknowledged { get => GetValue(AcknowledgedProperty); set => SetValue(AcknowledgedProperty, value); }

    /// <summary>The non-color cue currently shown ("!", spinner, "" for idle/none).</summary>
    public string GlyphText { get; private set; } = "";
    public bool IsPulsing => _pulse != null;
    public bool IsSpinning => _spin != null;
    public IBrush? DotFill => _dot.Fill;

    private void Render()
    {
        var o = ActivityVisualSettings.Current;
        var state = State;
        var hidden = state == PaneActivity.None || !o.Enabled || (Kind == ActivityBadgeKind.Tab && !o.TabDots);
        IsVisible = !hidden;

        var color = o.ColorOf(state);
        _dot.Fill = new SolidColorBrush(color);
        _dot.Stroke = state == PaneActivity.Idle ? new SolidColorBrush(o.IdleOutline) : null;
        _dot.StrokeThickness = state == PaneActivity.Idle ? 1.5 : 0;

        var animate = o.Animations && !hidden;
        GlyphText = o.Glyphs && !hidden ? ActivityVisualSettings.GlyphFor(state, animate) : "";

        _mark.Text = state == PaneActivity.NeedsInput ? GlyphText : "";
        _mark.Foreground = new SolidColorBrush(ActivityVisualSettings.ContrastOn(color));
        bool big = state == PaneActivity.NeedsInput && GlyphText.Length > 0;
        _dotHost.Width = _dotHost.Height = big ? 13 : 12;
        _dot.Width = _dot.Height = big ? 13 : 10;

        _spinner.Text = state == PaneActivity.Working ? GlyphText : "";
        _spinner.Foreground = new SolidColorBrush(color);
        _spinner.IsVisible = _spinner.Text.Length > 0;

        var spin = state == PaneActivity.Working && animate && GlyphText.Length > 0 && IsAttached;
        if (spin && _spin == null)
        {
            _spin = new CancellationTokenSource();
            new Animation
            {
                Duration = TimeSpan.FromSeconds(1.2),
                IterationCount = IterationCount.Infinite,
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(RotateTransform.AngleProperty, 0d) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(RotateTransform.AngleProperty, 360d) } },
                },
            }.RunAsync(_spinner, _spin.Token); // the animator rotates the RenderTransform of a Visual
        }
        else if (!spin)
        {
            StopSpin();
        }

        var pulse = state == PaneActivity.NeedsInput && animate && o.Pulse && !Acknowledged && IsAttached;
        if (pulse && _pulse == null)
            _pulse = ActivityVisualSettings.StartPulse(this, OpacityProperty);
        else if (!pulse)
            StopPulse();

        var text = Description is { Length: > 0 } d ? d : ActivityVisualSettings.Describe(state);
        ToolTip.SetTip(this, hidden || text.Length == 0 ? null : text);
        AutomationProperties.SetName(this, hidden ? "" : text);
    }

    private bool IsAttached { get; set; }

    private void StopSpin()
    {
        _spin?.Cancel();
        _spin = null;
        _rotation.Angle = 0;
    }

    private void StopPulse()
    {
        _pulse?.Cancel();
        _pulse = null;
        Opacity = 1;
    }
}

/// <summary>
/// Background/border highlight of a workspace in the sidebar while one of its panes needs the
/// user: a pulsing color (~1 s period, 12 % → 45 %), or a static highlight when animations are
/// off. Nothing when the "flash workspaces" setting is off.
/// </summary>
public sealed class AttentionFlash : Border
{
    public static readonly StyledProperty<bool> NeedsAttentionProperty =
        AvaloniaProperty.Register<AttentionFlash, bool>(nameof(NeedsAttention));

    private CancellationTokenSource? _flash;
    private Color _flashColor;

    static AttentionFlash() => NeedsAttentionProperty.Changed.AddClassHandler<AttentionFlash>((f, _) => f.Update());

    public AttentionFlash()
    {
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        Background = Brushes.Transparent;
        BorderBrush = Brushes.Transparent;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActivityVisualSettings.Changed -= Update;
        ActivityVisualSettings.Changed += Update;
        Update();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ActivityVisualSettings.Changed -= Update;
        StopFlash();
    }

    public bool NeedsAttention { get => GetValue(NeedsAttentionProperty); set => SetValue(NeedsAttentionProperty, value); }
    public bool IsFlashing => _flash != null;
    public bool IsStaticHighlight { get; private set; }

    public void Update()
    {
        var o = ActivityVisualSettings.Current;
        var on = NeedsAttention && o.Enabled && o.FlashWorkspaces;
        if (!on)
        {
            StopFlash();
            IsStaticHighlight = false;
            Background = Brushes.Transparent;
            BorderBrush = Brushes.Transparent;
            return;
        }

        var color = o.NeedsInput;
        if (!o.Animations)
        {
            StopFlash();
            IsStaticHighlight = true;
            Background = new SolidColorBrush(Color.FromArgb(0x50, color.R, color.G, color.B));
            BorderBrush = new SolidColorBrush(color);
            return;
        }

        IsStaticHighlight = false;
        if (_flash != null && _flashColor == color)
            return;
        StopFlash();
        _flashColor = color;
        var background = new SolidColorBrush(color) { Opacity = 0.12 };
        var border = new SolidColorBrush(color) { Opacity = 0.4 };
        Background = background;
        BorderBrush = border;
        _flash = new CancellationTokenSource();
        Run(background, 0.12, 0.45);
        Run(border, 0.4, 1.0);

        void Run(SolidColorBrush brush, double from, double to) => new Animation
        {
            Duration = TimeSpan.FromMilliseconds(500),
            IterationCount = IterationCount.Infinite,
            PlaybackDirection = PlaybackDirection.Alternate,
            Easing = new SineEaseInOut(),
            Children =
            {
                new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Brush.OpacityProperty, from) } },
                new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Brush.OpacityProperty, to) } },
            },
        }.RunAsync(brush, _flash.Token);
    }

    private void StopFlash()
    {
        _flash?.Cancel();
        _flash = null;
    }
}

/// <summary>
/// The status accent of one pane: a 2 px line under its header and its frame border in the state
/// color (needs-you pulses in brightness), plus a badge in the header. Terminal contents are never
/// recolored.
/// </summary>
public sealed class PaneActivityChrome(Border header, Border frame, ActivityBadge badge, IBrush frameDefault)
{
    private PaneActivity _state;
    private bool _acknowledged;
    private CancellationTokenSource? _pulse;

    public ActivityBadge Badge { get; } = badge;
    public IBrush? HeaderAccent => header.BorderBrush;
    public IBrush? FrameBrush => frame.BorderBrush;
    public bool IsPulsing => _pulse != null;

    public void Apply(PaneActivity state, bool acknowledged = false)
    {
        _state = state;
        _acknowledged = acknowledged;
        var o = ActivityVisualSettings.Current;
        if (!o.Enabled)
            state = PaneActivity.None;
        header.BorderThickness = new Thickness(0, 0, 0, 2);
        Badge.State = state;
        Badge.Acknowledged = acknowledged;
        _pulse?.Cancel();
        _pulse = null;
        switch (state)
        {
            case PaneActivity.None:
                header.BorderBrush = Brushes.Transparent;
                frame.BorderBrush = frameDefault;
                break;
            case PaneActivity.Idle:
                header.BorderBrush = new SolidColorBrush(o.Idle);
                frame.BorderBrush = frameDefault;
                break;
            case PaneActivity.Working:
                header.BorderBrush = new SolidColorBrush(o.Working);
                frame.BorderBrush = new SolidColorBrush(o.Working);
                break;
            case PaneActivity.NeedsInput:
                var accent = new SolidColorBrush(o.NeedsInput);
                // Once the user clicked or focused the pane it stays red with "!", but stops pulsing.
                if (o.Pulse && o.Animations && !acknowledged)
                    _pulse = ActivityVisualSettings.StartPulse(accent, Brush.OpacityProperty);
                header.BorderBrush = accent;
                frame.BorderBrush = accent;
                break;
        }
        AutomationProperties.SetItemStatus(frame, ActivityVisualSettings.Describe(state));
    }

    /// <summary>Re-applies after a settings change.</summary>
    public void Refresh() => Apply(_state, _acknowledged);

    public void Detach()
    {
        _pulse?.Cancel();
        _pulse = null;
    }
}
