using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;

[assembly: AvaloniaTestApplication(typeof(ShepherdTerm.Avalonia.Tests.TestAppBuilder))]

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>Headless Avalonia app for UI tests: the app's theme resources, Skia drawing, no window system.</summary>
public sealed class TestApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://ShepherdTermX/"))
        {
            Source = new Uri("avares://ShepherdTermX/Themes/Dark.axaml"),
        });
    }
}

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApp>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
