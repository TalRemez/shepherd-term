using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Avalonia;

public sealed class App : Application
{
    public static string[] Args { get; set; } = [];
    public static ShepherdInstance Instance { get; } = ShepherdInstance.Current;
    public static SessionFactory Sessions { get; private set; } = null!;

    public override void Initialize()
    {
        StartupLog.Mark("App.Initialize");
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            StartupLog.Mark("framework initialized");
            var perf = Perf.PerfOptions.Parse(Args);
            Sessions = new SessionFactory(Instance, useDaemon: perf == null || perf.UseDaemon);
            var window = new MainWindow(perf);
            desktop.MainWindow = window;
            desktop.ShutdownRequested += (_, _) => Sessions.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
