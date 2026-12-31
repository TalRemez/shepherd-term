using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Controls;

/// <summary>How agent status is drawn: colors, glyphs, motion. Built from settings + Windows "Show animations".</summary>
public sealed record ActivityVisualOptions
{
    public bool Enabled { get; init; } = true;
    public bool Glyphs { get; init; } = true;
    public bool Pulse { get; init; } = true;
    public bool FlashWorkspaces { get; init; } = true;
    public bool TabDots { get; init; } = true;
    /// <summary>Windows "Show animations in Windows" (SystemParameters.ClientAreaAnimation).</summary>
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

    /// <summary>Glyph per state (the non-color cue): spinner, "!", none for idle.</summary>
    public static string GlyphFor(PaneActivity state, bool animated) => state switch
    {
        PaneActivity.Working => animated ? WorkingSpinner : WorkingStatic,
        PaneActivity.NeedsInput => "!",
        _ => "",
    };

    /// <summary>Dotted circle, rotated while working.</summary>
    public const string WorkingSpinner = "◌";
    /// <summary>Clockwise arrow, shown still when Windows animations are off.</summary>
    public const string WorkingStatic = "⟳";

    public static string Describe(PaneActivity state) =>
        state == PaneActivity.None ? "" : $"Agent status: {PaneActivityTracker.Label(state)}";

