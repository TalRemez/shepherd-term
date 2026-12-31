using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>
/// The slim key bar along the bottom of an agent pane (port of the WPF bar; Claude Code: Ctrl+B,
/// Ctrl+X Ctrl+S, Esc, Shift+Tab by default). Docked below the <see cref="TerminalView"/>, so the
/// terminal grid (and the PTY size) shrinks by <see cref="BarHeight"/> instead of the bar covering
/// text. Each button sends its key presses through <see cref="TerminalView.SendKeyPressesAsync"/>:
/// the same write path as typing, counted as local input, focus back to the terminal.
/// <para>
/// Code-only (no app theme resources, no Fluent button template) so it renders the same in tests;
/// colors follow the terminal theme. Buttons are dim until the pointer is over the bar; each has a
/// tooltip and an automation name, and none can take focus.
/// </para>
/// </summary>
public sealed class AgentQuickKeyBar : Border
{
    public const double BarHeight = 24;
    /// <summary>Panes smaller than this get no bar (it would eat too much of the grid).</summary>
    public const double MinPaneHeight = 120;
    public const double MinPaneWidth = 160;
    /// <summary>Pause between key presses, so the app reads separate keys (not one pasted chunk).</summary>
    public static readonly TimeSpan DefaultKeyGap = TimeSpan.FromMilliseconds(40);

    internal const double RestOpacity = 0.45;

    private readonly StackPanel _panel;
    private readonly TextBlock _agentLabel;
    private readonly List<Button> _buttons = [];
    private IReadOnlyList<AgentQuickKeyButton> _keys = [];
    private Size? _hostSize;
    private Color _fg = Color.FromRgb(0xD0, 0xD0, 0xD0);
    private Color _bg = Color.FromRgb(0x1E, 0x1E, 0x1E);
    private TerminalView? _target;

