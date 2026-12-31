using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Updates;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>About Shepherd Term: version (<see cref="SemVersion.CurrentText"/>), what it is, where its data lives.</summary>
public sealed class AboutWindow : Window
{
    public AboutWindow()
    {
        SettingsKit.StyleDialog(this, "About Shepherd Term", 480);
        CanResize = false;
        var close = SettingsKit.Button("Close", accent: true);
        close.IsDefault = true;
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        close.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                BuildCard(),
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { close } },
            },
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
        };
    }

    /// <summary>"v1.2.3" of the running app.</summary>
    public static string VersionText => "v" + SemVersion.CurrentText;

    /// <summary>The data folder with the user's profile folder shown as "~" (no user name on screen).</summary>
    internal static string HomeForDisplay()
    {
        var home = ShepherdPaths.Home;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return profile.Length > 0 && home.StartsWith(profile, StringComparison.OrdinalIgnoreCase) ? "~" + home[profile.Length..] : home;
    }

    /// <summary>The about card (also Settings → About).</summary>
    public static Control BuildCard()
    {
        var os = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsLinux() ? "Linux" : "this OS";
        var details = new TextBlock { FontSize = 12, Foreground = SettingsKit.ForegroundDim, TextWrapping = TextWrapping.Wrap };
        details.Text = $"Runtime: .NET {Environment.Version.Major}\nFramework: Avalonia + CommunityToolkit.Mvvm ({os})\nData: {HomeForDisplay()}";
        return new Border
        {
            Background = SettingsKit.CardBackground,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(20, 16),
            Margin = new Thickness(0, 0, 0, 12),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "Shepherd Term", FontSize = 20, FontWeight = FontWeight.Bold, Foreground = SettingsKit.Foreground, Margin = new Thickness(0, 0, 0, 4) },
                    new TextBlock { Text = VersionText, FontSize = 13, Foreground = SettingsKit.Accent, Margin = new Thickness(0, 0, 0, 12) },
                    new TextBlock
                    {
                        Text = "A modern terminal multiplexer designed for AI coding agents. Split panes, workspaces, command palette, and intelligent terminal management.",
                        Foreground = SettingsKit.ForegroundDim, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
                    },
                    new TextBlock
                    {
                        Text = "Formerly cmux for Windows; a fork of mkurman/cmux-windows.",
                        Foreground = SettingsKit.ForegroundDim, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
                    },
                    new Border { Height = 1, Background = SettingsKit.Border, Margin = new Thickness(0, 4, 0, 12) },
                    details,
                },
            },
        };
    }
}