    /// <summary>Opacity pulse used for "needs you": brightness 40% → 100%, 1 s period.</summary>
    public static DoubleAnimation CreatePulse() => new(0.4, 1.0, new Duration(TimeSpan.FromMilliseconds(500)))
    {
        AutoReverse = true,
        RepeatBehavior = RepeatBehavior.Forever,
        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
    };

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
/// dark dot with an outline when idle. Hidden for <see cref="PaneActivity.None"/>. Code-only so it
/// renders without the app's theme resources.
/// </summary>
public sealed class ActivityBadge : StackPanel
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(PaneActivity), typeof(ActivityBadge),
        new PropertyMetadata(PaneActivity.None, (d, _) => ((ActivityBadge)d).Render()));

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(ActivityBadgeKind), typeof(ActivityBadge),
        new PropertyMetadata(ActivityBadgeKind.Pane, (d, _) => ((ActivityBadge)d).Render()));

    /// <summary>Tooltip / screen reader text override (e.g. "2 panes need you · 1 working").</summary>
    /// <summary>The user has seen this pane (clicked or focused it): needs-you stays visible but stops pulsing.</summary>
    public static readonly DependencyProperty AcknowledgedProperty = DependencyProperty.Register(
        nameof(Acknowledged), typeof(bool), typeof(ActivityBadge),
        new PropertyMetadata(false, (d, _) => ((ActivityBadge)d).Render()));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(ActivityBadge),
        new PropertyMetadata(null, (d, _) => ((ActivityBadge)d).Render()));

    private readonly Grid _dotHost = new() { Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Ellipse _dot = new() { Width = 10, Height = 10 };
    private readonly TextBlock _mark = new()
    {
        FontSize = 9,
        FontWeight = FontWeights.Bold,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, -1, 0, 0),
    };
    private readonly TextBlock _spinner = new()
    {
        FontSize = 11,
        FontFamily = new FontFamily("Segoe UI Symbol"),
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(3, -1, 0, 0),
        RenderTransformOrigin = new Point(0.5, 0.55),
    };
    private readonly RotateTransform _rotation = new();

    public ActivityBadge()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        _dotHost.Children.Add(_dot);
        _dotHost.Children.Add(_mark);
        _spinner.RenderTransform = _rotation;
        Children.Add(_dotHost);
        Children.Add(_spinner);
        Loaded += (_, _) =>
        {
            ActivityVisualSettings.Changed -= Render;
            ActivityVisualSettings.Changed += Render;
            Render();
        };
        Unloaded += (_, _) => ActivityVisualSettings.Changed -= Render;
        Render();
    }

    public PaneActivity State
    {
        get => (PaneActivity)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public ActivityBadgeKind Kind
    {
        get => (ActivityBadgeKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public bool Acknowledged
    {
        get => (bool)GetValue(AcknowledgedProperty);
        set => SetValue(AcknowledgedProperty, value);
    }

    public string? Description
    {
        get => (string?)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    /// <summary>The non-color cue currently shown ("!", spinner, "" for idle/none).</summary>
    public string GlyphText { get; private set; } = "";
    public bool IsPulsing { get; private set; }
    public bool IsSpinning { get; private set; }
    public Brush DotFill => _dot.Fill;

    private void Render()
    {
        var o = ActivityVisualSettings.Current;
        var state = State;
        var hidden = state == PaneActivity.None || !o.Enabled || (Kind == ActivityBadgeKind.Tab && !o.TabDots);
        Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;

        var color = o.ColorOf(state);
        _dot.Fill = new SolidColorBrush(color);
        _dot.Stroke = state == PaneActivity.Idle ? new SolidColorBrush(o.IdleOutline) : null;
        _dot.StrokeThickness = state == PaneActivity.Idle ? 1.5 : 0;

        var animate = o.Animations && !hidden;
        GlyphText = o.Glyphs && !hidden ? ActivityVisualSettings.GlyphFor(state, animate) : "";

        _mark.Text = state == PaneActivity.NeedsInput ? GlyphText : "";
        _mark.Foreground = new SolidColorBrush(ActivityVisualSettings.ContrastOn(color));
        if (state == PaneActivity.NeedsInput && GlyphText.Length > 0)
        {
            _dotHost.Width = _dotHost.Height = 13;
            _dot.Width = _dot.Height = 13;
        }
        else
        {
            _dotHost.Width = _dotHost.Height = 12;
            _dot.Width = _dot.Height = 10;
        }

        _spinner.Text = state == PaneActivity.Working ? GlyphText : "";
        _spinner.Foreground = new SolidColorBrush(color);
        _spinner.Visibility = _spinner.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var spin = state == PaneActivity.Working && animate && GlyphText.Length > 0;
        if (spin != IsSpinning)
        {
            _rotation.BeginAnimation(RotateTransform.AngleProperty, spin
                ? new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(1.2))) { RepeatBehavior = RepeatBehavior.Forever }
                : null);
            IsSpinning = spin;
        }

        var pulse = state == PaneActivity.NeedsInput && animate && o.Pulse && !Acknowledged;
        if (pulse != IsPulsing)
        {
            BeginAnimation(OpacityProperty, pulse ? ActivityVisualSettings.CreatePulse() : null);
            IsPulsing = pulse;
        }

        var text = Description is { Length: > 0 } d ? d : ActivityVisualSettings.Describe(state);
        ToolTip = hidden || text.Length == 0 ? null : text;
        AutomationProperties.SetName(this, hidden ? "" : text);
    }
}

/// <summary>
/// Background/border highlight of a workspace in the sidebar while one of its panes needs the user:
/// a pulsing color (Storyboard, ~1 s period, brightness 12% → 45%), or a static highlight when
/// Windows animations are off. Nothing when the "flash workspaces" setting is off.
/// </summary>
public sealed class AttentionFlash : Border
{
    public static readonly DependencyProperty NeedsAttentionProperty = DependencyProperty.Register(
        nameof(NeedsAttention), typeof(bool), typeof(AttentionFlash),
        new PropertyMetadata(false, (d, _) => ((AttentionFlash)d).Update()));

    private Storyboard? _storyboard;

    public AttentionFlash()
    {
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        Background = Brushes.Transparent;
        BorderBrush = Brushes.Transparent;
        Loaded += (_, _) =>
        {
            ActivityVisualSettings.Changed -= Update;
            ActivityVisualSettings.Changed += Update;
            Update();
        };
        Unloaded += (_, _) =>
        {
            ActivityVisualSettings.Changed -= Update;
            StopFlash();
        };
    }

    public bool NeedsAttention
    {
        get => (bool)GetValue(NeedsAttentionProperty);
        set => SetValue(NeedsAttentionProperty, value);
    }

    /// <summary>The flash storyboard has been started (and not stopped).</summary>
    public bool IsFlashing => _storyboard != null;

    public bool IsStaticHighlight { get; private set; }

    public Storyboard? FlashStoryboard => _storyboard;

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
        if (_storyboard != null && Background is SolidColorBrush current && current.Color == color)
            return;

        StopFlash();
        Background = new SolidColorBrush(color) { Opacity = 0.12 };
        BorderBrush = new SolidColorBrush(color) { Opacity = 0.4 };

        var background = new DoubleAnimation(0.12, 0.45, new Duration(TimeSpan.FromMilliseconds(500)))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTargetProperty(background, new PropertyPath("(Border.Background).(SolidColorBrush.Opacity)"));
        var border = new DoubleAnimation(0.4, 1.0, new Duration(TimeSpan.FromMilliseconds(500)))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTargetProperty(border, new PropertyPath("(Border.BorderBrush).(SolidColorBrush.Opacity)"));
        _storyboard = new Storyboard();
        _storyboard.Children.Add(background);
        _storyboard.Children.Add(border);
        _storyboard.Begin(this, isControllable: true);
    }

    private void StopFlash()
    {
        if (_storyboard == null)
            return;
        _storyboard.Stop(this);
        _storyboard.Remove(this);
        _storyboard = null;
    }
}

