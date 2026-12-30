using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ShepherdTerm.Core.Services.Updates;

namespace ShepherdTerm.Controls;

/// <summary>
/// The unobtrusive "Shepherd Term X.Y.Z is available" toast: Update / Release notes / Skip this version / ×.
/// Code-only (no theme resources) so it renders in UI tests; <see cref="Services.UpdateHub"/> places
/// it over the main window and handles the buttons.
/// </summary>
public sealed class UpdateBanner : Border
{
    private static readonly Brush Back = Frozen(Color.FromRgb(0x1C, 0x1C, 0x30));
    private static readonly Brush Edge = Frozen(Color.FromRgb(0x81, 0x8C, 0xF8));
    private static readonly Brush Fore = Frozen(Color.FromRgb(0xE2, 0xE2, 0xE9));
    private static readonly Brush Dim = Frozen(Color.FromRgb(0x9A, 0x9A, 0xB0));
    private static readonly Brush ButtonBack = Frozen(Color.FromRgb(0x25, 0x25, 0x47));

    private readonly TextBlock _message = new() { Foreground = Fore, FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _detail = new() { Foreground = Dim, FontSize = 11, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };

    public Button UpdateButton { get; }
    public Button NotesButton { get; }
    public Button SkipButton { get; }
    public Button CloseButton { get; }
    public ReleaseInfo? Release { get; private set; }

    public event Action? UpdateRequested;
    public event Action? NotesRequested;
    public event Action? SkipRequested;
    public event Action? Dismissed;

    public string MessageText => _message.Text;
    public string DetailText => _detail.Text;

    public UpdateBanner()
    {
        Background = Back;
        BorderBrush = Edge;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(14, 10, 8, 10);
        MaxWidth = 560;
        Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.5 };
        AutomationProperties.SetName(this, "Update available");

        UpdateButton = MakeButton("Update", primary: true);
        NotesButton = MakeButton("Release notes");
        SkipButton = MakeButton("Skip this version");
        CloseButton = MakeButton("✕");
        CloseButton.ToolTip = "Dismiss (asks again next time)";
        AutomationProperties.SetName(CloseButton, "Dismiss");

        UpdateButton.Click += (_, _) => UpdateRequested?.Invoke();
        NotesButton.Click += (_, _) => NotesRequested?.Invoke();
        SkipButton.Click += (_, _) => SkipRequested?.Invoke();
        CloseButton.Click += (_, _) => Dismissed?.Invoke();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(UpdateButton);
        buttons.Children.Add(NotesButton);
        buttons.Children.Add(SkipButton);

        var text = new StackPanel();
        text.Children.Add(_message);
        text.Children.Add(_detail);
        text.Children.Add(buttons);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(text);
        Grid.SetColumn(CloseButton, 1);
        CloseButton.VerticalAlignment = VerticalAlignment.Top;
        CloseButton.Margin = new Thickness(8, 0, 0, 0);
        grid.Children.Add(CloseButton);
        Child = grid;
    }

    /// <summary>Shows the offer for <paramref name="release"/>.</summary>
    public void ShowRelease(ReleaseInfo release)
    {
        Release = release;
        _message.Text = $"Shepherd Term {release.Version} is available — Update, read the release notes, or skip this version.";
        SetDetail(null);
        SetButtonsEnabled(true);
    }

    /// <summary>Download/verify in progress: buttons other than dismiss are disabled.</summary>
    public void ShowBusy(string text)
    {
        SetDetail(text);
        SetButtonsEnabled(false);
    }

    public void ShowError(string text)
    {
        SetDetail(text);
        SetButtonsEnabled(true);
    }

    private void SetDetail(string? text)
    {
        _detail.Text = text ?? "";
        _detail.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetButtonsEnabled(bool enabled)
    {
        UpdateButton.IsEnabled = enabled;
        NotesButton.IsEnabled = true;
        SkipButton.IsEnabled = enabled;
    }

    private static Button MakeButton(string text, bool primary = false)
    {
        var b = new Button
        {
            Content = text,
            Foreground = primary ? Back : Fore,
            Background = primary ? Edge : ButtonBack,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand,
            FontSize = 12,
        };
        AutomationProperties.SetName(b, text);
        return b;
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
