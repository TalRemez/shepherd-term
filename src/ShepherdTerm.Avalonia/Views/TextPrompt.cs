using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>A small modal "enter a name" dialog (rename pane/workspace/tab, save layout).</summary>
public sealed class TextPrompt : Window
{
    private readonly TextBox _box;

    private TextPrompt(string title, string message, string defaultValue)
    {
        Title = title;
        Width = 380;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        _box = new TextBox { Text = defaultValue, Margin = new Thickness(0, 8, 0, 12) };
        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => Close(_box.Text?.Trim());
        cancel.Click += (_, _) => Close(null);
        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new TextBlock { Text = message, TextWrapping = global::Avalonia.Media.TextWrapping.Wrap },
                _box,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } },
            },
        };
        Opened += (_, _) =>
        {
            _box.Focus();
            _box.SelectAll();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close(null);
        };
    }

    /// <summary>Shows the dialog; returns the entered text, or null when cancelled.</summary>
    public static Task<string?> ShowAsync(Window owner, string title, string message, string defaultValue = "") =>
        new TextPrompt(title, message, defaultValue).ShowDialog<string?>(owner);
}