/// <summary>
/// The status accent of one pane: a 2 px line under its header and its frame border in the state
/// color (needs-you pulses in brightness), plus a badge in the header. Terminal contents are never
/// recolored.
/// </summary>
public sealed class PaneActivityChrome
{
    private readonly Border _header;
    private readonly Border _frame;
    private readonly Brush _frameDefault;
    private PaneActivity _state;
    private bool _acknowledged;

    public PaneActivityChrome(Border header, Border frame, ActivityBadge badge, Brush frameDefault)
    {
        _header = header;
        _frame = frame;
        Badge = badge;
        _frameDefault = frameDefault;
        _header.BorderThickness = new Thickness(0, 0, 0, 2);
        _header.BorderBrush = Brushes.Transparent;
    }

    public ActivityBadge Badge { get; }
    public Brush HeaderAccent => _header.BorderBrush;
    public Brush FrameBrush => _frame.BorderBrush;
    public bool IsPulsing { get; private set; }

    public void Apply(PaneActivity state, bool acknowledged = false)
    {
        _state = state;
        _acknowledged = acknowledged;
        var o = ActivityVisualSettings.Current;
        if (!o.Enabled)
            state = PaneActivity.None;

        Badge.State = state;
        Badge.Acknowledged = acknowledged;
        IsPulsing = false;
        switch (state)
        {
            case PaneActivity.None:
                _header.BorderBrush = Brushes.Transparent;
                _frame.BorderBrush = _frameDefault;
                break;
            case PaneActivity.Idle:
                // Neutral: a dark line under the header, the frame keeps its normal look.
                _header.BorderBrush = new SolidColorBrush(o.Idle);
                _frame.BorderBrush = _frameDefault;
                break;
            case PaneActivity.Working:
                _header.BorderBrush = new SolidColorBrush(o.Working);
                _frame.BorderBrush = new SolidColorBrush(o.Working);
                break;
            case PaneActivity.NeedsInput:
                var accent = new SolidColorBrush(o.NeedsInput);
                // Once the user clicked or focused the pane it stays red with "!", but stops pulsing.
                if (o.Pulse && o.Animations && !acknowledged)
                {
                    accent.BeginAnimation(Brush.OpacityProperty, ActivityVisualSettings.CreatePulse());
                    IsPulsing = true;
                }
                _header.BorderBrush = accent;
                _frame.BorderBrush = accent;
                break;
        }
        var text = ActivityVisualSettings.Describe(state);
        AutomationProperties.SetItemStatus(_frame, text);
    }

    /// <summary>Re-applies after a settings change.</summary>
    public void Refresh() => Apply(_state, _acknowledged);
}
