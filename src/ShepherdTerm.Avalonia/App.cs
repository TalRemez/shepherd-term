using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using ShepherdTerm.Avalonia.Perf;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Avalonia.Views;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Avalonia;

public sealed class App : Application
{
    public static string[] Args { get; set; } = [];
    public static ShepherdInstance Instance => AppServices.Instance;
    /// <summary>Single-pane session helper used by the perf harness window.</summary>
    public static SessionFactory Sessions { get; private set; } = null!;

    public override void Initialize()
    {
        StartupLog.Mark("App.Initialize");
        Styles.Add(new FluentTheme());
        Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://ShepherdTermX/"))
        {
            Source = new Uri("avares://ShepherdTermX/Themes/Dark.axaml"),
        });
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            StartupLog.Mark("framework initialized");
            var perf = PerfOptions.Parse(Args);
            if (perf != null)
            {
                Sessions = new SessionFactory(Instance, useDaemon: perf.UseDaemon);
                desktop.MainWindow = new PerfWindow(perf);
                desktop.ShutdownRequested += (_, _) => Sessions.Dispose();
            }
            else
            {
                AppServices.StartDaemonConnect();
                var window = new MainWindow();
                SelfScreenshot.ArmIfRequested(window, Args);
                if (OperatingSystem.IsMacOS())
                    SetMacAppMenu(window);
                desktop.MainWindow = window;
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// macOS application menu (otherwise Avalonia shows "About Avalonia"). Quit, Hide and Services are
    /// added by Avalonia. No key gestures here: the window's shortcut table already handles Cmd+, and
    /// a menu key equivalent would swallow the key before the window sees it.
    /// </summary>
    private void SetMacAppMenu(MainWindow window)
    {
        Name = "Shepherd Term";
        var about = new NativeMenuItem("About Shepherd Term");
        about.Click += (_, _) => window.OpenAboutWindow();
        var settings = new NativeMenuItem("Settings…");
        settings.Click += (_, _) => _ = window.OpenSettingsAsync();
        var palette = new NativeMenuItem("Command Palette…");
        palette.Click += (_, _) => window.TogglePalette();
        NativeMenu.SetMenu(this, new NativeMenu { Items = { about, new NativeMenuItemSeparator(), settings, palette } });
    }
}