    public AgentQuickKeyBar()
    {
        Height = BarHeight;
        ClipToBounds = true;
        Opacity = RestOpacity;
        IsVisible = false;
        Padding = new Thickness(6, 2, 6, 2);
        BorderThickness = new Thickness(0, 1, 0, 0);
        _agentLabel = new TextBlock
        {
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        _panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _panel.Children.Add(_agentLabel);
        Child = _panel;
        AutomationProperties.SetName(this, "Agent quick keys");
        PointerEntered += (_, _) => Opacity = 1.0;
        PointerExited += (_, _) => Opacity = RestOpacity;
        ApplyColors();
    }

    /// <summary>The terminal the keys go to (its theme colors are used too).</summary>
    public TerminalView? Target
    {
        get => _target;
        set
        {
            _target = value;
            RefreshColors();
        }
    }

    /// <summary>Pause between the presses of one button.</summary>
    public TimeSpan KeyGap { get; set; } = DefaultKeyGap;

    /// <summary>The buttons currently on the bar (tests).</summary>
    internal IReadOnlyList<Button> Buttons => _buttons;

    /// <summary>The keys currently configured on the bar.</summary>
    public IReadOnlyList<AgentQuickKeyButton> Keys => _keys;

    /// <summary>Is the bar showing (keys to show and a large enough pane)?</summary>
    public bool IsShown => IsVisible;

    internal string AgentLabelText => _agentLabel.Text ?? "";

    /// <summary>
    /// Shows these buttons (empty = hide the bar). <paramref name="agentLabel"/> ("Claude") is
    /// shown dimmed in front of the buttons.
    /// </summary>
    public void SetKeys(IReadOnlyList<AgentQuickKeyButton> keys, string? agentLabel = null)
    {
        _keys = keys;
        _agentLabel.Text = agentLabel ?? "";
        _agentLabel.IsVisible = !string.IsNullOrEmpty(agentLabel);
        foreach (var old in _buttons)
            _panel.Children.Remove(old);
        _buttons.Clear();
        for (int i = 0; i < keys.Count; i++)
        {
            var button = CreateButton(keys[i], i);
            _buttons.Add(button);
            _panel.Children.Add(button);
        }
        ApplyColors();
        UpdateVisibility();
    }

    /// <summary>The pane's size (bar + terminal): too small = no bar.</summary>
    public void SetHostSize(Size size)
    {
        _hostSize = size;
        UpdateVisibility();
    }

    /// <summary>Re-reads the terminal's theme colors.</summary>
    public void RefreshColors()
    {
        if (_target != null)
        {
            _bg = _target.ThemeBackgroundColor;
            _fg = _target.ThemeForegroundColor;
        }
        ApplyColors();
    }

    /// <summary>Presses button <paramref name="index"/> (what a click does).</summary>
    public Task PressAsync(int index)
    {
        if (index < 0 || index >= _keys.Count || _target == null)
            return Task.CompletedTask;
        return _target.SendKeyPressesAsync(_keys[index].Sequence.Chunks, KeyGap);
    }

    private void UpdateVisibility()
    {
        bool fits = _hostSize is not { } size || (size.Height >= MinPaneHeight && size.Width >= MinPaneWidth);
        IsVisible = _keys.Count > 0 && fits;
    }

    private Button CreateButton(AgentQuickKeyButton key, int index)
    {
        var button = new Button
        {
            Content = key.Label,
            Template = ButtonTemplate,
            FontSize = 11,
            Padding = new Thickness(7, 0, 7, 0),
            Margin = new Thickness(0, 0, 4, 0),
            MinWidth = 28,
            Height = BarHeight - 6,
            BorderThickness = new Thickness(1),
            // Never take focus from the terminal: the keys go there and typing continues there.
            Focusable = false,
            IsTabStop = false,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(button, key.ToolTip);
        ToolTip.SetShowDelay(button, 300);
        AutomationProperties.SetName(button, $"{key.Label}: {key.ToolTip.Replace('\n', ' ')}");
        button.Click += (_, _) => _ = PressAsync(index);
        button.PointerEntered += (_, _) => button.Background = new SolidColorBrush(WithAlpha(_fg, 0x40));
        button.PointerExited += (_, _) => button.Background = new SolidColorBrush(WithAlpha(_fg, 0x18));
        return button;
    }

    private void ApplyColors()
    {
        Background = new SolidColorBrush(_bg);
        BorderBrush = new SolidColorBrush(WithAlpha(_fg, 0x30));
        _agentLabel.Foreground = new SolidColorBrush(WithAlpha(_fg, 0xA0));
        foreach (var button in _buttons)
        {
            button.Foreground = new SolidColorBrush(_fg);
            button.Background = new SolidColorBrush(WithAlpha(_fg, (byte)(button.IsPointerOver ? 0x40 : 0x18)));
            button.BorderBrush = new SolidColorBrush(WithAlpha(_fg, 0x50));
        }
    }

    private static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

    // A flat rounded button that only uses its own Background/BorderBrush/Foreground (the Fluent
    // template would repaint hover/pressed states with theme brushes).
    private static readonly FuncControlTemplate<Button> ButtonTemplate = new((button, _) => new ContentPresenter
    {
        Name = "PART_ContentPresenter",
        CornerRadius = new CornerRadius(3),
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        [!ContentPresenter.ContentProperty] = button[!ContentControl.ContentProperty],
        [!ContentPresenter.BackgroundProperty] = button[!TemplatedControl.BackgroundProperty],
        [!ContentPresenter.BorderBrushProperty] = button[!TemplatedControl.BorderBrushProperty],
        [!ContentPresenter.BorderThicknessProperty] = button[!TemplatedControl.BorderThicknessProperty],
        [!ContentPresenter.PaddingProperty] = button[!TemplatedControl.PaddingProperty],
        [!ContentPresenter.ForegroundProperty] = button[!TemplatedControl.ForegroundProperty],
    });
}
