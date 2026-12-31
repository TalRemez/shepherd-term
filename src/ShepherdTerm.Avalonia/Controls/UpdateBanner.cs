using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Core.Services.Updates;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>
/// The unobtrusive "Shepherd Term X.Y.Z is available" banner (port of the WPF toast): Update /
/// Release notes / Skip this version / ×. Where this build can't install updates (macOS, Linux, a
/// build folder) it only announces the version and links to the release page: no Update button.
/// Code-only; <see cref="Services.UpdateHub"/> puts it into the window's top banner host.
/// </summary>
public sealed class UpdateBanner : Border
{
    private static readonly IBrush Back = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x30));
    private static readonly IBrush Edge = new SolidColorBrush(Color.FromRgb(0x81, 0x8C, 0xF8));
    private static readonly IBrush Fore = new SolidColorBrush(Color.FromRgb(0xE2, 0xE2, 0xE9));
    private static readonly IBrush Dim = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xB0));
    private static readonly IBrush ButtonBack = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x47));

    private readonly TextBlock _message = new() { Foreground = Fore, FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _detail = new() { Foreground = Dim, FontSize = 11, TextWrapping = TextWrapping.Wrap, IsVisible = false, Margin = new Thickness(0, 4, 0, 0) };

    public Button UpdateButton { get; }
    public Button NotesButton { get; }
    public Button SkipButton { get; }
    public Button CloseButton { get; }
    public ReleaseInfo? Release { get; private set; }

    /// <summary>Whether the shown offer includes installing (false = announce + release page only).</summary>
    public bool CanInstall { get; private set; }

    public event Action? UpdateRequested;
    public event Action? NotesRequested;
    public event Action? SkipRequested;
    public event Action? Dismissed;

    public string MessageText => _message.Text ?? "";
    public string DetailText => _detail.Text ?? "";

    public UpdateBanner()
    {
        Background = Back;
        BorderBrush = Edge;
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(14, 8, 8, 8);
        AutomationProperties.SetName(this, "Update available");

        UpdateButton = MakeButton("Update", primary: true);
        NotesButton = MakeButton("Release notes");
        SkipButton = MakeButton("Skip this version");
        CloseButton = MakeButton("✕");
        ToolTip.SetTip(CloseButton, "Dismiss (asks again next time)");
        AutomationProperties.SetName(CloseButton, "Dismiss");

        UpdateButton.Click += (_, _) => UpdateRequested?.Invoke();
        NotesButton.Click += (_, _) => NotesRequested?.Invoke();
        SkipButton.Click += (_, _) => SkipRequested?.Invoke();
        CloseButton.Click += (_, _) => Dismissed?.Invoke();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0), Children = { UpdateButton, NotesButton, SkipButton } };
        var text = new StackPanel { Children = { _message, _detail, buttons } };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(text);
        Grid.SetColumn(CloseButton, 1);
        CloseButton.VerticalAlignment = VerticalAlignment.Top;
        CloseButton.Margin = new Thickness(8, 0, 0, 0);
        grid.Children.Add(CloseButton);
        Child = grid;
    }

    /// <summary>Shows the offer for <paramref name="release"/>; without <paramref name="canInstall"/> only the release page is offered.</summary>
    public void ShowRelease(ReleaseInfo release, bool canInstall = true)
    {
        Release = release;
        CanInstall = canInstall;
        UpdateButton.IsVisible = canInstall;
        NotesButton.Content = canInstall ? "Release notes" : "Open release page";
        AutomationProperties.SetName(NotesButton, (string)NotesButton.Content!);
        _message.Text = canInstall
            ? $"Shepherd Term {release.Version} is available — Update, read the release notes, or skip this version."
            : $"Shepherd Term {release.Version} is available — see the release page, or skip this version.";
        SetDetail(null);
        SetButtonsEnabled(true);
    }

    /// <summary>Download/verify in progress: buttons other than dismiss and the notes are disabled.</summary>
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
        _detail.IsVisible = !string.IsNullOrEmpty(text);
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
            Cursor = new Cursor(StandardCursorType.Hand),
            FontSize = 12,
        };
        AutomationProperties.SetName(b, text);
        return b;
    }
}
