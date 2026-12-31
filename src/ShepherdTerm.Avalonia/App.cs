using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using ShepherdTerm.Avalonia.Perf;
using ShepherdTerm.Avalonia.Platform;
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
                if (OperatingSystem.IsMacOS())
                {
                    var quit = new NativeMenuItem($"Quit {MacMenuModel.AppName}") { Gesture = new global::Avalonia.Input.KeyGesture(global::Avalonia.Input.Key.Q, global::Avalonia.Input.KeyModifiers.Meta) };
                    quit.Click += (_, _) => desktop.TryShutdown();
                    NativeMenu.SetMenu(this, new NativeMenu { Items = { quit } });
                }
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
    /// macOS application menu (About, Settings… ⌘,, Hide/Hide Others/Show All, Quit Shepherd Term ⌘Q);
    /// Avalonia's default items are off (<c>Program.BuildAvaloniaApp</c>) so Quit carries the app's
    /// name and runs the same shutdown as closing the window. The other menus (Shell, Edit, View,
    /// Window, Help) are the main window's (<c>MainWindow.MacMenu.cs</c>); the model and the rules
    /// for key equivalents are in <see cref="MacMenuModel"/>.
    /// </summary>
    private void SetMacAppMenu(MainWindow window)
    {
        Name = MacMenuModel.AppName;
        NativeMenu.SetMenu(this, MacMenuModel.ToNativeItems(MacMenuModel.AppMenu, window.RunMenuCommand, window.MenuGate));
    }
}
